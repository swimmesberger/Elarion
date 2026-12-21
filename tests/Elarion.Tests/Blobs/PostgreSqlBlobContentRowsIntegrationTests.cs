using System.Data.Common;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Elarion.Abstractions;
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
/// The PostgreSQL blob store's content rows (ADR-0254), on a store whose rows hold 1 KiB, so a few kilobytes span
/// several rows: a save cuts a source of unknown length into rows, reads stream them row by row on both paths and from
/// any offset, a read in a transaction leaves the session free and fails loudly when the blob changes under it, and a
/// staged upload's appends become rows that completion hands to the blob without copying their bytes. A save or a
/// completion that fails inside the caller's transaction leaves what was stored, and a read closed early leaves the rest
/// of the blob on the server. Both hosts; skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobContentRowsIntegrationTests(PostgreSqlSmallRowBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlSmallRowBlobStoreFixture> {
    private const int RowSize = PostgreSqlSmallRowBlobStoreFixture.RowSize;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_SourceOfUnknownLength_IsCutIntoRowsOfTheRowSize_AndRoundTrips(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(5000);

        // Forward-only and without a ContentLength hint: nothing tells the store the length up front.
        var blobRef = await store.SaveAsync(NewRequest(), new NonSeekableStream(new MemoryStream(content)), Ct);

        (await RowsAsync(host, "blob_id", blobRef.Value)).Should().Equal(
            (0L, RowSize), (1024L, RowSize), (2048L, RowSize), (3072L, RowSize), (4096L, 904));
        var metadata = await store.GetMetadataAsync(blobRef, Ct);
        metadata!.Size.Should().Be(content.Length);
        metadata.ContentSha256.Should().Be(Sha256(content));
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, 0, 0)]
    [InlineData(StoreHost.EntityFrameworkCore, 4096, 4)]
    [InlineData(StoreHost.Sql, 0, 0)]
    [InlineData(StoreHost.Sql, 4096, 4)]
    public async Task SaveAsync_EmptyOrAWholeNumberOfRows_WritesNoEmptyRow(StoreHost kind, int length, int rows) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Bytes(length);

        var blobRef = await store.SaveAsync(NewRequest(), new NonSeekableStream(new MemoryStream(content)), Ct);

        (await RowsAsync(host, "blob_id", blobRef.Value)).Should().HaveCount(rows);
        (await store.GetMetadataAsync(blobRef, Ct))!.ContentSha256.Should().Be(Sha256(content));
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_Overwrite_ReplacesEveryRowOfTheOldContent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var request = NewRequest();
        var shorter = Random(1500, 7);

        await store.SaveAsync(request, new MemoryStream(Bytes(5000)), Ct);
        var blobRef = await store.SaveAsync(request, new MemoryStream(shorter), Ct);

        (await RowsAsync(host, "blob_id", blobRef.Value)).Should().Equal((0L, RowSize), (1024L, 476));
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(shorter);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_Streaming_ReadsEveryRowInSmallReads(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(10_000, 1);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);

        await using var download = await store.OpenReadAsync(blobRef, Ct);

        (await ReadInPiecesAsync(download!.Content, 333)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_Streaming_KeepsReadingTheContentItStartedWith_WhenTheBlobIsSavedAgain(
        StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var request = NewRequest();
        var original = Random(8000, 2);
        BlobRef blobRef;
        await using (var seed = host.CreateScope()) {
            blobRef = await seed.Get<IBlobStore>().SaveAsync(request, new MemoryStream(original), Ct);
        }

        await using var reader = host.CreateScope();
        await using var download = await reader.Get<IBlobStore>().OpenReadAsync(blobRef, Ct);
        var first = new byte[1000];
        await download!.Content.ReadExactlyAsync(first, Ct);
        await using (var writer = host.CreateScope()) {
            await writer.Get<IBlobStore>().SaveAsync(request, new MemoryStream(Random(8000, 3)), Ct);
        }

        // One statement reads on one snapshot: the rows of the old content stay visible to it.
        var rest = await ReadInPiecesAsync(download.Content, 4096);
        first.Concat(rest).Should().Equal(original);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_InsideTransaction_ReadsRowByRow_AndLeavesTheSessionFreeBetweenRows(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(5000, 4);

        await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var blobRef = await store.SaveAsync(NewRequest(), new NonSeekableStream(new MemoryStream(content)), Ct);
        await using var download = await store.OpenReadAsync(blobRef, Ct);
        var first = new byte[1500];
        await download!.Content.ReadExactlyAsync(first, Ct);

        // No reader is left open on the session's connection, so the handler's next statement runs.
        (await scope.Session.QueryValueAsync<long>(
                $"SELECT count(*) FROM blob_contents WHERE blob_id = {blobRef.Value}", Ct))
            .Should().Be(5);
        var rest = await ReadInPiecesAsync(download.Content, 700);

        first.Concat(rest).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_InsideTransaction_GoesOnAfterTheCommit(StoreHost kind) {
        // A streamed file is written after the handler's transaction committed; the download it opened must still read.
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(5000, 5);
        BlobDownload? download;
        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
            download = await store.OpenReadAsync(blobRef, Ct);
            await transaction.CommitAsync(Ct);
        }

        await using (download) {
            (await ReadInPiecesAsync(download!.Content, 1000)).Should().Equal(content);
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_InsideTransaction_FailsWhenTheTransactionThatWroteTheBlobRollsBack(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        BlobDownload? download;
        await using (await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(Random(5000, 6)), Ct);
            download = await store.OpenReadAsync(blobRef, Ct);
            await download!.Content.ReadExactlyAsync(new byte[100], Ct);
        }

        await using (download) {
            var read = () => ReadInPiecesAsync(download.Content, 4096);
            await read.Should().ThrowAsync<IOException>();
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_InsideTransaction_FailsInsteadOfMixingContents_WhenTheBlobIsSavedAgain(
        StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var request = NewRequest();
        BlobRef blobRef;
        await using (var seed = host.CreateScope()) {
            blobRef = await seed.Get<IBlobStore>().SaveAsync(request, new MemoryStream(Random(5000, 8)), Ct);
        }

        await using var reader = host.CreateScope();
        await using var transaction = await reader.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await using var download = await reader.Get<IBlobStore>().OpenReadAsync(blobRef, Ct);
        await download!.Content.ReadExactlyAsync(new byte[1024], Ct);
        await using (var writer = host.CreateScope()) {
            // The same size, other bytes: only the hash tells the two contents apart.
            await writer.Get<IBlobStore>().SaveAsync(request, new MemoryStream(Random(5000, 9)), Ct);
        }

        var read = () => ReadInPiecesAsync(download.Content, 4096);
        await read.Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task OpenReadAsync_ARange_ReadsOnlyThoseBytes_OnBothPaths(StoreHost kind, bool inTransaction) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = (PostgreSqlBlobStore)scope.Get<IBlobStore>();
        var content = Random(5000, 10);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
        await using var transaction = inTransaction
            ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
            : null;

        async Task<byte[]> RangeAsync(long offset, long? length) {
            await using var download = await store.OpenReadAsync(blobRef, new BlobReadOptions { Offset = offset, Length = length }, Ct);
            download!.Metadata.Size.Should().Be(content.Length);
            var bytes = await ReadInPiecesAsync(download.Content, 300);
            download.Range.Should().Be(
                new ByteRange { Offset = Math.Min(offset, content.Length), Length = bytes.Length });
            return bytes;
        }

        (await RangeAsync(1500, 2000)).Should().Equal(content[1500..3500]);
        (await RangeAsync(1024, 1024)).Should().Equal(content[1024..2048]);
        (await RangeAsync(1023, 2)).Should().Equal(content[1023..1025]);
        (await RangeAsync(0, 1)).Should().Equal(content[..1]);
        (await RangeAsync(1500, 0)).Should().BeEmpty();
        (await RangeAsync(5000, null)).Should().BeEmpty();
        (await RangeAsync(4990, 100)).Should().Equal(content[4990..]);
        (await RangeAsync(3000, null)).Should().Equal(content[3000..]);
        (await RangeAsync(6000, 10)).Should().BeEmpty();
        (await RangeAsync(3000, long.MaxValue)).Should().Equal(content[3000..]);

        var missing = new BlobRef { Value = "no-such-blob" };
        (await store.OpenReadAsync(missing, new BlobReadOptions { Offset = 1, Length = 1 }, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task OpenReadAsync_AnEmptyBlob_HasEveryRange_AndNoBytes(StoreHost kind, bool inTransaction) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(), Ct);
        await using var transaction = inTransaction
            ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
            : null;

        foreach (var options in new[] {
                     BlobReadOptions.Whole, new BlobReadOptions { Offset = 5 }, new BlobReadOptions { Length = 5 }
                 }) {
            await using var download = await store.OpenReadAsync(blobRef, options, Ct);

            download!.Range.Should().Be(new ByteRange { Offset = 0, Length = 0 });
            (await ReadInPiecesAsync(download.Content, 10)).Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_ARangeOfABlobSavedInTheSameUnitOfWork_ReadsItsOwnBytes(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(5000, 41);
        await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);

        await using var download = await store.OpenReadAsync(
            blobRef, new BlobReadOptions { Offset = 1000, Length = 3000 }, Ct);

        (await ReadInPiecesAsync(download!.Content, 700)).Should().Equal(content[1000..4000]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenReadAsync_ASmallRangeOfALargeBlob_ReceivesAFewRows(bool inTransaction) {
        await using var host = await fixture.CreateHostAsync(
            StoreHost.Sql,
            services => services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = 1024 * 1024));
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        const int size = 32 * 1024 * 1024;
        const int offset = size / 2 - 1000;
        var content = Random(size, 42);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
        await using var transaction = inTransaction
            ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
            : null;

        long received;
        using (var traffic = new ReceivedBytes(host.ConnectionString)) {
            await using var download = await store.OpenReadAsync(
                blobRef, new BlobReadOptions { Offset = offset, Length = 2000 }, Ct);
            (await ReadInPiecesAsync(download!.Content, 4096)).Should().Equal(content[offset..(offset + 2000)]);
            received = traffic.Total;
        }

        // The part crosses a row boundary, so at most its two rows, and not the 32 MiB of the blob.
        received.Should().BeInRange(2000, 3 * 1024 * 1024);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AppendAsync_CutsEachChunkIntoRows_AndCompletionRecordsSizeAndHash(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var payload = Random(3100, 11);
        var upload = await staging.CreateAsync(PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(null), Ct);

        await staging.AppendAsync(upload.Id, 0, new NonSeekableStream(new MemoryStream(payload[..3000])), Ct);
        (await staging.AppendAsync(upload.Id, 3000, new MemoryStream(payload[3000..]), Ct)).Offset.Should().Be(3100);

        (await RowsAsync(host, "upload_id", upload.Id)).Should().Equal(
            (0L, RowSize), (1024L, RowSize), (2048L, 952), (3000L, 100));
        var completed = await staging.CompleteAsync(
            upload.Id, PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion(), Ct);
        var blobs = scope.Get<IBlobStore>();
        var metadata = await blobs.GetMetadataAsync(completed.BlobRef!.Value, Ct);
        metadata!.Size.Should().Be(payload.Length);
        metadata.ContentSha256.Should().Be(Sha256(payload));
        (await blobs.ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().Equal(payload);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AppendAsync_AnotherAppendAdvancesTheOffsetMidChunk_TheRestOfTheChunkIsAConflict(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        string uploadId;
        await using (var setup = host.CreateScope()) {
            uploadId = (await setup.Get<IStagedUploadStore>()
                .CreateAsync(PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(null), Ct)).Id;
        }

        var first = Random(3000, 12);
        var other = Random(500, 13);
        await using var scope = host.CreateScope();
        // While the first append reads its second row, a second request appends at the offset its first row reached.
        var chunk = new InterceptingStream(new MemoryStream(first), RowSize, async () => {
            await using var concurrent = host.CreateScope();
            await concurrent.Get<IStagedUploadStore>().AppendAsync(uploadId, RowSize, new MemoryStream(other), Ct);
        });

        var append = () => scope.Get<IStagedUploadStore>().AppendAsync(uploadId, 0, chunk, Ct);

        await append.Should().ThrowAsync<StagedUploadConflictException>();
        await using var verify = host.CreateScope();
        var staging = verify.Get<IStagedUploadStore>();
        (await staging.GetAsync(uploadId, Ct))!.Offset.Should().Be(RowSize + other.Length);
        var completed = await staging.CompleteAsync(uploadId, PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion(), Ct);
        (await verify.Get<IBlobStore>().ReadAllBytesAsync(completed.BlobRef!.Value, Ct))
            .Should().Equal(first[..RowSize].Concat(other));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AppendAsync_ChunkBreaksOff_KeepsTheRowsItFinished_AndTheUploadResumesThere(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var payload = Random(4000, 14);
        var upload = await staging.CreateAsync(PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(4000), Ct);

        // The client's connection drops after 2500 bytes: two whole rows arrived.
        var broken = () => staging.AppendAsync(upload.Id, 0, new BreakingStream(payload, 2500), Ct);
        await broken.Should().ThrowAsync<IOException>();

        var resumed = await staging.GetAsync(upload.Id, Ct);
        resumed!.Offset.Should().Be(2 * RowSize);
        await staging.AppendAsync(upload.Id, resumed.Offset, new MemoryStream(payload[(2 * RowSize)..]), Ct);
        var completed = await staging.CompleteAsync(upload.Id, PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion(), Ct);
        (await scope.Get<IBlobStore>().ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().Equal(payload);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_HandsTheRowsToTheBlob_WithoutWritingTheirBytesAgain(StoreHost kind) {
        // Rows of 64 KiB, so their data is stored out of line in the TOAST table; a database of its own, so only this
        // test writes to it. An UPDATE that leaves content alone keeps the stored value: the TOAST table does not grow.
        await using var host = await fixture.CreateHostAsync(
            kind, services => services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = 64 * 1024));
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var payload = Random(1024 * 1024, 15);
        var upload = await staging.CreateAsync(PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(payload.Length), Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(payload), Ct);
        var staged = await RowIdsAsync(host, "upload_id", upload.Id);
        var toastBefore = await ToastSizeAsync(host);

        var completed = await staging.CompleteAsync(upload.Id, PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion(), Ct);

        staged.Should().HaveCount(16);
        (await RowIdsAsync(host, "blob_id", completed.BlobRef!.Value.Value)).Should().Equal(staged);
        toastBefore.Should().BeGreaterThanOrEqualTo(payload.Length);
        (await ToastSizeAsync(host)).Should().Be(toastBefore);
        (await scope.Get<IBlobStore>().ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().Equal(payload);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_OverAnExistingBlobOfTheSameName_ReplacesItsRows(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var creation = PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(2000);
        var existing = await scope.Get<IBlobStore>().SaveAsync(
            NewRequest(creation.Container, creation.Name) with {
                InitialState = BlobLifecycleState.Pending, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            },
            new MemoryStream(Random(5000, 16)),
            Ct);
        var payload = Random(2000, 17);
        var upload = await staging.CreateAsync(creation, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(payload), Ct);

        var completed = await staging.CompleteAsync(upload.Id, PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion(), Ct);

        completed.BlobRef.Should().Be(existing);
        (await RowsAsync(host, "blob_id", existing.Value)).Should().Equal((0L, RowSize), (1024L, 976));
        (await scope.Get<IBlobStore>().ReadAllBytesAsync(existing, Ct)).Should().Equal(payload);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteAsync_StagedUpload_DeletesTheRowsItHolds(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var upload = await staging.CreateAsync(PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(null), Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(Random(3000, 18)), Ct);

        await staging.DeleteAsync(upload.Id, Ct);

        (await RowsAsync(host, "upload_id", upload.Id)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_IntoAnotherBlobStore_StreamsTheRowsIntoIt_AndDropsThem(StoreHost kind) {
        var other = new FakeBlobStore();
        await using var host = await fixture.CreateHostAsync(kind, services => {
            services.RemoveAll<IBlobStore>();
            services.AddSingleton<IBlobStore>(other);
        });
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var payload = Random(3000, 19);
        var upload = await staging.CreateAsync(PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(3000), Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(payload), Ct);

        var completed = await staging.CompleteAsync(upload.Id, PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion(), Ct);

        completed.BlobRef.Should().NotBeNull();
        other.LastContent.Should().Equal(payload);
        other.LastRequest!.InitialState.Should().Be(BlobLifecycleState.Pending);
        (await RowsAsync(host, "upload_id", upload.Id)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_OverwriteFailsInsideTheCallersTransaction_KeepsTheStoredBlob_WhenTheCallerCommits(
        StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var request = NewRequest();
        var original = Random(5000, 30);
        var tag = Guid.CreateVersion7().ToString("N");
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var blobRef = await store.SaveAsync(request, new MemoryStream(original), Ct);
        var stored = await store.GetMetadataAsync(blobRef, Ct);

        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            await scope.WriteBusinessRowAsync(tag, Ct);
            // The source breaks after two whole rows; the handler catches the failure and commits what it did itself.
            var overwrite = () => store.SaveAsync(
                request with { ContentType = "text/plain" }, new BreakingStream(Random(4000, 31), 2500), Ct);
            await overwrite.Should().ThrowAsync<IOException>();
            await transaction.CommitAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        (await store.GetMetadataAsync(blobRef, Ct)).Should().BeEquivalentTo(stored);
        (await RowsAsync(host, "blob_id", blobRef.Value)).Should().Equal(
            (0L, RowSize), (1024L, RowSize), (2048L, RowSize), (3072L, RowSize), (4096L, 904));
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(original);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_NewBlobIsCancelledInsideTheCallersTransaction_LeavesNothingBehind_WhenTheCallerCommits(
        StoreHost kind) {
        // A database of its own, so an orphaned row of any blob shows.
        await using var host = await fixture.CreateHostAsync(kind);
        var request = NewRequest();
        await using var scope = host.CreateScope();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var source = new InterceptingStream(
            new MemoryStream(Random(4000, 32)), 2 * RowSize, () => cancellation.CancelAsync());

        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            // The token that ended the save must not keep the store from taking back what the save wrote.
            var save = () => scope.Get<IBlobStore>().SaveAsync(request, source, cancellation.Token);
            await save.Should().ThrowAsync<OperationCanceledException>();
            await transaction.CommitAsync(Ct);
        }

        (await ExistsByNameAsync(host, request)).Should().BeFalse();
        (await host.ScalarAsync<long>("SELECT count(*) FROM blob_contents")).Should().Be(0);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, 0)]
    [InlineData(StoreHost.EntityFrameworkCore, 10)]
    [InlineData(StoreHost.EntityFrameworkCore, 9000)]
    [InlineData(StoreHost.Sql, 0)]
    [InlineData(StoreHost.Sql, 10)]
    [InlineData(StoreHost.Sql, 9000)]
    public async Task SaveAsync_SeekableSource_IgnoresAWrongContentLength_AndRecordsTheActualSize(
        StoreHost kind,
        long contentLength) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(3000, 33);

        var blobRef = await store.SaveAsync(
            NewRequest() with { ContentLength = contentLength }, new MemoryStream(content), Ct);

        (await store.GetMetadataAsync(blobRef, Ct))!.Size.Should().Be(content.Length);
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task SaveAsync_ABlobOverItself_KeepsItsContent(StoreHost kind, bool inTransaction) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var request = NewRequest();
        var content = Random(5000, 34);
        var blobRef = await store.SaveAsync(request, new MemoryStream(content), Ct);

        await using (var transaction = inTransaction
                         ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                         : null) {
            // As an application that corrects a content type does.
            await using var download = await store.OpenReadAsync(blobRef, Ct);
            (await store.SaveAsync(request with { ContentType = "text/plain" }, download!.Content, Ct))
                .Should().Be(blobRef);
            if (transaction is not null) await transaction.CommitAsync(Ct);
        }

        (await RowsAsync(host, "blob_id", blobRef.Value)).Should().Equal(
            (0L, RowSize), (1024L, RowSize), (2048L, RowSize), (3072L, RowSize), (4096L, 904));
        var metadata = await store.GetMetadataAsync(blobRef, Ct);
        metadata!.ContentType.Should().Be("text/plain");
        metadata.Size.Should().Be(content.Length);
        metadata.ContentSha256.Should().Be(Sha256(content));
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task OpenReadAsync_Streaming_ClosedEarly_DoesNotReadTheRestOfTheBlob(StoreHost kind, bool synchronously) {
        await using var host = await fixture.CreateHostAsync(
            kind, services => services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = 1024 * 1024));
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        const int size = 48 * 1024 * 1024;
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(Random(size, 35)), Ct);

        long received;
        using (var traffic = new ReceivedBytes(host.ConnectionString)) {
            var download = await store.OpenReadAsync(blobRef, Ct);
            await download!.Content.ReadExactlyAsync(new byte[4096], Ct);
            // Closing the content is enough: that is all a framework that was handed the stream does.
            // ReSharper disable once MethodHasAsyncOverload
            if (synchronously) download.Content.Dispose();
            else await download.Content.DisposeAsync();
            await download.DisposeAsync();
            received = traffic.Total;
        }

        // What was on its way when the read was given up still arrives: socket buffers, not the blob.
        received.Should().BeInRange(4096, size / 2);
        // The connection went back to the pool in working order.
        (await store.GetContentSha256Async(blobRef, Ct)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task OpenReadAsync_ReadSynchronously_ReturnsTheSameBytes_OnBothPaths(StoreHost kind, bool inTransaction) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = (PostgreSqlBlobStore)scope.Get<IBlobStore>();
        var content = Random(5000, 36);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), Ct);
        await using var transaction = inTransaction
            ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
            : null;

        // From the middle of the second row, so the synchronous read also skips bytes and crosses rows.
        await using var download = await store.OpenReadAsync(blobRef, new BlobReadOptions { Offset = 1500 }, Ct);
        using var memory = new MemoryStream();
        var piece = new byte[700];
        int read;
        // ReSharper disable once MethodHasAsyncOverloadWithCancellation
        while ((read = download!.Content.Read(piece, 0, piece.Length)) > 0) memory.Write(piece, 0, read);

        memory.ToArray().Should().Equal(content[1500..]);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_BlobChangesBetweenItsMetadataAndItsContent_ReadsBothAgain(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var content = Random(3000, 37);
        var blobRef = await scope.Get<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(content), Ct);
        var database = new ChangingDatabase(scope.Get<ISqlDatabase>(), host.ConnectionString, blobRef.Value, 2);
        var store = ActivatorUtilities.CreateInstance<PostgreSqlBlobStore>(scope.Services, database);

        await using var download = await store.OpenReadAsync(blobRef, Ct);

        // The third attempt found the metadata of the second change, and the content under it.
        database.Opened.Should().Be(3);
        download!.Metadata.ContentSha256.Should().Be("change-2");
        (await ReadInPiecesAsync(download.Content, 1000)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OpenReadAsync_BlobChangesOnEveryAttempt_FailsAfterThree(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var blobRef = await scope.Get<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(Random(3000, 38)), Ct);
        var database = new ChangingDatabase(scope.Get<ISqlDatabase>(), host.ConnectionString, blobRef.Value, int.MaxValue);
        var store = ActivatorUtilities.CreateInstance<PostgreSqlBlobStore>(scope.Services, database);

        var open = () => store.OpenReadAsync(blobRef, Ct);

        await open.Should().ThrowAsync<IOException>();
        database.Opened.Should().Be(3);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_FailsInsideTheCallersTransaction_KeepsTheUploadAndTheStoredBlob_WhenTheCallerCommits(
        StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var creation = PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(3000);
        var original = Random(2000, 39);
        var existing = await scope.Get<IBlobStore>().SaveAsync(
            NewRequest(creation.Container, creation.Name) with {
                InitialState = BlobLifecycleState.Pending, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            },
            new MemoryStream(original),
            Ct);
        var upload = await staging.CreateAsync(creation, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(Random(3000, 40)), Ct);
        // A row lost behind the store's back: completion notices only after it has replaced the existing blob's rows.
        await host.ScalarAsync<long>(
            "WITH lost AS (DELETE FROM blob_contents WHERE upload_id = $1 AND byte_offset = 2048 RETURNING id) " +
            "SELECT count(*) FROM lost", upload.Id);

        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            var complete = () => staging.CompleteAsync(
                upload.Id, PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion(), Ct);
            await complete.Should().ThrowAsync<InvalidOperationException>();
            await transaction.CommitAsync(Ct);
        }

        (await RowsAsync(host, "upload_id", upload.Id)).Should().Equal((0L, RowSize), (1024L, RowSize));
        (await scope.Get<IBlobStore>().ReadAllBytesAsync(existing, Ct)).Should().Equal(original);
    }

    /// <summary>The (offset, length) of each content row of one owner, in offset order, read past the store.</summary>
    internal static async Task<List<(long Offset, int Length)>> RowsAsync(StoreTestHost host, string column, string owner) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"SELECT byte_offset, octet_length(content) FROM blob_contents WHERE {column} = $1 ORDER BY byte_offset",
            connection);
        command.Parameters.Add(new NpgsqlParameter { Value = owner });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(long, int)>();
        while (await reader.ReadAsync(Ct)) rows.Add((reader.GetInt64(0), reader.GetInt32(1)));

        return rows;
    }

    private static async Task<long[]> RowIdsAsync(StoreTestHost host, string column, string owner) {
        return await host.ScalarAsync<long[]>(
            $"SELECT array_agg(id ORDER BY byte_offset) FROM blob_contents WHERE {column} = $1", owner);
    }

    /// <summary>The size of the TOAST table of <c>blob_contents</c>, where row data over about 2 KB is stored.</summary>
    internal static Task<long> ToastSizeAsync(StoreTestHost host) {
        return host.ScalarAsync<long>(
            "SELECT pg_relation_size(reltoastrelid) FROM pg_class WHERE relname = 'blob_contents'");
    }

    internal static byte[] Random(int count, int seed) {
        // Incompressible, as uploaded files mostly are; seeded, so a failure repeats.
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static async Task<byte[]> ReadInPiecesAsync(Stream content, int pieceSize) {
        using var memory = new MemoryStream();
        var piece = new byte[pieceSize];
        int read;
        while ((read = await content.ReadAsync(piece, Ct)) > 0) memory.Write(piece, 0, read);

        return memory.ToArray();
    }

    /// <summary>Runs <c>trigger</c> once, when a read first reaches <c>position</c>.</summary>
    private sealed class InterceptingStream(Stream inner, long position, Func<Task> trigger) : Stream {
        private long _read;
        private bool _triggered;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            if (!_triggered && _read >= position) {
                _triggered = true;
                await trigger();
            }

            var read = await inner.ReadAsync(buffer, cancellationToken);
            _read += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) {
            throw new NotSupportedException();
        }

        public override void Flush() {
        }

        public override long Seek(long offset, SeekOrigin origin) {
            throw new NotSupportedException();
        }

        public override void SetLength(long value) {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// The bytes Npgsql received from one database while this is alive. Its meter tags every measurement with the pool,
    /// so a database of the test's own keeps other tests' traffic out.
    /// </summary>
    internal sealed class ReceivedBytes : IDisposable {
        private readonly MeterListener _listener = new();
        private long _total;

        public ReceivedBytes(string connectionString) {
            var database = "Database=" + new NpgsqlConnectionStringBuilder(connectionString).Database + ";";
            _listener.InstrumentPublished = (instrument, listener) => {
                if (instrument is { Meter.Name: "Npgsql", Name: "db.client.operation.npgsql.bytes_read" })
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, bytes, tags, _) => {
                foreach (var tag in tags)
                    if (tag.Value is string pool && (pool + ";").Contains(database, StringComparison.Ordinal))
                        Interlocked.Add(ref _total, bytes);
            });
            _listener.Start();
        }

        public long Total => Interlocked.Read(ref _total);

        public void Dispose() {
            _listener.Dispose();
        }
    }

    /// <summary>
    /// Changes the blob the first <c>changes</c> times the store asks for the data source of a streaming read, which is
    /// between the blob's metadata and its content.
    /// </summary>
    private sealed class ChangingDatabase(ISqlDatabase inner, string connectionString, string blobId, int changes)
        : ISqlDatabase {
        public int Opened { get; private set; }

        public DbDataSource GetDataSource() {
            if (++Opened <= changes) {
                using var connection = new NpgsqlConnection(connectionString);
                connection.Open();
                using var command = new NpgsqlCommand(
                    "UPDATE stored_blobs SET content_sha256 = $1 WHERE id = $2", connection);
                command.Parameters.Add(new NpgsqlParameter { Value = $"change-{Opened}" });
                command.Parameters.Add(new NpgsqlParameter { Value = blobId });
                command.ExecuteNonQuery();
            }

            return inner.GetDataSource();
        }
    }

    /// <summary>Hands out <c>breakAt</c> bytes of <c>content</c>, then fails as a dropped connection does.</summary>
    private sealed class BreakingStream(byte[] content, int breakAt) : Stream {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            if (_position >= breakAt) throw new IOException("The client's connection dropped.");

            var count = Math.Min(buffer.Length, breakAt - _position);
            content.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) {
            throw new NotSupportedException();
        }

        public override void Flush() {
        }

        public override long Seek(long offset, SeekOrigin origin) {
            throw new NotSupportedException();
        }

        public override void SetLength(long value) {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) {
            throw new NotSupportedException();
        }
    }
}

/// <summary>The blob suites' stores with content rows of 1 KiB, so a few kilobytes of content span several rows.</summary>
public sealed class PostgreSqlSmallRowBlobStoreFixture : PostgreSqlStoreFixture {
    public const int RowSize = 1024;

    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = RowSize);
        services.AddElarionPostgreSqlStagedUploads();
    }
}
