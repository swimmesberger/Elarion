using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;
using static Elarion.Tests.Blobs.PostgreSqlBlobContentRowsIntegrationTests;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Copies and moves inside the PostgreSQL blob store (spec 0097, ADR-0258), on content rows of 1 KiB and in both hosts:
/// what a copy carries over and what its target decides, the edges (no source, a target that exists, the source itself),
/// what stays after a failure and a cancellation midway in and outside the caller's unit of work, saves of the source and
/// of the target meanwhile, and that the bytes neither reach the application nor, for a move, the disk again. Skips when
/// Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobCopyIntegrationTests(PostgreSqlSmallRowBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlSmallRowBlobStoreFixture> {
    private const int RowSize = PostgreSqlSmallRowBlobStoreFixture.RowSize;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CopyAsync_CarriesTheContentItsTypeSizeAndHash_AndLeavesTheSource(StoreHost kind, bool inTransaction) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(5000, 1);
        var target = NewTarget();
        BlobRef source, copy;

        // Inside a unit of work the source is one the same unit of work saved.
        await using (var transaction = inTransaction
                         ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                         : null) {
            source = await store.SaveAsync(
                NewRequest() with { ContentType = "image/png" }, new MemoryStream(content), Ct);
            copy = (await store.CopyAsync(source, target, Ct))!.Value;
            if (transaction is not null) await transaction.CommitAsync(Ct);
        }

        copy.Should().NotBe(source);
        var metadata = await store.GetMetadataAsync(copy, Ct);
        metadata!.Container.Should().Be(target.Container);
        metadata.Name.Should().Be(target.Name);
        metadata.ContentType.Should().Be("image/png");
        metadata.Size.Should().Be(content.Length);
        metadata.ContentSha256.Should().Be(Sha256(content));
        (await RowsAsync(host, "blob_id", copy.Value)).Should().Equal(await RowsAsync(host, "blob_id", source.Value));
        (await store.ReadAllBytesAsync(copy, Ct)).Should().Equal(content);

        // The two are independent: deleting the source leaves the copy.
        (await store.ReadAllBytesAsync(source, Ct)).Should().Equal(content);
        await store.DeleteAsync(source, Ct);
        (await store.ReadAllBytesAsync(copy, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CopyOrMove_TakesStateExpiryAndOwnerFromTheTarget_NotFromTheSource(StoreHost kind, bool move) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var request = NewPendingRequest(DateTimeOffset.UtcNow.AddMinutes(5)) with { OwnerId = "user-1" };
        var expiry = DateTimeOffset.UtcNow.AddHours(3);

        var final = await TransferAsync(
            store, await store.SaveAsync(request, new MemoryStream(Bytes(10)), Ct), NewTarget(), move);
        var pending = await TransferAsync(
            store, await store.SaveAsync(request with { Name = "other" }, new MemoryStream(Bytes(10)), Ct),
            NewTarget() with { InitialState = BlobLifecycleState.Pending, ExpiresAt = expiry, OwnerId = "user-2" }, move);

        var committed = await store.GetMetadataAsync(final!.Value, Ct);
        committed!.State.Should().Be(BlobLifecycleState.Committed);
        committed.OwnerId.Should().BeNull();
        (await ExpiresAtAsync(host, final.Value.Value)).Should().BeNull();
        var staged = await store.GetMetadataAsync(pending!.Value, Ct);
        staged!.State.Should().Be(BlobLifecycleState.Pending);
        staged.OwnerId.Should().Be("user-2");
        (await ExpiresAtAsync(host, pending.Value.Value)).Should().BeCloseTo(expiry, TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CopyOrMove_OverAnExistingBlob_ReplacesIt_ButNeverACommittedOneWithAPendingOne(
        StoreHost kind, bool move) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(1500, 2);
        var original = Random(4000, 3);
        var target = NewTarget();
        var source = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
        var existing = await store.SaveAsync(
            NewRequest(target.Container, target.Name), new MemoryStream(original), Ct);

        var refused = () => TransferAsync(
            store, source, target with { InitialState = BlobLifecycleState.Pending }, move);
        await refused.Should().ThrowAsync<InvalidOperationException>();
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(original);
        (await store.ReadAllBytesAsync(source, Ct)).Should().Equal(content);

        var replaced = await TransferAsync(store, source, target, move);

        // As with a save over it, the blob at the place keeps its reference.
        replaced.Should().Be(existing);
        (await RowsAsync(host, "blob_id", existing.Value)).Should().Equal((0L, RowSize), (1024L, 476));
        (await store.GetMetadataAsync(existing, Ct))!.ContentSha256.Should().Be(Sha256(content));
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(content);
        (await store.ExistsAsync(source, Ct)).Should().Be(!move);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CopyOrMove_OfNoBlob_AnswersNone_AndLeavesTheTarget(StoreHost kind, bool move) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var target = NewTarget();
        var existing = await store.SaveAsync(
            NewRequest(target.Container, target.Name), new MemoryStream(Bytes(3000)), Ct);
        var missing = new BlobRef { Value = Guid.CreateVersion7().ToString() };

        (await TransferAsync(store, missing, target, move)).Should().BeNull();
        (await TransferAsync(store, missing, NewTarget(), move)).Should().BeNull();

        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(Bytes(3000));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CopyOrMove_OntoItself_KeepsTheContent_AndTakesTheTargetsLifecycleAndOwner(StoreHost kind, bool move) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(3000, 4);
        var request = NewPendingRequest(DateTimeOffset.UtcNow.AddMinutes(5));
        var blobRef = await store.SaveAsync(request, new MemoryStream(content), Ct);
        var rows = await RowIdsAsync(host, "blob_id", blobRef.Value);

        var same = await TransferAsync(
            store, blobRef,
            new BlobTarget { Container = request.Container, Name = request.Name, OwnerId = "user-3" }, move);

        same.Should().Be(blobRef);
        var metadata = await store.GetMetadataAsync(blobRef, Ct);
        metadata!.State.Should().Be(BlobLifecycleState.Committed);
        metadata.OwnerId.Should().Be("user-3");
        metadata.Size.Should().Be(content.Length);
        metadata.ContentSha256.Should().Be(Sha256(content));
        (await RowIdsAsync(host, "blob_id", blobRef.Value)).Should().Equal(rows);
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true, true)]
    [InlineData(StoreHost.Sql, false, false)]
    [InlineData(StoreHost.Sql, false, true)]
    [InlineData(StoreHost.Sql, true, true)]
    public async Task CopyAsync_CancelledOrFailingMidway_KeepsTheTargetAsItWas(
        StoreHost kind, bool inTransaction, bool serverFails) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var original = Random(2500, 5);
        var tag = Guid.CreateVersion7().ToString("N");
        var source = await store.SaveAsync(NewRequest(), new MemoryStream(Random(5000, 6)), Ct);
        var existing = await store.SaveAsync(
            NewRequest("gated", "copy"), new MemoryStream(original), Ct);
        var stored = await store.GetMetadataAsync(existing, Ct);
        await using var gate = await CopyGate.CloseAsync(host);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using (var transaction = inTransaction
                         ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                         : null) {
            if (transaction is not null) await scope.WriteBusinessRowAsync(tag, Ct);
            var copying = store.CopyAsync(
                source, new BlobTarget { Container = "gated", Name = "copy" }, cancellation.Token);
            var backend = await gate.ReachedAsync();
            if (serverFails) await host.ScalarAsync<bool>("SELECT pg_cancel_backend($1)", backend);
            else await cancellation.CancelAsync();

            var act = () => copying;
            if (serverFails) await act.Should().ThrowAsync<PostgresException>();
            else await act.Should().ThrowAsync<OperationCanceledException>();
            // The caller catches the failure and commits what it did itself.
            if (transaction is not null) await transaction.CommitAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(inTransaction ? 1 : 0);
        (await store.GetMetadataAsync(existing, Ct)).Should().BeEquivalentTo(stored);
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(original);
        (await host.ScalarAsync<long>("SELECT count(*) FROM blob_contents")).Should().Be(5 + 3);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CopyAsync_SourceIsSavedAgainMeanwhile_HoldsOneVersionWhole(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        await using var other = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var before = Random(5000, 7);
        var after = Random(3000, 8);
        var request = NewRequest();
        var source = await store.SaveAsync(request, new MemoryStream(before), Ct);
        await using var gate = await CopyGate.CloseAsync(host);

        var copying = store.CopyAsync(source, new BlobTarget { Container = "gated", Name = "copy" }, Ct);
        await gate.ReachedAsync();
        // The save does not wait for the copy.
        await other.Get<IBlobStore>().SaveAsync(
            request with { ContentType = "text/plain" }, new MemoryStream(after), Ct);
        await gate.OpenAsync();
        var copy = (await copying)!.Value;

        var metadata = await store.GetMetadataAsync(copy, Ct);
        metadata!.ContentSha256.Should().Be(Sha256(before));
        metadata.Size.Should().Be(before.Length);
        metadata.ContentType.Should().Be(request.ContentType);
        (await store.ReadAllBytesAsync(copy, Ct)).Should().Equal(before);
        (await store.ReadAllBytesAsync(source, Ct)).Should().Equal(after);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CopyAsync_TargetIsSavedAndSourceDeletedMeanwhile_BothWait_AndTheLastWriterWins(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        await using var saving = host.CreateScope();
        await using var deleting = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(5000, 9);
        var last = Random(2000, 10);
        var source = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
        await using var gate = await CopyGate.CloseAsync(host);

        var copying = store.CopyAsync(source, new BlobTarget { Container = "gated", Name = "copy" }, Ct);
        await gate.ReachedAsync();
        var save = saving.Get<IBlobStore>().SaveAsync(NewRequest("gated", "copy"), new MemoryStream(last), Ct);
        var delete = deleting.Get<IBlobStore>().DeleteAsync(source, Ct);
        await gate.WaitForBlockedAsync(3);
        await gate.OpenAsync();

        var copy = (await copying)!.Value;
        (await save).Should().Be(copy);
        (await delete).Should().BeTrue();
        (await store.ReadAllBytesAsync(copy, Ct)).Should().Equal(last);
        (await store.GetMetadataAsync(copy, Ct))!.ContentSha256.Should().Be(Sha256(last));
        (await store.ExistsAsync(source, Ct)).Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CopyAsync_ABlobKeptInOneLongRow_WithoutAHash_IsCutIntoRows_AndHasNoHashEither(StoreHost kind) {
        // What a release before ADR-0254 left behind: the whole content in one row, and before ADR-0099 no hash.
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(4500, 11);
        var source = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
        await host.ScalarAsync<long>(
            """
            WITH cut AS (DELETE FROM blob_contents WHERE blob_id = $1 RETURNING byte_offset, content),
            whole AS (INSERT INTO blob_contents (blob_id, byte_offset, content)
                      SELECT $1, 0, string_agg(content, ''::bytea ORDER BY byte_offset) FROM cut),
            unhashed AS (UPDATE stored_blobs SET content_sha256 = NULL WHERE id = $1)
            SELECT count(*) FROM cut
            """, source.Value);

        var copy = (await store.CopyAsync(source, NewTarget(), Ct))!.Value;

        (await RowsAsync(host, "blob_id", source.Value)).Should().Equal((0L, 4500));
        (await RowsAsync(host, "blob_id", copy.Value)).Should().Equal(
            (0L, RowSize), (1024L, RowSize), (2048L, RowSize), (3072L, RowSize), (4096L, 404));
        (await store.GetMetadataAsync(copy, Ct))!.ContentSha256.Should().BeNull();
        (await store.ReadAllBytesAsync(copy, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CopyOrMove_AnEmptyBlob_IsAnEmptyBlob(StoreHost kind, bool move) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var source = await store.SaveAsync(NewRequest(), new MemoryStream(), Ct);

        var result = await TransferAsync(store, source, NewTarget(), move);

        (await store.GetMetadataAsync(result!.Value, Ct))!.ContentSha256.Should().Be(Sha256([]));
        (await store.ReadAllBytesAsync(result.Value, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task CopyAsync_ALargeBlob_SendsNothingOfItToTheApplication() {
        const int size = 8 * 1024 * 1024;
        await using var saving = await fixture.CreateHostAsync(
            StoreHost.Sql, services => services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = 1024 * 1024));
        BlobRef source;
        await using (var scope = saving.CreateScope())
            source = await scope.Get<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(Random(size, 12)), Ct);

        await using var traffic = new CountingForwarder(saving.ConnectionString);
        await using var host = fixture.CreatePeer(saving, through: traffic);
        await using var copying = host.CreateScope();
        var store = copying.Get<IBlobStore>();
        // Npgsql loads the database's types on its first connection; that is not part of the copy.
        await store.GetMetadataAsync(source, Ct);

        var before = traffic.Received;
        var copy = (await store.CopyAsync(source, NewTarget(), Ct))!.Value;

        (traffic.Received - before).Should().BeLessThan(16 * 1024);
        (await store.ReadAllBytesAsync(copy, Ct)).Should().Equal(Random(size, 12));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task MoveAsync_HandsTheRowsOver_WithoutWritingTheirBytesAgain_AndTheOldReferenceFindsNothing(
        StoreHost kind) {
        // Rows of 64 KiB, so their data is stored out of line; a database of its own, so only this test writes to it.
        await using var host = await fixture.CreateHostAsync(
            kind, services => services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = 64 * 1024));
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(1024 * 1024, 13);
        var source = await store.SaveAsync(
            NewRequest() with { ContentType = "image/png" }, new MemoryStream(content), Ct);
        var rows = await RowIdsAsync(host, "blob_id", source.Value);
        var toastBefore = await ToastSizeAsync(host);

        var moved = (await store.MoveAsync(source, NewTarget(), Ct))!.Value;

        (await RowIdsAsync(host, "blob_id", moved.Value)).Should().Equal(rows);
        (await ToastSizeAsync(host)).Should().Be(toastBefore);
        (await store.GetMetadataAsync(source, Ct)).Should().BeNull();
        var metadata = await store.GetMetadataAsync(moved, Ct);
        metadata!.ContentType.Should().Be("image/png");
        metadata.Size.Should().Be(content.Length);
        metadata.ContentSha256.Should().Be(Sha256(content));
        (await store.ReadAllBytesAsync(moved, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CopyOrMove_InAUnitOfWorkThatRollsBack_LeavesBothPlacesAsTheyWere(StoreHost kind, bool move) {
        var host = await fixture.GetHostAsync(kind);
        var content = Random(3000, 14);
        var original = Random(2000, 15);
        var target = NewTarget();
        BlobRef source, existing;
        await using (var scope = host.CreateScope()) {
            var store = scope.Get<IBlobStore>();
            source = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
            existing = await store.SaveAsync(NewRequest(target.Container, target.Name), new MemoryStream(original), Ct);
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var result = await TransferAsync(store, source, target, move);
            (await store.ReadAllBytesAsync(result!.Value, Ct)).Should().Equal(content);
        }

        await using var reading = host.CreateScope();
        (await reading.Get<IBlobStore>().ReadAllBytesAsync(source, Ct)).Should().Equal(content);
        (await reading.Get<IBlobStore>().ReadAllBytesAsync(existing, Ct)).Should().Equal(original);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task MoveAsync_FailsAfterItReplacedTheTarget_InTheCallersTransaction_KeepsBoth_WhenTheCallerCommits(
        StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(3000, 16);
        var original = Random(2000, 17);
        var target = NewTarget();
        var source = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
        var existing = await store.SaveAsync(
            NewRequest(target.Container, target.Name), new MemoryStream(original), Ct);
        // The last statement of a move deletes the source.
        await ExecuteAsync(host,
            """
            CREATE FUNCTION refuse() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RAISE EXCEPTION ''no''; END';
            CREATE TRIGGER refuse BEFORE DELETE ON stored_blobs FOR EACH ROW EXECUTE FUNCTION refuse();
            """);

        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            var move = () => store.MoveAsync(source, target, Ct);
            await move.Should().ThrowAsync<PostgresException>();
            await transaction.CommitAsync(Ct);
        }

        (await store.ReadAllBytesAsync(source, Ct)).Should().Equal(content);
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(original);
    }

    private static BlobTarget NewTarget() {
        return new BlobTarget { Container = $"t-{Guid.NewGuid():N}", Name = "target.bin" };
    }

    private static Task<BlobRef?> TransferAsync(IBlobStore store, BlobRef source, BlobTarget target, bool move) {
        return move ? store.MoveAsync(source, target, Ct) : store.CopyAsync(source, target, Ct);
    }

    internal static async Task ExecuteAsync(StoreTestHost host, string sql) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>
    /// Stops a write into the blob <c>gated/copy</c> at its third content row, while this gate holds the lock that row's
    /// trigger asks for, so a test acts in the middle of a copy. The host must have a database of its own.
    /// </summary>
    private sealed class CopyGate(StoreTestHost host, NpgsqlConnection holder) : IAsyncDisposable {
        public static async Task<CopyGate> CloseAsync(StoreTestHost host) {
            await ExecuteAsync(host,
                """
                CREATE FUNCTION wait_at_gate() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.byte_offset = 2048 AND EXISTS (
                        SELECT 1 FROM stored_blobs WHERE id = NEW.blob_id AND container = 'gated') THEN
                        PERFORM pg_advisory_xact_lock(97);
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER wait_at_gate BEFORE INSERT ON blob_contents FOR EACH ROW EXECUTE FUNCTION wait_at_gate();
                """);
            var holder = new NpgsqlConnection(host.ConnectionString);
            await holder.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(97)", holder);
            await command.ExecuteNonQueryAsync(Ct);
            return new CopyGate(host, holder);
        }

        /// <summary>Waits until a copy stands at the gate and returns its server process.</summary>
        public async Task<int> ReachedAsync() {
            await WaitForBlockedAsync(1);
            return await host.ScalarAsync<int>(
                "SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND NOT granted " +
                "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
        }

        /// <summary>Waits until <paramref name="count"/> statements in this database wait for a lock.</summary>
        public async Task WaitForBlockedAsync(int count) {
            while (await host.ScalarAsync<long>(
                       "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() " +
                       "AND wait_event_type = 'Lock'") < count)
                await Task.Delay(20, Ct);
        }

        public async Task OpenAsync() {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(97)", holder);
            await command.ExecuteNonQueryAsync(Ct);
        }

        public ValueTask DisposeAsync() {
            return holder.DisposeAsync();
        }
    }
}
