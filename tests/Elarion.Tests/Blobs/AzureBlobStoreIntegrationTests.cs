using AwesomeAssertions;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Elarion.Abstractions;
using Elarion.Blobs;
using Elarion.Blobs.Azure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Integration tests for <see cref="AzureBlobStore"/> against Azurite: round-trips, upsert-by-name,
/// and the pending/commit/garbage-collection lifecycle carried in blob metadata. Skips when Docker is
/// unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AzureBlobStoreIntegrationTests(AzuriteFixture fixture) : IClassFixture<AzuriteFixture> {
    [Fact]
    public async Task SaveAsync_RoundTripsContentAndMetadata() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var request = NewRequest(owner: "user-1");
        var payload = new byte[] { 1, 2, 3, 4, 5 };

        var blobRef = await store.SaveAsync(request, new MemoryStream(payload), ct);

        (await store.ReadAllBytesAsync(blobRef, ct)).Should().Equal(payload);
        var metadata = await store.GetMetadataAsync(blobRef, ct);
        metadata!.Container.Should().Be(request.Container);
        metadata.Name.Should().Be(request.Name);
        metadata.ContentType.Should().Be("application/pdf");
        metadata.Size.Should().Be(payload.Length);
        metadata.OwnerId.Should().Be("user-1");
        (await store.ExistsAsync(blobRef, ct)).Should().BeTrue();
    }

    // The store saves content in 4 MiB blocks: up to one block as one upload, more as staged blocks.
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(4 * 1024 * 1024)]
    [InlineData(2 * 4 * 1024 * 1024 + 123)]
    public async Task SaveAsync_RecordsTheContentSha256_AsOneUploadOrAsStagedBlocks(int length) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var payload = new byte[length];
        new Random(length).NextBytes(payload);
        var blobRef = await store.SaveAsync(NewRequest(owner: "user-1"), new MemoryStream(payload), ct);

        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));
        var metadata = await store.GetMetadataAsync(blobRef, ct);
        metadata!.ContentSha256.Should().Be(expected);
        metadata.Size.Should().Be(length);
        metadata.ContentType.Should().Be("application/pdf");
        metadata.OwnerId.Should().Be("user-1");
        (await store.ReadAllBytesAsync(blobRef, ct)).Should().Equal(payload);
    }

    [Fact]
    public async Task SaveAsync_SameName_OverwritesAndKeepsReference() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var request = NewRequest();

        var first = await store.SaveAsync(request, new MemoryStream([1, 2]), ct);
        var second = await store.SaveAsync(request, new MemoryStream([3, 4, 5]), ct);

        second.Should().Be(first);
        (await store.ReadAllBytesAsync(first, ct)).Should().Equal([3, 4, 5]);
    }

    [Theory]
    [InlineData(0, null, 0, 5000)]
    [InlineData(1500, 2000L, 1500, 2000)]
    [InlineData(0, 1L, 0, 1)]
    [InlineData(4999, 1L, 4999, 1)]
    [InlineData(3000, null, 3000, 2000)]
    [InlineData(4990, 100L, 4990, 10)]
    [InlineData(3000, long.MaxValue, 3000, 2000)]
    [InlineData(1500, 0L, 1500, 0)]
    [InlineData(5000, null, 5000, 0)]
    [InlineData(6000, 10L, 5000, 0)]
    public async Task OpenReadAsync_ARange_ReadsThoseBytes(int offset, long? length, int from, int count) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var content = BlobTestContent.Bytes(5000);
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream(content), ct);

        await using var download = await store.OpenReadAsync(
            blobRef, new BlobReadOptions { Offset = offset, Length = length }, ct);

        download!.Metadata.Size.Should().Be(content.Length);
        download.Range.Should().Be(new ByteRange { Offset = from, Length = count });
        (await BlobTestContent.ReadAllAsync(download, ct)).Should().Equal(content[from..(from + count)]);
    }

    [Fact]
    public async Task OpenReadAsync_AnEmptyOrMissingBlob_HasNoRangeToFailOn() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var options = new BlobReadOptions { Offset = 5, Length = 5 };
        var empty = await store.SaveAsync(NewRequest(), new MemoryStream(), ct);

        await using var download = await store.OpenReadAsync(empty, options, ct);

        download!.Range.Should().Be(new ByteRange { Offset = 0, Length = 0 });
        (await BlobTestContent.ReadAllAsync(download, ct)).Should().BeEmpty();
        (await store.OpenReadAsync(new BlobRef { Value = $"{NewContainerName()}/nope.bin" }, options, ct))
            .Should().BeNull();
    }

    [Fact]
    public async Task OpenReadAsync_ARange_AsksTheServiceForThoseBytesOnly() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        const int size = 6 * 1024 * 1024;
        var content = BlobTestContent.Bytes(size);
        var blobRef = await CreateStore().SaveAsync(NewRequest(), new MemoryStream(content), ct);
        var answers = new List<(string Method, string? Range, long? Length)>();
        var store = CreateStore(message => {
            message.Request.Headers.TryGetValue("x-ms-range", out var range);
            answers.Add((message.Request.Method.Method, range, message.Response.Headers.ContentLengthLong));
            return Task.CompletedTask;
        });

        await using var download = await store.OpenReadAsync(
            blobRef, new BlobReadOptions { Offset = size / 2, Length = 1000 }, ct);

        (await BlobTestContent.ReadAllAsync(download!, ct)).Should().Equal(content[(size / 2)..(size / 2 + 1000)]);
        answers.Select(static answer => answer.Method).Should().Equal("HEAD", "GET");
        answers[1].Range.Should().Be($"bytes={size / 2}-{size / 2 + 999}");
        answers[1].Length.Should().Be(1000);
    }

    // The blob is saved again right after each of the first answers that carry its metadata.
    [Theory]
    [InlineData(0, null)]
    [InlineData(2, 3L)]
    public async Task OpenReadAsync_BlobChangesBetweenItsMetadataAndItsContent_ReadsBothAgain(int offset, long? length) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var request = NewRequest();
        var blobRef = await CreateStore().SaveAsync(request, new MemoryStream([1, 1, 1, 1, 1, 1, 1, 1]), ct);
        byte[] last = [9, 8, 7, 6, 5, 4];
        var changes = 0;
        var store = CreateStore(async message => {
            if (message.Request.Method != RequestMethod.Head || changes == 2) return;

            changes++;
            await CreateStore().SaveAsync(request, new MemoryStream(changes == 2 ? last : [2, 2, 2]), ct);
        });

        await using var download = await store.OpenReadAsync(
            blobRef, new BlobReadOptions { Offset = offset, Length = length }, ct);

        download!.Metadata.ContentSha256.Should().Be(BlobTestContent.Sha256(last));
        download.Metadata.Size.Should().Be(last.Length);
        (await BlobTestContent.ReadAllAsync(download, ct)).Should().Equal(length is null ? last : last[2..5]);
    }

    [Fact]
    public async Task OpenReadAsync_BlobChangesOnEveryAttempt_FailsAfterThree() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var request = NewRequest();
        var blobRef = await CreateStore().SaveAsync(request, new MemoryStream([1, 1, 1]), ct);
        var changes = 0;
        var store = CreateStore(async message => {
            if (message.Request.Method != RequestMethod.Head) return;

            changes++;
            await CreateStore().SaveAsync(request, new MemoryStream([2, 2, (byte)changes]), ct);
        });

        var open = () => store.OpenReadAsync(blobRef, new BlobReadOptions { Offset = 1 }, ct);

        await open.Should().ThrowAsync<IOException>();
        changes.Should().Be(3);
    }

    [Fact]
    public async Task DeleteAsync_RemovesBlob() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var blobRef = await store.SaveAsync(NewRequest(), new MemoryStream([1]), ct);

        (await store.DeleteAsync(blobRef, ct)).Should().BeTrue();
        (await store.ExistsAsync(blobRef, ct)).Should().BeFalse();
        (await store.DeleteAsync(blobRef, ct)).Should().BeFalse();
    }

    [Fact]
    public async Task Read_MissingBlob_ReturnsNull() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var missing = new BlobRef { Value = $"c{Guid.NewGuid():N}/nope.bin" };

        (await store.OpenReadAsync(missing, ct)).Should().BeNull();
        (await store.GetMetadataAsync(missing, ct)).Should().BeNull();
        (await store.ExistsAsync(missing, ct)).Should().BeFalse();
    }

    [Fact]
    public async Task CommitAsync_PromotesPending_AndGcLeavesItAlone() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var request = NewRequest() with {
            InitialState = BlobLifecycleState.Pending,
            ExpiresAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5)
        };
        var blobRef = await store.SaveAsync(request, new MemoryStream([1, 2]), ct);

        (await store.CommitAsync(blobRef, ct)).Should().BeTrue();
        // Idempotent: committing an already-committed blob succeeds.
        (await store.CommitAsync(blobRef, ct)).Should().BeTrue();

        // The blob was past its expiry, but the commit cleared it — the collector must leave it alone.
        await store.DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, 100, ct);
        (await store.ExistsAsync(blobRef, ct)).Should().BeTrue();
    }

    [Fact]
    public async Task CommitAsync_MissingBlob_ReturnsFalse() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();

        (await store.CommitAsync(new BlobRef { Value = $"c{Guid.NewGuid():N}/nope.bin" }, ct)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteExpiredPendingAsync_ReapsOnlyExpiredPending() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var container = NewContainerName();

        var expiredPending = await store.SaveAsync(
            NewRequest(container) with {
                InitialState = BlobLifecycleState.Pending,
                ExpiresAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5)
            },
            new MemoryStream([1]),
            ct);
        var freshPending = await store.SaveAsync(
            NewRequest(container) with {
                InitialState = BlobLifecycleState.Pending,
                ExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromHours(1)
            },
            new MemoryStream([2]),
            ct);
        var committed = await store.SaveAsync(NewRequest(container), new MemoryStream([3]), ct);

        var deleted = await store.DeleteExpiredPendingAsync(DateTimeOffset.UtcNow, 100, ct);

        deleted.Should().BeGreaterThanOrEqualTo(1);
        (await store.ExistsAsync(expiredPending, ct)).Should().BeFalse();
        (await store.ExistsAsync(freshPending, ct)).Should().BeTrue();
        (await store.ExistsAsync(committed, ct)).Should().BeTrue();
    }

    private AzureBlobStore CreateStore() {
        return new AzureBlobStore(fixture.Client, NullLogger<AzureBlobStore>.Instance);
    }

    /// <summary>A store that shows every answer of the service to <paramref name="answered"/> before it goes on.</summary>
    private AzureBlobStore CreateStore(Func<HttpMessage, Task> answered) {
        var options = new BlobClientOptions();
        options.AddPolicy(new AnsweredPolicy(answered), HttpPipelinePosition.PerCall);
        return new AzureBlobStore(
            new BlobServiceClient(fixture.ConnectionString, options), NullLogger<AzureBlobStore>.Instance);
    }

    private sealed class AnsweredPolicy(Func<HttpMessage, Task> answered) : HttpPipelinePolicy {
        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) {
            await ProcessNextAsync(message, pipeline);
            await answered(message);
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) {
            throw new NotSupportedException("The store calls the service asynchronously.");
        }
    }

    private static string NewContainerName() {
        return $"c{Guid.NewGuid():N}";
    }

    private static BlobUploadRequest NewRequest(string? container = null, string? owner = null) {
        return new BlobUploadRequest {
            Container = container ?? NewContainerName(),
            Name = $"user-1/{Guid.NewGuid():N}/doc.pdf",
            ContentType = "application/pdf",
            OwnerId = owner
        };
    }
}
