using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;

namespace Elarion.Tests.Blobs;

/// <summary>
/// The PostgreSQL blob stores join the caller's unit of work on the SQL session (ADR-0142, ADR-0145), in both hosts:
/// a save commits or rolls back with the handler's business row (written through the EF Core context or the session),
/// metadata and streamed <c>bytea</c> content together; a delete's content row cascades with its metadata row; a
/// staged upload's completion lands its blob with the caller's transaction. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobStoreTransactionTests(PostgreSqlBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlBlobStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_CommittedUnitOfWork_PersistsTheBusinessRowMetadataAndContent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var tag = Guid.NewGuid().ToString("N");
        BlobRef blobRef;

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(tag, Ct);
            blobRef = await scope.Get<IBlobStore>().SaveAsync(NewRequest(), new MemoryStream(Bytes(256)), Ct);
            await transaction.CommitAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        (await StateAsync(host, blobRef.Value)).Should().Be((int)BlobLifecycleState.Committed);
        (await ContentRowCountAsync(host, blobRef.Value)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_RolledBackUnitOfWork_PersistsNeitherTheBusinessRowNorMetadataNorContent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var tag = Guid.NewGuid().ToString("N");
        var request = NewRequest();
        BlobRef blobRef;

        await using (var scope = host.CreateScope()) {
            // Disposed without a commit: the unit of work rolls back.
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(tag, Ct);
            blobRef = await scope.Get<IBlobStore>().SaveAsync(request, new MemoryStream(Bytes(256)), Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
        (await ExistsByNameAsync(host, request)).Should().BeFalse();
        (await ContentRowCountAsync(host, blobRef.Value)).Should().Be(0);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteAsync_CommittedUnitOfWork_RemovesMetadataAndCascadesContent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var blobRef = await SeedAsync(host);

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IBlobStore>().DeleteAsync(blobRef, Ct)).Should().BeTrue();
            await transaction.CommitAsync(Ct);
        }

        (await StateAsync(host, blobRef.Value)).Should().Be(-1);
        (await ContentRowCountAsync(host, blobRef.Value)).Should().Be(0);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteAsync_RolledBackUnitOfWork_KeepsMetadataAndContent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var blobRef = await SeedAsync(host);

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IBlobStore>().DeleteAsync(blobRef, Ct)).Should().BeTrue();
        }

        (await StateAsync(host, blobRef.Value)).Should().Be((int)BlobLifecycleState.Committed);
        (await ContentRowCountAsync(host, blobRef.Value)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CommitAsync_RolledBackUnitOfWork_LeavesTheBlobPending(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var tag = Guid.NewGuid().ToString("N");
        var blobRef = await SeedAsync(host, NewPendingRequest(DateTimeOffset.UtcNow.AddHours(1)));

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(tag, Ct);
            (await scope.Get<IBlobLifecycle>().CommitAsync(blobRef, Ct)).Should().BeTrue();
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
        (await StateAsync(host, blobRef.Value)).Should().Be((int)BlobLifecycleState.Pending);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task StagedUploadCompletion_RolledBackUnitOfWork_LeavesTheSessionOpenAndWritesNoBlob(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var creation = PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(3);
        string uploadId;
        await using (var seed = host.CreateScope()) {
            var staging = seed.Get<IStagedUploadStore>();
            uploadId = (await staging.CreateAsync(creation, Ct)).Id;
            await staging.AppendAsync(uploadId, 0, new MemoryStream([1, 2, 3]), Ct);
        }

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IStagedUploadStore>().CompleteAsync(
                    uploadId, PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion(), Ct))
                .BlobRef.Should().NotBeNull();
        }

        await using var verify = host.CreateScope();
        var session = await verify.Get<IStagedUploadStore>().GetAsync(uploadId, Ct);
        session!.BlobRef.Should().BeNull();
        session.Offset.Should().Be(3);
        (await ExistsByNameAsync(host, NewRequest(creation.Container, creation.Name!))).Should().BeFalse();
    }

    private static async Task<BlobRef> SeedAsync(StoreTestHost host, BlobUploadRequest? request = null) {
        await using var scope = host.CreateScope();
        return await scope.Get<IBlobStore>().SaveAsync(request ?? NewRequest(), new MemoryStream(Bytes(256)), Ct);
    }
}
