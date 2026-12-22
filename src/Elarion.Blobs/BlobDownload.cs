using Elarion.Abstractions;

namespace Elarion.Blobs;

/// <summary>
/// A streaming read handle for a stored blob: its metadata together with an open stream of its content, or of the part
/// of it that was asked for.
/// </summary>
/// <remarks>
/// <para>
/// This is the pull-based read primitive, mirroring Azure <c>BlobDownloadStreamingResult</c> and
/// the AWS S3 <c>GetObjectResponse</c>. The caller owns the lifetime and must dispose the handle
/// once it has finished reading <see cref="Content"/>; disposal releases the stream and any backend
/// resources (such as an open data reader and command) that back it.
/// </para>
/// <para>
/// A buffered implementation passes an in-memory stream and no owned resource. A streaming
/// implementation passes the backend's read stream plus the reader/command as the owned resource, so those
/// live exactly as long as the caller reads.
/// </para>
/// </remarks>
public sealed class BlobDownload : IAsyncDisposable {
    private readonly IAsyncDisposable? _ownedResource;

    /// <summary>
    /// Initializes a download of a whole blob.
    /// </summary>
    /// <param name="metadata">Metadata for the stored blob.</param>
    /// <param name="content">An open stream positioned at the start of the blob content.</param>
    /// <param name="ownedResource">
    /// An optional backend resource (for example a data reader and command) whose lifetime is tied
    /// to <paramref name="content"/>. Disposed after the content stream.
    /// </param>
    public BlobDownload(BlobMetadata metadata, Stream content, IAsyncDisposable? ownedResource = null)
        : this(metadata, content, BlobReadOptions.Whole.Within(metadata?.Size ?? 0), ownedResource) {
    }

    /// <summary>
    /// Initializes a download of a part of a blob.
    /// </summary>
    /// <param name="metadata">Metadata for the stored blob: the whole of it, whatever the part.</param>
    /// <param name="content">An open stream of the bytes of <paramref name="range"/> and no others.</param>
    /// <param name="range">The bytes <paramref name="content"/> holds (<see cref="BlobReadOptions.Within"/>).</param>
    /// <param name="ownedResource">
    /// An optional backend resource (for example a data reader and command) whose lifetime is tied
    /// to <paramref name="content"/>. Disposed after the content stream.
    /// </param>
    public BlobDownload(
        BlobMetadata metadata,
        Stream content,
        ByteRange range,
        IAsyncDisposable? ownedResource = null) {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(content);

        Metadata = metadata;
        Content = content;
        Range = range;
        _ownedResource = ownedResource;
    }

    /// <summary>
    /// Gets the metadata for the stored blob. <see cref="BlobMetadata.Size"/> is the size of the whole blob, also when
    /// this download holds a part of it.
    /// </summary>
    public BlobMetadata Metadata { get; }

    /// <summary>
    /// Gets the bytes of the blob that <see cref="Content"/> holds: what was asked for, cut at the end of the blob.
    /// </summary>
    public ByteRange Range { get; }

    /// <summary>
    /// Gets the open content stream, which starts at the first byte of <see cref="Range"/> and ends after its last. The
    /// caller reads from this stream and disposes the owning <see cref="BlobDownload"/> when finished.
    /// </summary>
    public Stream Content { get; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() {
        try {
            await Content.DisposeAsync().ConfigureAwait(false);
        }
        finally {
            // The backend resource (for example a streaming store's cloned connection) must be released
            // even when disposing the content stream throws, or it would leak with the exception.
            if (_ownedResource is not null) await _ownedResource.DisposeAsync().ConfigureAwait(false);
        }
    }
}
