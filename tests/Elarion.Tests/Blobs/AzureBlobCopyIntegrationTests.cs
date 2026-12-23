using AwesomeAssertions;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Elarion.Blobs;
using Elarion.Blobs.Azure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Copies, moves, expected digests and the place a completion names (spec 0097, ADR-0258) in the Azure stores, against
/// Azurite. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AzureBlobCopyIntegrationTests(AzuriteFixture fixture) : IClassFixture<AzuriteFixture> {
    private static readonly string Wrong = new('a', 64);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyOrMove_CarriesTheContentItsTypeAndHash_AndTakesTheRestFromTheTarget(bool move) {
        var store = CreateStore();
        var content = PostgreSqlBlobContentRowsIntegrationTests.Random(5 * 1024 * 1024, 1);
        var source = await store.SaveAsync(
            NewAzureRequest() with {
                ContentType = "image/png", OwnerId = "user-1", InitialState = BlobLifecycleState.Pending,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            },
            new MemoryStream(content), Ct);
        var target = NewTarget();

        var result = (await TransferAsync(store, source, target, move))!.Value;

        var metadata = await store.GetMetadataAsync(result, Ct);
        metadata!.Container.Should().Be(target.Container);
        metadata.Name.Should().Be(target.Name);
        metadata.ContentType.Should().Be("image/png");
        metadata.ContentSha256.Should().Be(Sha256(content));
        metadata.State.Should().Be(BlobLifecycleState.Committed);
        metadata.OwnerId.Should().BeNull();
        (await store.ReadAllBytesAsync(result, Ct)).Should().Equal(content);
        (await store.ExistsAsync(source, Ct)).Should().Be(!move);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyOrMove_OverAnExistingBlob_ReplacesIt_ButNeverACommittedOneWithAPendingOne(bool move) {
        var store = CreateStore();
        var target = NewTarget();
        var source = await store.SaveAsync(NewAzureRequest(), new MemoryStream([1, 2, 3]), Ct);
        var existing = await store.SaveAsync(
            NewAzureRequest() with { Container = target.Container, Name = target.Name }, new MemoryStream([9]), Ct);

        var refused = () => TransferAsync(store, source, target with { InitialState = BlobLifecycleState.Pending }, move);
        await refused.Should().ThrowAsync<InvalidOperationException>();
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(9);

        (await TransferAsync(store, source, target, move)).Should().Be(existing);
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyOrMove_Pending_ReplacesAPendingBlob_AndTakesAFreePlace(bool move) {
        var store = CreateStore();
        var target = NewTarget() with {
            InitialState = BlobLifecycleState.Pending, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), OwnerId = "user-2"
        };

        for (byte round = 1; round <= 2; round++) {
            var source = await store.SaveAsync(NewAzureRequest(), new MemoryStream([round]), Ct);
            var result = (await TransferAsync(store, source, target, move))!.Value;
            var metadata = await store.GetMetadataAsync(result, Ct);
            metadata!.State.Should().Be(BlobLifecycleState.Pending);
            metadata.OwnerId.Should().Be("user-2");
            (await store.ReadAllBytesAsync(result, Ct)).Should().Equal(round);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyOrMove_OfNoBlob_AnswersNone_AndOntoItself_KeepsTheContent(bool move) {
        var store = CreateStore();
        var request = NewAzureRequest() with { InitialState = BlobLifecycleState.Pending };
        var blobRef = await store.SaveAsync(request, new MemoryStream([1, 2, 3]), Ct);
        var itself = new BlobTarget { Container = request.Container, Name = request.Name, OwnerId = "user-3" };

        (await TransferAsync(store, new BlobRef { Value = $"{request.Container}/missing" }, itself, move)).Should().BeNull();
        (await TransferAsync(store, blobRef, itself, move)).Should().Be(blobRef);

        var metadata = await store.GetMetadataAsync(blobRef, Ct);
        metadata!.State.Should().Be(BlobLifecycleState.Committed);
        metadata.OwnerId.Should().Be("user-3");
        metadata.ContentSha256.Should().Be(Sha256([1, 2, 3]));
        (await store.ReadAllBytesAsync(blobRef, Ct)).Should().Equal(1, 2, 3);
        var refused = () => TransferAsync(store, blobRef, itself with { InitialState = BlobLifecycleState.Pending }, move);
        await refused.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task CopyAsync_SourceIsSavedAgainAfterItsMetadataWasRead_CopiesTheNewVersionWithItsHash() {
        var request = NewAzureRequest();
        var source = await CreateStore().SaveAsync(request, new MemoryStream([1, 1, 1]), Ct);
        var changes = 0;
        var store = CreateStore(async message => {
            if (message.Request.Method != RequestMethod.Head || changes++ > 0) return;
            await CreateStore().SaveAsync(request, new MemoryStream([2, 2]), Ct);
        });

        var copy = (await store.CopyAsync(source, NewTarget(), Ct))!.Value;

        (await store.ReadAllBytesAsync(copy, Ct)).Should().Equal(2, 2);
        (await store.GetMetadataAsync(copy, Ct))!.ContentSha256.Should().Be(Sha256([2, 2]));
    }

    [Fact]
    public async Task MoveAsync_SourceIsSavedAgainAfterItWasCopied_LeavesTheNewBlobThere() {
        var request = NewAzureRequest();
        var source = await CreateStore().SaveAsync(request, new MemoryStream([1, 1, 1]), Ct);
        var store = CreateStore(async message => {
            if (!message.Request.Headers.TryGetValue("x-ms-copy-source", out _)) return;
            await CreateStore().SaveAsync(request, new MemoryStream([2, 2]), Ct);
        });

        var moved = (await store.MoveAsync(source, NewTarget(), Ct))!.Value;

        (await store.ReadAllBytesAsync(moved, Ct)).Should().Equal(1, 1, 1);
        (await store.ReadAllBytesAsync(source, Ct)).Should().Equal(2, 2);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4 * 1024 * 1024 + 5)]
    public async Task SaveAsync_WithAnotherDigest_FailsByName_AndLeavesWhatWasThere(int length) {
        var store = CreateStore();
        var request = NewAzureRequest();
        var content = PostgreSqlBlobContentRowsIntegrationTests.Random(length, 2);
        var free = () => store.SaveAsync(
            request with { ExpectedContentSha256 = Wrong }, new MemoryStream(content), Ct);

        (await free.Should().ThrowAsync<BlobDigestMismatchException>()).Which.Actual.Should().Be(Sha256(content));
        (await store.ListAsync(new BlobListRequest { Container = request.Container }, Ct)).Blobs.Should().BeEmpty();

        var existing = await store.SaveAsync(
            request with { ExpectedContentSha256 = Sha256([9]) }, new MemoryStream([9]), Ct);
        await free.Should().ThrowAsync<BlobDigestMismatchException>();
        (await store.ReadAllBytesAsync(existing, Ct)).Should().Equal(9);
        (await store.GetMetadataAsync(existing, Ct))!.ContentSha256.Should().Be(Sha256([9]));
    }

    [Fact]
    public async Task CompleteAsync_IntoAPlaceNamedOnlyThen_ChecksAndRecordsTheDigest() {
        var (staging, store) = (CreateStaging(), CreateStore());
        var content = PostgreSqlBlobContentRowsIntegrationTests.Random(5 * 1024 * 1024, 3);
        var upload = await staging.CreateAsync(NewCreation(null) with { Container = null, Name = null }, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream(content), Ct);
        var target = NewTarget();
        var completion = NewCompletion() with {
            Container = target.Container, Name = target.Name, BlobState = BlobLifecycleState.Committed,
            ExpectedContentSha256 = Sha256(content)
        };

        var nowhere = () => staging.CompleteAsync(upload.Id, NewCompletion(), Ct);
        await nowhere.Should().ThrowAsync<ArgumentException>();
        var mismatch = () => staging.CompleteAsync(upload.Id, completion with { ExpectedContentSha256 = Wrong }, Ct);
        (await mismatch.Should().ThrowAsync<BlobDigestMismatchException>()).Which.Actual.Should().Be(Sha256(content));
        (await staging.GetAsync(upload.Id, Ct))!.Offset.Should().Be(content.Length);
        (await store.ExistsAsync(new BlobRef { Value = $"{target.Container}/{target.Name}" }, Ct)).Should().BeFalse();

        var completed = await staging.CompleteAsync(upload.Id, completion, Ct);

        var metadata = await store.GetMetadataAsync(completed.BlobRef!.Value, Ct);
        metadata!.Container.Should().Be(target.Container);
        metadata.Name.Should().Be(target.Name);
        metadata.State.Should().Be(BlobLifecycleState.Committed);
        metadata.ContentSha256.Should().Be(Sha256(content));
        (await store.ReadAllBytesAsync(completed.BlobRef.Value, Ct)).Should().Equal(content);

        // Repeated, it confirms what the first completion did and nothing else.
        (await staging.CompleteAsync(upload.Id, completion, Ct)).BlobRef.Should().Be(completed.BlobRef);
        await mismatch.Should().ThrowAsync<BlobDigestMismatchException>();
        var elsewhere = () => staging.CompleteAsync(upload.Id, completion with { Name = "other" }, Ct);
        await elsewhere.Should().ThrowAsync<StagedUploadConflictException>();
    }

    [Fact]
    public async Task CompleteAsync_PendingOverACommittedBlob_IsRefused_AndKeepsBoth() {
        var (staging, store) = (CreateStaging(), CreateStore());
        var creation = NewCreation(2);
        var first = await staging.CreateAsync(creation, Ct);
        await staging.AppendAsync(first.Id, 0, new MemoryStream([9, 9]), Ct);
        var committed = (await staging.CompleteAsync(
            first.Id, NewCompletion() with { BlobState = BlobLifecycleState.Committed }, Ct)).BlobRef!.Value;
        var upload = await staging.CreateAsync(creation, Ct);
        await staging.AppendAsync(upload.Id, 0, new MemoryStream([1, 2]), Ct);

        var complete = () => staging.CompleteAsync(upload.Id, NewCompletion(), Ct);
        await complete.Should().ThrowAsync<InvalidOperationException>();
        (await store.ReadAllBytesAsync(committed, Ct)).Should().Equal(9, 9);
        (await staging.GetAsync(upload.Id, Ct))!.IsComplete.Should().BeFalse();

        // A committed one takes the place.
        await staging.CompleteAsync(upload.Id, NewCompletion() with { BlobState = BlobLifecycleState.Committed }, Ct);
        (await store.ReadAllBytesAsync(committed, Ct)).Should().Equal(1, 2);
    }

    private AzureBlobStore CreateStore(Func<HttpMessage, Task>? answered = null) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var options = new BlobClientOptions();
        if (answered is not null) options.AddPolicy(new AnsweredPolicy(answered), HttpPipelinePosition.PerCall);
        return new AzureBlobStore(
            new BlobServiceClient(fixture.ConnectionString, options), NullLogger<AzureBlobStore>.Instance);
    }

    private AzureStagedUploadStore CreateStaging() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return new AzureStagedUploadStore(
            fixture.Client, new AzureStagedUploadOptions(), NullLogger<AzureStagedUploadStore>.Instance);
    }

    private static Task<BlobRef?> TransferAsync(AzureBlobStore store, BlobRef source, BlobTarget target, bool move) {
        return move ? store.MoveAsync(source, target, Ct) : store.CopyAsync(source, target, Ct);
    }

    private static BlobUploadRequest NewAzureRequest() {
        return NewRequest($"c{Guid.NewGuid():N}", "folder/ä file.bin");
    }

    private static BlobTarget NewTarget() {
        return new BlobTarget { Container = $"t{Guid.NewGuid():N}", Name = "final/target.bin" };
    }

    private static StagedUploadCreation NewCreation(long? length) {
        return PostgreSqlStagedUploadStoreIntegrationTests.NewCreation(length) with { Container = $"c{Guid.NewGuid():N}" };
    }

    private static StagedUploadCompletion NewCompletion() {
        return PostgreSqlStagedUploadStoreIntegrationTests.NewCompletion();
    }

    /// <summary>Runs a side effect after each answer of the service, to act in the middle of an operation.</summary>
    private sealed class AnsweredPolicy(Func<HttpMessage, Task> answered) : HttpPipelinePolicy {
        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) {
            await ProcessNextAsync(message, pipeline);
            await answered(message);
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) {
            throw new NotSupportedException("The store calls the service asynchronously.");
        }
    }
}
