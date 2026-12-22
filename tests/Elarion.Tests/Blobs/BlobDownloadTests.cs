using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Blobs;
using Xunit;

namespace Elarion.Tests.Blobs;

public sealed class BlobDownloadTests {
    [Fact]
    public async Task DisposeAsync_DisposesContentThenOwnedResource() {
        var order = new List<string>();
        var content = new TrackingStream(() => order.Add("content"));
        var owned = new TrackingDisposable(() => order.Add("owned"));
        var download = new BlobDownload(Metadata(), content, owned);

        await download.DisposeAsync();

        order.Should().Equal("content", "owned");
    }

    [Fact]
    public async Task DisposeAsync_WithoutOwnedResource_DisposesContent() {
        var content = new TrackingStream(() => { });
        var download = new BlobDownload(Metadata(), content);

        await download.DisposeAsync();

        content.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task DisposeAsync_ContentDisposeThrows_StillDisposesOwnedResource() {
        // The owned backend resource (for example a streaming store's cloned connection) must not leak
        // when disposing the content stream fails.
        var ownedDisposed = false;
        var owned = new TrackingDisposable(() => ownedDisposed = true);
        var download = new BlobDownload(Metadata(), new ThrowingDisposeStream(), owned);

        var act = async () => await download.DisposeAsync();

        await act.Should().ThrowAsync<IOException>();
        ownedDisposed.Should().BeTrue();
    }

    [Fact]
    public void Constructor_Rejects_NullArguments() {
        var act = () => new BlobDownload(Metadata(), null!);

        act.Should().Throw<ArgumentNullException>();

        var noMetadata = () => new BlobDownload(null!, new MemoryStream());

        noMetadata.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Range_IsTheWholeBlob_UnlessAPartIsStated() {
        var metadata = Metadata() with { Size = 10 };
        var part = new ByteRange { Offset = 4, Length = 3 };

        new BlobDownload(metadata, new MemoryStream()).Range
            .Should().Be(new ByteRange { Offset = 0, Length = 10 });
        new BlobDownload(metadata, new MemoryStream(), part).Range.Should().Be(part);
    }

    private static BlobMetadata Metadata() {
        return new BlobMetadata {
            Id = "id",
            Container = "container",
            Name = "name",
            ContentType = "application/octet-stream",
            Size = 0,
            CreatedAt = DateTimeOffset.UnixEpoch,
            State = BlobLifecycleState.Committed
        };
    }

    private sealed class TrackingStream(Action onDispose) : MemoryStream {
        public bool Disposed { get; private set; }

        public override ValueTask DisposeAsync() {
            Disposed = true;
            onDispose();
            return base.DisposeAsync();
        }
    }

    private sealed class TrackingDisposable(Action onDispose) : IAsyncDisposable {
        public ValueTask DisposeAsync() {
            onDispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingDisposeStream : MemoryStream {
        public override ValueTask DisposeAsync() {
            throw new IOException("Dispose failed.");
        }
    }
}
