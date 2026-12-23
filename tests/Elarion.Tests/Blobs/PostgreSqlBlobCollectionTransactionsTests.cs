using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;
using static Elarion.Tests.Blobs.PostgreSqlStagedUploadStoreIntegrationTests;

namespace Elarion.Tests.Blobs;

/// <summary>
/// The garbage collection of expired blobs and staged uploads deletes much content in several short transactions and
/// little content in one, so a sweep that is cancelled or fails keeps what it deleted. The recorded sizes are written by
/// hand: a few bytes stand for a gigabyte. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobCollectionTransactionsTests(PostgreSqlSmallRowBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlSmallRowBlobStoreFixture> {
    private const long Gibibyte = 1024L * 1024 * 1024;

    private static readonly DateTimeOffset Expired = DateTimeOffset.UtcNow.AddDays(-1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, true)]
    public async Task Collect_LargeContent_DeletesEachInATransactionOfItsOwn(StoreHost kind, bool uploads) {
        await using var host = await fixture.CreateHostAsync(kind);
        await StoreAsync(host, uploads, 3, Gibibyte);
        await LogTransactionsAsync(host);

        (await CollectAsync(host, uploads, 100, Ct)).Should().Be(3);

        (await TransactionCountAsync(host)).Should().Be(3);
        (await host.ScalarAsync<long>("SELECT count(*) FROM blob_contents")).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collect_LittleContent_DeletesTheBatchInOneTransaction(bool uploads) {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await StoreAsync(host, uploads, 20, size: null);
        await LogTransactionsAsync(host);

        (await CollectAsync(host, uploads, 100, Ct)).Should().Be(20);

        (await TransactionCountAsync(host)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collect_LargeContent_StopsAtTheBatchSize(bool uploads) {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await StoreAsync(host, uploads, 3, Gibibyte);

        // A full batch tells the collector to sweep again, and a short one that nothing is left.
        (await CollectAsync(host, uploads, 2, Ct)).Should().Be(2);
        (await CollectAsync(host, uploads, 2, Ct)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collect_CancelledMidway_KeepsWhatItDeleted(bool uploads) {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var ids = await StoreAsync(host, uploads, 3, Gibibyte);
        // The oldest go first; the sweep stands still at the last one.
        await PostgreSqlBlobCopyIntegrationTests.ExecuteAsync(host,
            $"""
             CREATE FUNCTION stand_still() RETURNS trigger LANGUAGE plpgsql AS $$
             BEGIN PERFORM pg_sleep(60); RETURN OLD; END $$;
             CREATE TRIGGER stand_still BEFORE DELETE ON {Table(uploads)} FOR EACH ROW
                 WHEN (OLD.id = '{ids[2]}') EXECUTE FUNCTION stand_still();
             """);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var sweep = CollectAsync(host, uploads, 100, cancellation.Token);
        await WaitForAsync(host, "wait_event = 'PgSleep'");
        await cancellation.CancelAsync();

        var act = () => sweep;
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await RemainingAsync(host, uploads)).Should().Equal(ids[2]);
    }

    [Fact]
    public async Task Collect_WhileBlobsAreCommitted_KeepsThem_AndCollectsTheRest() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var ids = await StoreAsync(host, uploads: false, 4, Gibibyte);
        await using var committing = host.CreateScope();
        await using var unit = await committing.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        // The sweep reaches the first blob while its commit is open, and the third is committed while it waits.
        await committing.Get<IBlobLifecycle>().CommitAsync(new BlobRef { Value = ids[0] }, Ct);

        var sweep = CollectAsync(host, uploads: false, 100, Ct);
        await WaitForAsync(host, "wait_event_type = 'Lock'");
        await using (var other = host.CreateScope())
            await other.Get<IBlobLifecycle>().CommitAsync(new BlobRef { Value = ids[2] }, Ct);
        await unit.CommitAsync(Ct);

        (await sweep).Should().Be(2);
        (await RemainingAsync(host, uploads: false)).Should().Equal(ids[0], ids[2]);
    }

    private static string Table(bool uploads) {
        return uploads ? "staged_uploads" : "stored_blobs";
    }

    /// <summary>Stores expired blobs or uploads, the oldest first, and records <paramref name="size"/> for each.</summary>
    private static async Task<List<string>> StoreAsync(StoreTestHost host, bool uploads, int count, long? size) {
        var ids = new List<string>();
        await using var scope = host.CreateScope();
        for (var i = 0; i < count; i++) {
            var content = new MemoryStream([1, 2, 3]);
            var expiresAt = Expired.AddMinutes(i);
            if (uploads) {
                var staging = scope.Get<IStagedUploadStore>();
                var upload = await staging.CreateAsync(NewCreation(3) with { ExpiresAt = expiresAt }, Ct);
                await staging.AppendAsync(upload.Id, 0, content, Ct);
                ids.Add(upload.Id);
            }
            else {
                ids.Add((await scope.Get<IBlobStore>().SaveAsync(NewPendingRequest(expiresAt), content, Ct)).Value);
            }
        }

        if (size is not null)
            await PostgreSqlBlobCopyIntegrationTests.ExecuteAsync(
                host, $"UPDATE {Table(uploads)} SET {(uploads ? "upload_offset" : "size")} = {size}");
        return ids;
    }

    private static async Task<int> CollectAsync(StoreTestHost host, bool uploads, int batchSize, CancellationToken ct) {
        await using var scope = host.CreateScope();
        return uploads
            ? await scope.Get<IStagedUploadStore>().DeleteExpiredAsync(DateTimeOffset.UtcNow, batchSize, ct)
            : await scope.Get<IBlobLifecycle>().DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, batchSize, ct);
    }

    private static Task LogTransactionsAsync(StoreTestHost host) {
        return PostgreSqlBlobCopyIntegrationTests.ExecuteAsync(host,
            """
            CREATE TABLE deletions (transaction bigint NOT NULL);
            CREATE FUNCTION log_deletion() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN INSERT INTO deletions VALUES (txid_current()); RETURN NULL; END $$;
            CREATE TRIGGER log_deletion AFTER DELETE ON stored_blobs FOR EACH ROW EXECUTE FUNCTION log_deletion();
            CREATE TRIGGER log_deletion AFTER DELETE ON staged_uploads FOR EACH ROW EXECUTE FUNCTION log_deletion();
            """);
    }

    private static Task<long> TransactionCountAsync(StoreTestHost host) {
        return host.ScalarAsync<long>("SELECT count(DISTINCT transaction) FROM deletions");
    }

    private static async Task<string[]> RemainingAsync(StoreTestHost host, bool uploads) {
        return await host.ScalarAsync<string[]>($"SELECT array_agg(id ORDER BY expires_at NULLS FIRST, id) FROM {Table(uploads)}");
    }

    private static async Task WaitForAsync(StoreTestHost host, string condition) {
        while (await host.ScalarAsync<long>(
                   $"SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND {condition}") == 0)
            await Task.Delay(20, Ct);
    }
}
