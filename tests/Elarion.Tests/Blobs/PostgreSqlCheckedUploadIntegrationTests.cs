using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;
using static Elarion.Tests.Blobs.PostgreSqlBlobContentRowsIntegrationTests;
using static Elarion.Tests.Blobs.PostgreSqlStagedUploadStoreIntegrationTests;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Expected digests and the place a completion names (spec 0097, ADR-0258) in the PostgreSQL stores, on content rows of
/// 1 KiB and in both hosts: a mismatch leaves nothing visible and the blob before it untouched, in the store's own
/// transaction and in the caller's; the staged upload survives it; a completion into a place named only then moves the
/// rows without writing them again; and a repeated completion confirms only what the first one did. Skips when Docker is
/// unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlCheckedUploadIntegrationTests(PostgreSqlSmallRowBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlSmallRowBlobStoreFixture> {
    private static readonly string Wrong = new('a', 64);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SaveAsync_WithTheExpectedDigest_StoresTheBlob(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var content = Random(5000, 50);

        var blobRef = await store.SaveAsync(
            NewRequest() with { ExpectedContentSha256 = Sha256(content).ToUpperInvariant() }, new MemoryStream(content), Ct);

        (await store.GetMetadataAsync(blobRef, Ct))!.ContentSha256.Should().Be(Sha256(content));
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true, true)]
    [InlineData(StoreHost.Sql, false, true)]
    [InlineData(StoreHost.Sql, true, false)]
    [InlineData(StoreHost.Sql, true, true)]
    public async Task SaveAsync_WithAnotherDigest_FailsByName_AndLeavesWhatWasThere(
        StoreHost kind, bool inTransaction, bool exists) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var request = NewRequest();
        var original = Random(2500, 51);
        var content = Random(5000, 52);
        var tag = Guid.CreateVersion7().ToString("N");
        BlobRef? existing = exists ? await store.SaveAsync(request, new MemoryStream(original), Ct) : null;
        var stored = existing is { } blob ? await store.GetMetadataAsync(blob, Ct) : null;

        await using (var transaction = inTransaction
                         ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                         : null) {
            if (transaction is not null) await scope.WriteBusinessRowAsync(tag, Ct);
            var save = () => store.SaveAsync(
                request with { ContentType = "text/plain", ExpectedContentSha256 = Wrong }, new MemoryStream(content), Ct);

            var mismatch = (await save.Should().ThrowAsync<BlobDigestMismatchException>()).Which;
            mismatch.Expected.Should().Be(Wrong);
            mismatch.Actual.Should().Be(Sha256(content));
            // The caller catches it and commits its own writes.
            if (transaction is not null) await transaction.CommitAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(inTransaction ? 1 : 0);
        (await ExistsByNameAsync(host, request)).Should().Be(exists);
        (await host.ScalarAsync<long>("SELECT count(*) FROM blob_contents")).Should().Be(exists ? 3 : 0);
        if (existing is not { } kept) return;
        (await store.GetMetadataAsync(kept, Ct)).Should().BeEquivalentTo(stored);
        (await store.ReadAllBytesAsync(kept, Ct)).Should().Equal(original);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_IntoAPlaceNamedOnlyThen_ChecksTheDigest_AndWritesNoContentAgain(StoreHost kind) {
        // Rows of 64 KiB, so their data is stored out of line; a database of its own, so only this test writes to it.
        await using var host = await fixture.CreateHostAsync(
            kind, services => services.AddElarionPostgreSqlBlobStore(options => options.ContentRowSize = 64 * 1024));
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var content = Random(1024 * 1024, 53);
        var digest = Sha256(content);
        var upload = await staging.CreateAsync(NewCreation(null) with { Container = null, Name = null }, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(content[..700_000]), Ct);
        await staging.AppendAsync(upload.Id, 700_000, new MemoryStream(content[700_000..]), Ct);
        var rows = await RowIdsAsync(host, "upload_id", upload.Id);
        var toastBefore = await ToastSizeAsync(host);

        var completed = await staging.CompleteAsync(
            upload.Id,
            NewCompletion() with {
                Container = "final", Name = $"sha256/{digest}", ExpectedContentSha256 = digest,
                BlobState = BlobLifecycleState.Committed
            },
            Ct);

        var store = scope.Get<IBlobStore>();
        var metadata = await store.GetMetadataAsync(completed.BlobRef!.Value, Ct);
        metadata!.Container.Should().Be("final");
        metadata.Name.Should().Be($"sha256/{digest}");
        metadata.State.Should().Be(BlobLifecycleState.Committed);
        metadata.ContentSha256.Should().Be(digest);
        (await ExpiresAtAsync(host, metadata.Id)).Should().BeNull();
        (await RowIdsAsync(host, "blob_id", metadata.Id)).Should().Equal(rows);
        (await ToastSizeAsync(host)).Should().Be(toastBefore);
        (await store.ReadAllBytesAsync(completed.BlobRef.Value, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CompleteAsync_WithAnotherDigest_KeepsTheUploadAndTheBlobAtThePlace_AndCanBeRepaired(
        StoreHost kind, bool inTransaction) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var store = scope.Get<IBlobStore>();
        var original = Random(2000, 54);
        var content = Random(3000, 55);
        var creation = NewCreation(3000);
        var existing = await store.SaveAsync(
            NewRequest(creation.Container, creation.Name!), new MemoryStream(original), Ct);
        var stored = await store.GetMetadataAsync(existing, Ct);
        var upload = await staging.CreateAsync(creation, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(content), Ct);
        var completion = NewCompletion() with { BlobState = BlobLifecycleState.Committed };

        await using (var transaction = inTransaction
                         ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                         : null) {
            var complete = () => staging.CompleteAsync(
                upload.Id, completion with { ExpectedContentSha256 = Wrong }, Ct);
            (await complete.Should().ThrowAsync<BlobDigestMismatchException>()).Which.Actual.Should().Be(Sha256(content));
            if (transaction is not null) await transaction.CommitAsync(Ct);
        }

        (await store.GetMetadataAsync(existing, Ct)).Should().BeEquivalentTo(stored);
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(original);
        var kept = await staging.GetAsync(upload.Id, Ct);
        kept!.IsComplete.Should().BeFalse();
        kept.Offset.Should().Be(3000);

        // The digest was wrong, not the content: the same upload completes with the right one.
        var completed = await staging.CompleteAsync(
            upload.Id, completion with { ExpectedContentSha256 = Sha256(content) }, Ct);
        completed.BlobRef.Should().Be(existing);
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(content);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_WithAnotherDigest_TheUploadCanBeDeletedInstead(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var upload = await staging.CreateAsync(NewCreation(3000), Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(Random(3000, 56)), Ct);
        var complete = () => staging.CompleteAsync(
            upload.Id, NewCompletion() with { ExpectedContentSha256 = Wrong }, Ct);
        await complete.Should().ThrowAsync<BlobDigestMismatchException>();

        await staging.DeleteAsync(upload.Id, Ct);

        (await staging.GetAsync(upload.Id, Ct)).Should().BeNull();
        (await RowsAsync(host, "upload_id", upload.Id)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_NamesAnotherPlaceThanTheCreation_TheCompletionCounts_AndNoPlaceIsRefused(
        StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var creation = NewCreation(4) with { Name = null };
        var upload = await staging.CreateAsync(creation, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream([1, 2, 3, 4]), Ct);

        var nameless = () => staging.CompleteAsync(upload.Id, NewCompletion(), Ct);
        await nameless.Should().ThrowAsync<ArgumentException>();
        (await staging.GetAsync(upload.Id, Ct))!.IsComplete.Should().BeFalse();

        var completed = await staging.CompleteAsync(upload.Id, NewCompletion() with { Name = "named-late" }, Ct);
        var metadata = await scope.Get<IBlobStore>().GetMetadataAsync(completed.BlobRef!.Value, Ct);
        metadata!.Container.Should().Be(creation.Container);
        metadata.Name.Should().Be("named-late");
        metadata.State.Should().Be(BlobLifecycleState.Pending);

        var renamed = await staging.CreateAsync(NewCreation(0), Ct);
        completed = await staging.CompleteAsync(
            renamed.Id, NewCompletion() with { Container = "elsewhere", Name = $"late-{renamed.Id}" }, Ct);
        metadata = await scope.Get<IBlobStore>().GetMetadataAsync(completed.BlobRef!.Value, Ct);
        metadata!.Container.Should().Be("elsewhere");
        metadata.Name.Should().Be($"late-{renamed.Id}");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_PendingOverACommittedBlob_IsRefused_AndKeepsBoth(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var store = scope.Get<IBlobStore>();
        var creation = NewCreation(4);
        var committed = await store.SaveAsync(
            NewRequest(creation.Container, creation.Name!), new MemoryStream([9, 9]), Ct);
        var upload = await staging.CreateAsync(creation, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream([1, 2, 3, 4]), Ct);

        var complete = () => staging.CompleteAsync(upload.Id, NewCompletion(), Ct);

        await complete.Should().ThrowAsync<InvalidOperationException>();
        (await store.ReadAllBytesAsync(committed, Ct)).Should().Equal(9, 9);
        (await staging.GetAsync(upload.Id, Ct))!.IsComplete.Should().BeFalse();
        (await RowsAsync(host, "upload_id", upload.Id)).Should().Equal((0L, 4));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_Repeated_ConfirmsOnlyWhatTheFirstCompletionDid(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var upload = await staging.CreateAsync(NewCreation(2) with { Container = null, Name = null }, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream([1, 2]), Ct);
        var completion = NewCompletion() with { Container = "repeated", Name = upload.Id };
        var first = await staging.CompleteAsync(upload.Id, completion, Ct);

        (await staging.CompleteAsync(upload.Id, completion, Ct)).BlobRef.Should().Be(first.BlobRef);
        (await staging.CompleteAsync(upload.Id, NewCompletion(), Ct)).BlobRef.Should().Be(first.BlobRef);
        (await staging.CompleteAsync(upload.Id, completion with { ExpectedContentSha256 = Sha256([1, 2]) }, Ct))
            .BlobRef.Should().Be(first.BlobRef);
        var otherDigest = () => staging.CompleteAsync(upload.Id, completion with { ExpectedContentSha256 = Wrong }, Ct);
        await otherDigest.Should().ThrowAsync<BlobDigestMismatchException>();
        var otherPlace = () => staging.CompleteAsync(upload.Id, completion with { Name = "other" }, Ct);
        await otherPlace.Should().ThrowAsync<StagedUploadConflictException>();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task CompleteAsync_FailsAfterTheRowsWereHandedOver_KeepsTheUploadAndTheBlobAtThePlace(
        StoreHost kind, bool inTransaction) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var store = scope.Get<IBlobStore>();
        var original = Random(2000, 57);
        var content = Random(3000, 58);
        var existing = await store.SaveAsync(NewRequest("final", "place"), new MemoryStream(original), Ct);
        var upload = await staging.CreateAsync(NewCreation(3000), Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(content), Ct);
        // The last statement of a completion marks the session, when the blob has its new rows already.
        await PostgreSqlBlobCopyIntegrationTests.ExecuteAsync(host,
            """
            CREATE FUNCTION refuse() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RAISE EXCEPTION ''no''; END';
            CREATE TRIGGER refuse BEFORE UPDATE ON staged_uploads FOR EACH ROW EXECUTE FUNCTION refuse();
            """);

        await using (var transaction = inTransaction
                         ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                         : null) {
            var complete = () => staging.CompleteAsync(
                upload.Id,
                NewCompletion() with {
                    Container = "final", Name = "place", BlobState = BlobLifecycleState.Committed,
                    ExpectedContentSha256 = Sha256(content)
                },
                Ct);
            await complete.Should().ThrowAsync<PostgresException>();
            if (transaction is not null) await transaction.CommitAsync(Ct);
        }

        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(original);
        (await RowsAsync(host, "upload_id", upload.Id)).Should().HaveCount(3);
        (await staging.GetAsync(upload.Id, Ct))!.IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_IntoAnotherBlobStore_HandsItTheDigestAndThePlace_AndConfirmsNoOther(StoreHost kind) {
        var other = new FakeBlobStore();
        await using var host = await fixture.CreateHostAsync(kind, services => {
            services.RemoveAll<IBlobStore>();
            services.AddSingleton<IBlobStore>(other);
        });
        await using var scope = host.CreateScope();
        var staging = scope.Get<IStagedUploadStore>();
        var content = Random(3000, 59);
        var confirmed = await staging.CreateAsync(NewCreation(3000), Ct);
        await staging.AppendAsync(confirmed.Id, 0, new MemoryStream(content), Ct);
        var completion = NewCompletion() with { Container = "final", Name = "place" };

        await staging.CompleteAsync(confirmed.Id, completion with { ExpectedContentSha256 = Sha256(content) }, Ct);

        other.LastRequest!.Container.Should().Be("final");
        other.LastRequest.Name.Should().Be("place");
        other.LastRequest.ExpectedContentSha256.Should().Be(Sha256(content));
        var repeated = () => staging.CompleteAsync(confirmed.Id, completion with { ExpectedContentSha256 = Wrong }, Ct);
        await repeated.Should().ThrowAsync<BlobDigestMismatchException>();

        // Nobody computed a digest for this one, so a repeated completion cannot have one confirmed.
        var unconfirmed = await staging.CreateAsync(NewCreation(0), Ct);
        await staging.CompleteAsync(unconfirmed.Id, NewCompletion(), Ct);
        var late = () => staging.CompleteAsync(
            unconfirmed.Id, NewCompletion() with { ExpectedContentSha256 = Sha256([]) }, Ct);
        await late.Should().ThrowAsync<StagedUploadConflictException>();
    }
}
