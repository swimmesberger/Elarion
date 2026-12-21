using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Blobs;
using Xunit;

namespace Elarion.Tests.Blobs;

public sealed class BlobStoreExtensionsTests {
    private static readonly BlobUploadRequest Request = new() {
        Container = "documents",
        Name = "report.bin",
        ContentType = "application/octet-stream"
    };

    [Fact]
    public async Task ToStreamedFileAsync_StatesWhatTheStoreKnows_AndOpensOnlyWhatIsAskedFor() {
        var ct = TestContext.Current.CancellationToken;
        var store = new FakeBlobStore();
        var blobRef = new BlobRef { Value = "blob-1" };
        store.Seed(blobRef, Metadata(blobRef, 5) with { ContentType = "video/mp4", ContentSha256 = "hash" }, [1, 2, 3, 4, 5]);

        await using var file = await store.ToStreamedFileAsync(blobRef, ct);

        file!.IsRanged.Should().BeTrue();
        file.Length.Should().Be(5);
        file.ContentType.Should().Be("video/mp4");
        file.EntityTag.Should().Be("hash");
        file.FileName.Should().BeNull();
        file.LastModified.Should().BeNull();
        store.Opened.Should().BeEmpty();
        var part = await file.OpenRangeAsync(new ByteRange { Offset = 1, Length = 2 }, ct);
        using var bytes = new MemoryStream();
        await part.Value.WriteToAsync(bytes, ct);
        bytes.ToArray().Should().Equal(2, 3);
        store.Opened.Should().Equal(new ByteRange { Offset = 1, Length = 2 });
        (await store.ToStreamedFileAsync(new BlobRef { Value = "none" }, ct)).Should().BeNull();
    }

    [Fact]
    public async Task ToStreamedFile_ABlobGoneOrReplacedSinceItsMetadata_IsRefused() {
        var ct = TestContext.Current.CancellationToken;
        var store = new FakeBlobStore();
        var blobRef = new BlobRef { Value = "blob-1" };
        var range = new ByteRange { Offset = 0, Length = 2 };
        var metadata = Metadata(blobRef, 2) with { ContentSha256 = "old" };
        store.Seed(blobRef, metadata, [1, 2]);
        await using var file = store.ToStreamedFile(metadata);

        store.Seed(blobRef, metadata with { ContentSha256 = "new" }, [3, 4]);
        var replaced = await file.OpenRangeAsync(range, ct);
        await store.DeleteAsync(blobRef, ct);
        var gone = await file.OpenRangeAsync(range, ct);

        replaced.Error.Kind.Should().Be(ErrorKind.Conflict);
        replaced.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        gone.Error.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task SaveAsync_FromBytes_ForwardsReadableStreamAndFillsContentLength() {
        var store = new FakeBlobStore();
        var content = new byte[] { 1, 2, 3, 4, 5 };

        await store.SaveAsync(Request, content, TestContext.Current.CancellationToken);

        store.LastContentStreamWasReadable.Should().BeTrue();
        store.LastContent.Should().Equal(content);
        store.LastRequest.Should().NotBeNull();
        store.LastRequest!.ContentLength.Should().Be(content.Length);
        store.LastRequest.Container.Should().Be(Request.Container);
        store.LastRequest.Name.Should().Be(Request.Name);
        store.LastRequest.ContentType.Should().Be(Request.ContentType);
    }

    [Fact]
    public async Task SaveAsync_FromBytes_KeepsExplicitContentLength() {
        var store = new FakeBlobStore();
        var request = Request with { ContentLength = 99 };

        await store.SaveAsync(request, new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);

        store.LastRequest!.ContentLength.Should().Be(99);
    }

    [Fact]
    public async Task SaveFromFileAsync_ReadsFileAndFillsContentLength() {
        var store = new FakeBlobStore();
        var content = new byte[] { 9, 8, 7, 6 };
        var path = Path.GetTempFileName();
        try {
            await File.WriteAllBytesAsync(path, content, TestContext.Current.CancellationToken);

            await store.SaveFromFileAsync(Request, path, TestContext.Current.CancellationToken);

            store.LastContent.Should().Equal(content);
            store.LastRequest!.ContentLength.Should().Be(content.Length);
        }
        finally {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task DownloadContentAsync_ReturnsBufferedMetadataAndData() {
        var store = new FakeBlobStore();
        var blobRef = new BlobRef { Value = "documents/report.bin" };
        var data = new byte[] { 10, 20, 30 };
        store.Seed(blobRef, Metadata(blobRef, data.Length), data);

        var content = await store.DownloadContentAsync(blobRef, TestContext.Current.CancellationToken);

        content.Should().NotBeNull();
        content!.Id.Should().Be(blobRef.Value);
        content.Container.Should().Be("documents");
        content.ContentType.Should().Be("application/octet-stream");
        content.Size.Should().Be(data.Length);
        content.Data.Should().Equal(data);
    }

    [Fact]
    public async Task DownloadContentAsync_ReturnsNull_WhenMissing() {
        var store = new FakeBlobStore();

        var content = await store.DownloadContentAsync(
            new BlobRef { Value = "missing" },
            TestContext.Current.CancellationToken);

        content.Should().BeNull();
    }

    [Fact]
    public async Task ReadAllBytesAsync_ReturnsContent() {
        var store = new FakeBlobStore();
        var blobRef = new BlobRef { Value = "documents/report.bin" };
        var data = new byte[] { 4, 5, 6, 7 };
        store.Seed(blobRef, Metadata(blobRef, data.Length), data);

        var bytes = await store.ReadAllBytesAsync(blobRef, TestContext.Current.CancellationToken);

        bytes.Should().Equal(data);
    }

    [Fact]
    public async Task ReadAllBytesAsync_ReturnsNull_WhenMissing() {
        var store = new FakeBlobStore();

        var bytes = await store.ReadAllBytesAsync(
            new BlobRef { Value = "missing" },
            TestContext.Current.CancellationToken);

        bytes.Should().BeNull();
    }

    [Fact]
    public async Task DownloadToAsync_CopiesContent_AndReturnsTrue() {
        var store = new FakeBlobStore();
        var blobRef = new BlobRef { Value = "documents/report.bin" };
        var data = new byte[] { 42, 43, 44 };
        store.Seed(blobRef, Metadata(blobRef, data.Length), data);

        using var destination = new MemoryStream();
        var copied = await store.DownloadToAsync(blobRef, destination, TestContext.Current.CancellationToken);

        copied.Should().BeTrue();
        destination.ToArray().Should().Equal(data);
    }

    [Fact]
    public async Task DownloadToAsync_ReturnsFalse_WhenMissing() {
        var store = new FakeBlobStore();
        using var destination = new MemoryStream();

        var copied = await store.DownloadToAsync(
            new BlobRef { Value = "missing" },
            destination,
            TestContext.Current.CancellationToken);

        copied.Should().BeFalse();
        destination.Length.Should().Be(0);
    }

    [Fact]
    public async Task ListAllAsync_WalksEveryPageInOrder() {
        var store = new FakeBlobStore();
        foreach (var name in new[] { "f1.bin", "f2.bin", "f3.bin", "f4.bin", "f5.bin" }) {
            var blobRef = new BlobRef { Value = name };
            store.Seed(blobRef, Metadata(blobRef, 1) with { Name = name }, [1]);
        }

        var names = new List<string>();
        await foreach (var blob in store.ListAllAsync(
                           "documents", pageSize: 2, cancellationToken: TestContext.Current.CancellationToken))
            names.Add(blob.Name);

        names.Should().Equal("f1.bin", "f2.bin", "f3.bin", "f4.bin", "f5.bin");
    }

    [Fact]
    public async Task GetContentSha256Async_PrefersTheRecordedHash_AndHashesTheContentWithoutOne() {
        var ct = TestContext.Current.CancellationToken;
        var store = new FakeBlobStore();
        var recorded = new BlobRef { Value = "recorded" };
        var unrecorded = new BlobRef { Value = "unrecorded" };
        // The recorded hash is deliberately not the content's: it proves the content was not read.
        store.Seed(recorded, Metadata(recorded, 3) with { ContentSha256 = "recorded-hash" }, [1, 2, 3]);
        store.Seed(unrecorded, Metadata(unrecorded, 3), [1, 2, 3]);

        (await store.GetContentSha256Async(recorded, ct)).Should().Be("recorded-hash");
        (await store.GetContentSha256Async(unrecorded, ct))
            .Should().Be("039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81");
        (await store.GetContentSha256Async(new BlobRef { Value = "missing" }, ct)).Should().BeNull();
    }

    private static BlobMetadata Metadata(BlobRef blobRef, long size) {
        return new BlobMetadata {
            Id = blobRef.Value,
            Container = "documents",
            Name = "report.bin",
            ContentType = "application/octet-stream",
            Size = size,
            CreatedAt = DateTimeOffset.UnixEpoch,
            State = BlobLifecycleState.Committed
        };
    }
}
