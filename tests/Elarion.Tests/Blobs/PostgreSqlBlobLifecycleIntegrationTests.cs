using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Integration tests for the pending/commit/garbage-collection lifecycle of the PostgreSQL blob store on the SQL session
/// (ADR-0145), in both hosts. Each test uses a container of its own, so the tests stay isolated; they skip when Docker
/// is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobLifecycleIntegrationTests(PostgreSqlBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlBlobStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Past = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Future = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_Pending_WritesStateAndExpiry(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);

        var blobRef = await SaveAsync(host, NewPendingRequest(Future));

        await using var scope = host.CreateScope();
        var metadata = await scope.Get<IBlobStore>().GetMetadataAsync(blobRef, Ct);
        metadata!.State.Should().Be(BlobLifecycleState.Pending);
        (await ExpiresAtAsync(host, blobRef.Value)).Should().Be(Future);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_Default_IsCommittedWithoutExpiry(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);

        var blobRef = await SaveAsync(host, NewRequest());

        await using var scope = host.CreateScope();
        var metadata = await scope.Get<IBlobStore>().GetMetadataAsync(blobRef, Ct);
        metadata!.State.Should().Be(BlobLifecycleState.Committed);
        (await ExpiresAtAsync(host, blobRef.Value)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CommitAsync_OutsideATransaction_PromotesPendingAndClearsExpiry_AtOnce(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var blobRef = await SaveAsync(host, NewPendingRequest(Future));

        await using (var scope = host.CreateScope()) {
            (await scope.Get<IBlobLifecycle>().CommitAsync(blobRef, Ct)).Should().BeTrue();
        }

        await using var verify = host.CreateScope();
        var metadata = await verify.Get<IBlobStore>().GetMetadataAsync(blobRef, Ct);
        metadata!.State.Should().Be(BlobLifecycleState.Committed);
        (await ExpiresAtAsync(host, blobRef.Value)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CommitAsync_AlreadyCommitted_IsIdempotent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var blobRef = await SaveAsync(host, NewRequest());

        await using var scope = host.CreateScope();
        (await scope.Get<IBlobLifecycle>().CommitAsync(blobRef, Ct)).Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CommitAsync_MissingBlob_ReturnsFalse(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);

        await using var scope = host.CreateScope();
        (await scope.Get<IBlobLifecycle>().CommitAsync(new BlobRef { Value = Guid.NewGuid().ToString() }, Ct))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteExpiredPendingAsync_DeletesOnlyExpiredPending(StoreHost kind) {
        // A database of its own: the sweep reaches every expired pending blob, not only this test's.
        await using var host = await fixture.CreateHostAsync(kind);
        var expiredRef = await SaveAsync(host, NewPendingRequest(Past));
        var futureRef = await SaveAsync(host, NewPendingRequest(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var committedRef = await SaveAsync(host, NewRequest());

        int deleted;
        await using (var scope = host.CreateScope()) {
            deleted = await scope.Get<IBlobLifecycle>().DeleteExpiredPendingAsync(
                new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), 100, Ct);
        }

        deleted.Should().Be(1);
        (await StateAsync(host, expiredRef.Value)).Should().Be(-1);
        (await StateAsync(host, futureRef.Value)).Should().Be((int)BlobLifecycleState.Pending);
        (await StateAsync(host, committedRef.Value)).Should().Be((int)BlobLifecycleState.Committed);
        // The deleted blob's content cascaded away; the survivors' content is untouched.
        (await ContentRowCountAsync(host, expiredRef.Value)).Should().Be(0);
        (await ContentRowCountAsync(host, futureRef.Value)).Should().Be(1);
        (await ContentRowCountAsync(host, committedRef.Value)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteExpiredPendingAsync_RespectsBatchSize(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        for (var i = 0; i < 3; i++) await SaveAsync(host, NewPendingRequest(Past));

        await using var scope = host.CreateScope();
        var lifecycle = scope.Get<IBlobLifecycle>();

        (await lifecycle.DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, 2, Ct)).Should().Be(2);
        (await lifecycle.DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, 2, Ct)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Commit_BeforeSweep_KeepsBlob(StoreHost kind) {
        // Race rows 1/2: once committed, the partial index no longer matches, so the sweep skips the blob.
        await using var host = await fixture.CreateHostAsync(kind);
        var blobRef = await SaveAsync(host, NewPendingRequest(Past));

        await using (var scope = host.CreateScope()) {
            (await scope.Get<IBlobLifecycle>().CommitAsync(blobRef, Ct)).Should().BeTrue();
        }

        await using (var gc = host.CreateScope()) {
            (await gc.Get<IBlobLifecycle>().DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, 100, Ct)).Should().Be(0);
        }

        (await StateAsync(host, blobRef.Value)).Should().Be((int)BlobLifecycleState.Committed);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Sweep_BeforeCommit_LeavesNothingToCommit(StoreHost kind) {
        // Race row 3: the sweep wins, so a later commit finds nothing and returns false.
        await using var host = await fixture.CreateHostAsync(kind);
        var blobRef = await SaveAsync(host, NewPendingRequest(Past));

        await using (var gc = host.CreateScope()) {
            (await gc.Get<IBlobLifecycle>().DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, 100, Ct)).Should().Be(1);
        }

        await using var scope = host.CreateScope();
        (await scope.Get<IBlobLifecycle>().CommitAsync(blobRef, Ct)).Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_PendingOverCommittedBlob_ThrowsAndLeavesRowCommitted(StoreHost kind) {
        // A committed blob is already referenced by application data; a pre-upload transport re-saving its (container,
        // name) as pending must fail loud instead of silently making the blob GC-eligible.
        var host = await fixture.GetHostAsync(kind);
        var request = NewRequest();
        var blobRef = await SaveAsync(host, request);
        var downgrade = request with { InitialState = BlobLifecycleState.Pending, ExpiresAt = Future };

        await using (var scope = host.CreateScope()) {
            var act = async () =>
                await scope.Get<IBlobStore>().SaveAsync(downgrade, new MemoryStream(Bytes(8)), Ct);
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        await using var verify = host.CreateScope();
        var metadata = await verify.Get<IBlobStore>().GetMetadataAsync(blobRef, Ct);
        metadata!.State.Should().Be(BlobLifecycleState.Committed);
        metadata.Size.Should().Be(256);
        (await ExpiresAtAsync(host, blobRef.Value)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_PendingOverPendingBlob_ReplacesIt(StoreHost kind) {
        // Re-staging an uncommitted (pending) blob under the same name stays allowed: only the committed state is
        // protected from the downgrade.
        var host = await fixture.GetHostAsync(kind);
        var request = NewPendingRequest(Future);
        await SaveAsync(host, request);

        BlobRef blobRef;
        await using (var scope = host.CreateScope()) {
            blobRef = await scope.Get<IBlobStore>().SaveAsync(request, new MemoryStream(Bytes(16)), Ct);
        }

        await using var verify = host.CreateScope();
        var metadata = await verify.Get<IBlobStore>().GetMetadataAsync(blobRef, Ct);
        metadata!.State.Should().Be(BlobLifecycleState.Pending);
        metadata.Size.Should().Be(16);
    }

    private static async Task<BlobRef> SaveAsync(StoreTestHost host, BlobUploadRequest request) {
        await using var scope = host.CreateScope();
        return await scope.Get<IBlobStore>().SaveAsync(request, new MemoryStream(Bytes(256)), Ct);
    }
}
