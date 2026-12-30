using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;
using static Elarion.Tests.Blobs.PostgreSqlStagedUploadStoreIntegrationTests;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Statements that delete or hand over content rows take longer the larger the content is, so the connection's command
/// timeout must not end them; the caller's token does. A trigger makes every content row such a statement touches take
/// 0.8 s, on a connection whose command timeout is 2 s, so three rows of 1 KiB stand for a blob of many gigabytes. Skips
/// when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobCommandTimeoutTests(PostgreSqlSmallRowBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlSmallRowBlobStoreFixture> {
    private const int ThreeRows = 3 * PostgreSqlSmallRowBlobStoreFixture.RowSize;

    private static readonly byte[] Content = PostgreSqlBlobContentRowsIntegrationTests.Random(ThreeRows, 71);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteAsync_ALargeBlob_OutlastsTheCommandTimeout(StoreHost kind) {
        await using var hosts = await Hosts.CreateAsync(fixture, kind);
        var blobRef = await hosts.Prepare<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(Content), Ct);
        await hosts.SlowDownAsync("DELETE");

        (await hosts.Slow<IBlobStore>().DeleteAsync(blobRef, Ct)).Should().BeTrue();

        (await hosts.RowCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task DeleteExpiredPendingAsync_SeveralBlobsInOneBatch_OutlastTheCommandTimeout() {
        await using var hosts = await Hosts.CreateAsync(fixture);
        // No blob alone reaches the timeout.
        for (var i = 0; i < 3; i++)
            await hosts.Prepare<IBlobStore>().SaveAsync(
                NewPendingRequest(DateTimeOffset.UtcNow.AddHours(-1)) with { Name = $"expired-{i}" },
                new MemoryStream(Content[..1024]), Ct);
        await hosts.SlowDownAsync("DELETE");

        (await hosts.Slow<IBlobLifecycle>().DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, 100, Ct)).Should().Be(3);

        (await hosts.RowCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SaveAsync_OverALargeBlob_OutlastsTheCommandTimeout() {
        await using var hosts = await Hosts.CreateAsync(fixture);
        var request = NewRequest();
        await hosts.Prepare<IBlobStore>().SaveAsync(request, new MemoryStream(new byte[ThreeRows]), Ct);
        // The old rows are deleted, and the new ones take their place with an update of their offset.
        await hosts.SlowDownAsync("DELETE OR UPDATE");

        var blobRef = await hosts.Slow<IBlobStore>().SaveAsync(request, new MemoryStream(Content), Ct);

        (await hosts.Prepare<IBlobStore>().ReadAllBytesAsync(blobRef, Ct)).Should().Equal(Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyOrMove_OverALargeBlob_OutlastsTheCommandTimeout(bool move) {
        await using var hosts = await Hosts.CreateAsync(fixture);
        var target = new BlobTarget { Container = "final", Name = "place" };
        var source = await hosts.Prepare<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(Content), Ct);
        await hosts.Prepare<IBlobStore>().SaveAsync(
            NewRequest(target.Container, target.Name), new MemoryStream(new byte[ThreeRows]), Ct);
        await hosts.SlowDownAsync("DELETE OR UPDATE");

        var store = hosts.Slow<IBlobStore>();
        var result = move ? await store.MoveAsync(source, target, Ct) : await store.CopyAsync(source, target, Ct);

        (await hosts.Prepare<IBlobStore>().ReadAllBytesAsync(result!.Value, Ct)).Should().Equal(Content);
    }

    [Fact]
    public async Task CompleteAsync_ALargeUploadOverALargeBlob_OutlastsTheCommandTimeout() {
        await using var hosts = await Hosts.CreateAsync(fixture);
        await hosts.Prepare<IBlobStore>().SaveAsync(
            NewRequest("final", "place"), new MemoryStream(new byte[ThreeRows]), Ct);
        var uploadId = await StageAsync(hosts, DateTimeOffset.UtcNow.AddHours(1));
        await hosts.SlowDownAsync("DELETE OR UPDATE");

        var completed = await hosts.Slow<IStagedUploadStore>().CompleteAsync(
            uploadId,
            NewCompletion() with { Container = "final", Name = "place", BlobState = BlobLifecycleState.Committed }, Ct);

        (await hosts.Prepare<IBlobStore>().ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().Equal(Content);
    }

    [Fact]
    public async Task CompleteAsync_IntoAnotherBlobStore_DropsALargeUploadsRows_OutlastingTheCommandTimeout() {
        await using var hosts = await Hosts.CreateAsync(fixture, configure: services => {
            services.RemoveAll<IBlobStore>();
            services.AddSingleton<IBlobStore>(new FakeBlobStore());
        });
        var uploadId = await StageAsync(hosts, DateTimeOffset.UtcNow.AddHours(1));
        await hosts.SlowDownAsync("DELETE");

        await hosts.Slow<IStagedUploadStore>().CompleteAsync(uploadId, NewCompletion(), Ct);

        (await hosts.RowCountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteAStagedUpload_OrCollectIt_OutlastsTheCommandTimeout(bool collect) {
        await using var hosts = await Hosts.CreateAsync(fixture);
        var uploadId = await StageAsync(hosts, DateTimeOffset.UtcNow.AddHours(-1));
        await hosts.SlowDownAsync("DELETE");

        var staging = hosts.Slow<IStagedUploadStore>();
        if (collect) (await staging.DeleteExpiredAsync(DateTimeOffset.UtcNow, 100, Ct)).Should().Be(1);
        else await staging.DeleteAsync(uploadId, Ct);

        (await hosts.RowCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task DeleteAsync_CancelledMidway_EndsTheStatement_AndKeepsTheBlob() {
        await using var hosts = await Hosts.CreateAsync(fixture);
        var blobRef = await hosts.Prepare<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(Content), Ct);
        await hosts.SlowDownAsync("DELETE", seconds: 60);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var watch = Stopwatch.StartNew();

        var delete = hosts.Slow<IBlobStore>().DeleteAsync(blobRef, cancellation.Token);
        await hosts.WaitForSleepAsync();
        await cancellation.CancelAsync();

        var act = () => delete;
        await act.Should().ThrowAsync<OperationCanceledException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(50));
        (await hosts.Prepare<IBlobStore>().ReadAllBytesAsync(blobRef, Ct)).Should().Equal(Content);
    }

    [Fact]
    public async Task CommitAsync_WhichTouchesNoContent_KeepsTheCommandTimeout() {
        await using var hosts = await Hosts.CreateAsync(fixture);
        var blobRef = await hosts.Prepare<IBlobStore>().SaveAsync(
            NewPendingRequest(DateTimeOffset.UtcNow.AddHours(1)), new MemoryStream(Content), Ct);
        await using var connection = new NpgsqlConnection(hosts.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand("SELECT id FROM stored_blobs FOR UPDATE", connection, transaction))
            await hold.ExecuteNonQueryAsync(Ct);

        var commit = () => hosts.Slow<IBlobLifecycle>().CommitAsync(blobRef, Ct);

        (await commit.Should().ThrowAsync<NpgsqlException>()).WithInnerException<TimeoutException>();
    }

    private static async Task<string> StageAsync(Hosts hosts, DateTimeOffset expiresAt) {
        var staging = hosts.Prepare<IStagedUploadStore>();
        var upload = await staging.CreateAsync(NewCreation(ThreeRows) with { ExpiresAt = expiresAt }, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(Content), Ct);
        return upload.Id;
    }

    /// <summary>
    /// Two hosts on one database of their own: one prepares and checks with the default command timeout, and the
    /// operation under test runs on the other, whose timeout is 2 s.
    /// </summary>
    private sealed class Hosts(StoreTestHost prepare, StoreTestHost slow) : IAsyncDisposable {
        private readonly StoreTestScope _prepare = prepare.CreateScope();
        private readonly StoreTestScope _slow = slow.CreateScope();

        public string ConnectionString => prepare.ConnectionString;

        public static async Task<Hosts> CreateAsync(
            PostgreSqlSmallRowBlobStoreFixture fixture,
            StoreHost kind = StoreHost.Sql,
            Action<IServiceCollection>? configure = null) {
            var prepare = await fixture.CreateHostAsync(kind, configure);
            var slow = new StoreTestHost(
                kind,
                new NpgsqlConnectionStringBuilder(prepare.ConnectionString) { CommandTimeout = 2 }.ConnectionString,
                services => {
                    fixture.AddStoreTo(services);
                    configure?.Invoke(services);
                });
            return new Hosts(prepare, slow);
        }

        public T Prepare<T>() where T : notnull {
            return _prepare.Get<T>();
        }

        public T Slow<T>() where T : notnull {
            return _slow.Get<T>();
        }

        /// <summary>From now on each content row these statements touch takes <paramref name="seconds"/>.</summary>
        public Task SlowDownAsync(string statements, double seconds = 0.8) {
            return PostgreSqlBlobCopyIntegrationTests.ExecuteAsync(prepare, string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"""
                 CREATE FUNCTION take_time() RETURNS trigger LANGUAGE plpgsql AS $$
                 BEGIN
                     PERFORM pg_sleep({seconds});
                     RETURN COALESCE(NEW, OLD);
                 END $$;
                 CREATE TRIGGER take_time BEFORE {statements} ON blob_contents FOR EACH ROW EXECUTE FUNCTION take_time();
                 """));
        }

        /// <summary>Waits until a statement stands in the trigger.</summary>
        public async Task WaitForSleepAsync() {
            while (await prepare.ScalarAsync<long>(
                       "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() " +
                       "AND wait_event = 'PgSleep'") == 0)
                await Task.Delay(20, Ct);
        }

        public Task<long> RowCountAsync() {
            return prepare.ScalarAsync<long>("SELECT count(*) FROM blob_contents");
        }

        public async ValueTask DisposeAsync() {
            await slow.DisposeAsync();
            await prepare.DisposeAsync();
        }
    }
}
