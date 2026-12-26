using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Round-trip integration tests for the PostgreSQL blob store, written once against the SQL session (ADR-0145), in both
/// hosts it must work in unchanged: with an EF Core context enlisted in the session and without EF Core. Each test
/// uses a container of its own, so the tests stay isolated on the shared database; they skip when Docker is
/// unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobStoreIntegrationTests(PostgreSqlBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlBlobStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_FromStream_RoundTripsContentAndMetadata(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var request = NewRequest();
        var content = Bytes(2048);

        var blobRef = await store.SaveAsync(request, new MemoryStream(content), Ct);

        (await store.ExistsAsync(blobRef, Ct)).Should().BeTrue();
        await using var download = await store.OpenReadAsync(blobRef, Ct);
        download.Should().NotBeNull();
        download!.Metadata.Container.Should().Be(request.Container);
        download.Metadata.Name.Should().Be(request.Name);
        download.Metadata.ContentType.Should().Be(request.ContentType);
        download.Metadata.Size.Should().Be(content.Length);
        (await ReadAllAsync(download, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, "seekable")]
    [InlineData(StoreHost.EntityFrameworkCore, "hinted")]
    [InlineData(StoreHost.EntityFrameworkCore, "buffered")]
    [InlineData(StoreHost.Sql, "seekable")]
    [InlineData(StoreHost.Sql, "hinted")]
    [InlineData(StoreHost.Sql, "buffered")]
    public async Task SaveAsync_RecordsTheContentSha256OnEveryWritePath(StoreHost kind, string path) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(70_000);
        var (request, source) = path switch {
            "seekable" => (NewRequest(), (Stream)new MemoryStream(content)),
            "hinted" => (NewRequest() with { ContentLength = content.Length },
                new NonSeekableStream(new MemoryStream(content))),
            _ => (NewRequest(), new NonSeekableStream(new MemoryStream(content)))
        };

        var blobRef = await store.SaveAsync(request, source, Ct);

        var expected = Sha256(content);
        (await store.GetMetadataAsync(blobRef, Ct))!.ContentSha256.Should().Be(expected);
        await using var download = await store.OpenReadAsync(blobRef, Ct);
        download!.Metadata.ContentSha256.Should().Be(expected);
        (await store.GetContentSha256Async(blobRef, Ct)).Should().Be(expected);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_Overwrite_ReplacesContentAndHash_AndKeepsBlobId(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var request = NewRequest();
        var updated = Bytes(4096);
        BlobRef first, second;
        await using (var scope = host.CreateScope()) {
            var store = scope.Get<IBlobStore>();
            first = await store.SaveAsync(request, new MemoryStream(Bytes(512)), Ct);
            second = await store.SaveAsync(request, new MemoryStream(updated), Ct);
        }

        second.Value.Should().Be(first.Value);
        await using var fresh = host.CreateScope();
        var freshStore = fresh.Get<IBlobStore>();
        (await freshStore.ReadAllBytesAsync(second, Ct)).Should().Equal(updated);
        var metadata = await freshStore.GetMetadataAsync(second, Ct);
        metadata!.Size.Should().Be(updated.Length);
        metadata.ContentSha256.Should().Be(Sha256(updated));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task GetContentSha256Async_BlobWithoutARecordedHash_HashesTheContent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var content = Bytes(1500);
        BlobRef blobRef;
        await using (var scope = host.CreateScope()) {
            blobRef = await scope.Get<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(content), Ct);
            // A blob stored before the store recorded hashes.
            await scope.Session.ExecuteAsync(
                $"UPDATE stored_blobs SET content_sha256 = NULL WHERE id = {blobRef.Value}", Ct);
        }

        await using var fresh = host.CreateScope();
        var store = fresh.Get<IBlobStore>();
        (await store.GetMetadataAsync(blobRef, Ct))!.ContentSha256.Should().BeNull();
        (await store.GetContentSha256Async(blobRef, Ct)).Should().Be(Sha256(content));
        (await store.GetContentSha256Async(new BlobRef { Value = Guid.CreateVersion7().ToString() }, Ct))
            .Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveFromFileAsync_RoundTrips(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(3000);
        var path = Path.GetTempFileName();
        try {
            await File.WriteAllBytesAsync(path, content, Ct);

            var blobRef = await store.SaveFromFileAsync(NewRequest(), path, Ct);

            (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
            (await store.GetMetadataAsync(blobRef, Ct))!.Size.Should().Be(content.Length);
        }
        finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_FromNonSeekableStream_MeasuresActualSize(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(5000);

        var blobRef = await store.SaveAsync(NewRequest(), new NonSeekableStream(new MemoryStream(content)), Ct);

        (await store.GetMetadataAsync(blobRef, Ct))!.Size.Should().Be(content.Length);
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, -100)]
    [InlineData(StoreHost.EntityFrameworkCore, 100)]
    [InlineData(StoreHost.Sql, -100)]
    [InlineData(StoreHost.Sql, 100)]
    public async Task SaveAsync_FromNonSeekableStream_WithAWrongHint_FailsAndPersistsNothing(StoreHost kind, int error) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(5000);
        var request = NewRequest() with { ContentLength = content.Length + error };

        var act = async () => await store.SaveAsync(request, new NonSeekableStream(new MemoryStream(content)), Ct);

        await act.Should().ThrowAsync<Exception>();
        (await ExistsByNameAsync(host, request)).Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteAsync_RemovesBlobAndContent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(Bytes(256)), Ct);

        (await store.DeleteAsync(blobRef, Ct)).Should().BeTrue();
        (await store.ExistsAsync(blobRef, Ct)).Should().BeFalse();
        (await store.OpenReadAsync(blobRef, Ct)).Should().BeNull();
        (await store.DeleteAsync(blobRef, Ct)).Should().BeFalse();
        (await ContentRowCountAsync(host, blobRef.Value)).Should().Be(0);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_RecordsAndSurfacesOwnerId(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();

        var blobRef = await store.SaveAsync(NewRequest() with { OwnerId = "owner-42" }, new MemoryStream(Bytes(32)), Ct);

        (await store.GetMetadataAsync(blobRef, Ct))!.OwnerId.Should().Be("owner-42");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CommitAsync_InsideTransaction_FlipsTheRowImmediately(StoreHost kind) {
        // Regression (M9): inside the caller's transaction, CommitAsync flips the row to Committed at once (a guarded
        // UPDATE that also locks the row), closing the window in which a GC sweep could reclaim it.
        var host = await fixture.GetHostAsync(kind);
        var request = NewPendingRequest(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        BlobRef blobRef;
        await using (var seed = host.CreateScope()) {
            blobRef = await seed.Get<IBlobStore>().SaveAsync(request, new MemoryStream(Bytes(128)), Ct);
        }

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IBlobLifecycle>().CommitAsync(blobRef, Ct)).Should().BeTrue();

            // Within the transaction the flip is already visible, and the row is write-locked until it ends.
            (await scope.Session.QueryValueAsync<int>(
                    $"SELECT state FROM stored_blobs WHERE id = {blobRef.Value}", Ct))
                .Should().Be((int)BlobLifecycleState.Committed);
            await transaction.CommitAsync(Ct);
        }

        await using (var gc = host.CreateScope()) {
            (await gc.Get<IBlobLifecycle>().DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, 100, Ct)).Should().Be(0);
        }

        (await StateAsync(host, blobRef.Value)).Should().Be((int)BlobLifecycleState.Committed);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_LargeBlob_StreamsWithoutBuffering(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(4 * 1024 * 1024);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);

        await using var download = await store.OpenReadAsync(blobRef, Ct);

        download.Should().NotBeNull();
        // The streaming path hands out the reader's wire stream, not a materialized buffer.
        download!.Content.Should().NotBeOfType<MemoryStream>();
        download.Metadata.Size.Should().Be(content.Length);
        (await ReadAllAsync(download, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_PartialReadThenDispose_ReleasesTheConnection(StoreHost kind) {
        var shared = await fixture.GetHostAsync(kind);

        // A two-connection pool with a short exhaustion timeout: one slot holds the session's connection, leaving
        // exactly one for the streaming read. If disposing a half-read download leaked its connection, the next read
        // could not open one and would throw on pool exhaustion.
        await using var host = new StoreTestHost(
            kind,
            shared.ConnectionString + ";Maximum Pool Size=2;Timeout=5",
            services => services.AddElarionPostgreSqlBlobStore());
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(2 * 1024 * 1024);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);

        var partial = await store.OpenReadAsync(blobRef, Ct);
        var few = new byte[16];
        await partial!.Content.ReadExactlyAsync(few, Ct);
        await partial.DisposeAsync();

        await using var second = await store.OpenReadAsync(blobRef, Ct);
        (await ReadAllAsync(second!, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task OpenReadAsync_MoreParallelDownloadsThanConnections_AllFinish(StoreHost kind, bool metadataFirst) {
        // A download that waited for a second connection while it held one would wait for the others, and they for it.
        await using var host = await CreateBoundedHostAsync(kind, 3);
        var content = Bytes(64 * 1024);
        var blobRef = await SaveAsync(host, content);

        async Task<byte[]> DownloadAsync() {
            await using var scope = host.CreateScope();
            var store = scope.Get<IBlobStore>();
            // As a streamed file does: the metadata for the headers, then the content.
            if (metadataFirst) (await store.GetMetadataAsync(blobRef, Ct)).Should().NotBeNull();
            await using var download = await store.OpenReadAsync(blobRef, Ct);
            await Task.Delay(100, Ct);
            return await ReadAllAsync(download!, Ct);
        }

        var downloads = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => DownloadAsync()));

        downloads.Should().AllSatisfy(downloaded => downloaded.Should().Equal(content));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_ARunningDownload_HoldsOneConnection(StoreHost kind) {
        await using var host = await CreateBoundedHostAsync(kind, 2);
        var content = Bytes(64 * 1024);
        var blobRef = await SaveAsync(host, content);
        await using var firstScope = host.CreateScope();
        await using var secondScope = host.CreateScope();
        await firstScope.Get<IBlobStore>().GetMetadataAsync(blobRef, Ct);
        await secondScope.Get<IBlobStore>().GetMetadataAsync(blobRef, Ct);

        // Both are open at once on a pool of two.
        await using var first = await firstScope.Get<IBlobStore>().OpenReadAsync(blobRef, Ct);
        await using var second = await secondScope.Get<IBlobStore>().OpenReadAsync(blobRef, Ct);

        (await ReadAllAsync(first!, Ct)).Should().Equal(content);
        (await ReadAllAsync(second!, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_WithoutContentToSend_ReturnsItsConnectionBeforeTheDownloadIsDisposed(StoreHost kind) {
        await using var host = await CreateBoundedHostAsync(kind, 1);
        var blobRef = await SaveAsync(host, []);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();

        await using var empty = await store.OpenReadAsync(blobRef, Ct);
        (await store.OpenReadAsync(new BlobRef { Value = "no-such-blob" }, Ct)).Should().BeNull();

        (await store.ExistsAsync(blobRef, Ct)).Should().BeTrue();
        empty!.Metadata.Size.Should().Be(0);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task GetMetadataAsync_ASessionWithAnOpenConnection_TakesNoSecondOne(StoreHost kind) {
        await using var host = await CreateBoundedHostAsync(kind, 1);
        var blobRef = await SaveAsync(host, Bytes(16));
        await using var scope = host.CreateScope();
        await scope.Session.QueryValueAsync<int>($"SELECT 1", Ct);

        (await scope.Get<IBlobStore>().GetMetadataAsync(blobRef, Ct))!.Size.Should().Be(16);
    }

    [Fact]
    public async Task OpenReadAsync_TheScopesDatabaseChangedAfterItsFirstStatement_IsRefused() {
        var shared = await fixture.GetHostAsync(StoreHost.Sql);
        var blobRef = await SaveAsync(shared, Bytes(16));
        await using var one = NpgsqlDataSource.Create(shared.ConnectionString);
        await using var other = NpgsqlDataSource.Create(shared.ConnectionString);
        var database = new RoutedDatabase { DataSource = one };
        await using var host = new StoreTestHost(StoreHost.Sql, shared.ConnectionString, services => {
            services.AddElarionPostgreSqlBlobStore();
            services.RemoveAll<ISqlDatabase>();
            services.AddSingleton<ISqlDatabase>(database);
        });
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        await using (await store.OpenReadAsync(blobRef, Ct)) {
        }

        // As a scope that changes its tenant after its first statement: the next read would run on another store.
        database.DataSource = other;

        await store.Awaiting(s => s.OpenReadAsync(blobRef, Ct)).Should().ThrowAsync<InvalidOperationException>();
        await store.Awaiting(s => s.GetMetadataAsync(blobRef, Ct)).Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>A host on the shared database whose pool holds <paramref name="connections"/> connections.</summary>
    private async Task<StoreTestHost> CreateBoundedHostAsync(StoreHost kind, int connections) {
        var shared = await fixture.GetHostAsync(kind);
        return new StoreTestHost(
            kind,
            $"{shared.ConnectionString};Maximum Pool Size={connections};Timeout=10",
            services => services.AddElarionPostgreSqlBlobStore());
    }

    private static async Task<BlobRef> SaveAsync(StoreTestHost host, byte[] content) {
        await using var scope = host.CreateScope();
        return await scope.Get<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(content), Ct);
    }

    private sealed class RoutedDatabase : ISqlDatabase {
        public required DbDataSource DataSource { get; set; }

        public DbDataSource GetDataSource() {
            return DataSource;
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_DoubleDispose_IsSafe(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(Bytes(1024)), Ct);

        var download = await store.OpenReadAsync(blobRef, Ct);
        await download!.DisposeAsync();

        await download.Invoking(d => d.DisposeAsync().AsTask()).Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_InsideTransaction_SeesTheUncommittedWrite(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(1024);

        await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);

        // A dedicated streaming connection could not see the uncommitted rows, so inside a transaction the store
        // reads on the session's own connection, one row per statement, never the whole blob into a buffer.
        await using var download = await store.OpenReadAsync(blobRef, Ct);
        download.Should().NotBeNull();
        download!.Content.Should().NotBeOfType<MemoryStream>();
        (await ReadAllAsync(download, Ct)).Should().Equal(content);
    }
}
