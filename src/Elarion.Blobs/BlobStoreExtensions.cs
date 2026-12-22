using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Elarion.Abstractions;

namespace Elarion.Blobs;

/// <summary>
/// Ergonomic conveniences layered over the streaming <see cref="IBlobStore"/> primitives.
/// </summary>
/// <remarks>
/// These wrap <see cref="IBlobStore.SaveAsync"/> and <see cref="IBlobStore.OpenReadAsync"/> so the
/// buffered and file-based call styles do not need to live on the interface. Naming follows the
/// Azure blob client (<c>DownloadContent</c>/<c>DownloadTo</c>) for familiarity.
/// </remarks>
public static class BlobStoreExtensions {
    /// <summary>
    /// Stores a blob from an in-memory byte array.
    /// </summary>
    public static Task<BlobRef> SaveAsync(
        this IBlobStore store,
        BlobUploadRequest request,
        byte[] content,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(content);

        var hinted = request.ContentLength is null
            ? request with { ContentLength = content.Length }
            : request;
        var stream = new MemoryStream(content, false);
        return SaveAndDisposeAsync(store, hinted, stream, cancellationToken);
    }

    /// <summary>
    /// Stores a blob from a file on the local filesystem.
    /// </summary>
    /// <remarks>
    /// The file is opened as a seekable stream, so a backend that streams known-length content
    /// (such as the PostgreSQL store) writes it without buffering the whole file in memory. This is
    /// a host-side convenience and carries no backend assumption — the store only ever sees a
    /// <see cref="Stream"/>.
    /// </remarks>
    public static Task<BlobRef> SaveFromFileAsync(
        this IBlobStore store,
        BlobUploadRequest request,
        string filePath,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hinted = request.ContentLength is null
            ? request with { ContentLength = stream.Length }
            : request;
        return SaveAndDisposeAsync(store, hinted, stream, cancellationToken);
    }

    /// <summary>
    /// Opens a whole stored blob for streaming reads. <see cref="IBlobStore.OpenReadAsync"/> opens a part of one.
    /// </summary>
    /// <returns>
    /// A disposable <see cref="BlobDownload"/> carrying the metadata and an open content stream, or
    /// <c>null</c> when the blob does not exist. The caller must dispose the result.
    /// </returns>
    public static Task<BlobDownload?> OpenReadAsync(
        this IBlobStore store,
        BlobRef blobRef,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(store);

        return store.OpenReadAsync(blobRef, BlobReadOptions.Whole, cancellationToken);
    }

    /// <summary>
    /// A stored blob as the streamed file of an HTTP response, which opens only what an answer sends: the whole blob, the
    /// range a client asked for, or nothing for a <c>HEAD</c> request or a client that has the file already.
    /// </summary>
    /// <remarks>
    /// Reads the metadata now, so a missing blob can still be answered as one, and opens the content when the response is
    /// written, after the handler's unit of work. See <see cref="ToStreamedFile"/> for what the file states.
    /// </remarks>
    /// <example>
    /// <code>
    /// var file = await blobs.ToStreamedFileAsync(document.Blob, ct);
    /// if (file is null) return AppError.NotFound("No such document.");
    /// return file with { FileName = document.FileName, CacheControl = "private, max-age=3600" };
    /// </code>
    /// </example>
    /// <returns>The file, or <c>null</c> when the blob does not exist.</returns>
    public static async Task<ElarionStreamedFile?> ToStreamedFileAsync(
        this IBlobStore store,
        BlobRef blobRef,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(store);

        var metadata = await store.GetMetadataAsync(blobRef, cancellationToken).ConfigureAwait(false);
        return metadata is null ? null : store.ToStreamedFile(metadata);
    }

    /// <summary>
    /// The blob <paramref name="metadata"/> describes as the streamed file of an HTTP response, for a caller that has read
    /// the metadata already, for example to check who owns the blob.
    /// </summary>
    /// <remarks>
    /// The file states the blob's content type, its size and, when the store recorded one, its hash
    /// (<see cref="BlobMetadata.ContentSha256"/>) as the entity tag. It states no modification time, because
    /// <see cref="BlobMetadata.CreatedAt"/> does not change with the content in every store, and no file name, because a
    /// storage name may hold more than the client should see: set <see cref="ElarionStreamedFile.FileName"/>. When the
    /// content is opened, a blob that is gone answers <c>404</c>, and one whose content was replaced since the metadata was
    /// read answers <c>409</c> with <see cref="ErrorCodes.ConcurrencyConflict"/>, so the headers never describe another
    /// version than the bytes.
    /// </remarks>
    public static ElarionStreamedFile ToStreamedFile(this IBlobStore store, BlobMetadata metadata) {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(metadata);

        return ElarionStreamedFile.FromRanges(
            async (range, cancellationToken) => {
                var download = await store.OpenReadAsync(
                        new BlobRef { Value = metadata.Id },
                        new BlobReadOptions { Offset = range.Offset, Length = range.Length },
                        cancellationToken)
                    .ConfigureAwait(false);
                if (download is null) return AppError.NotFound("The file no longer exists.");

                if (download.Metadata.Size == metadata.Size
                    && download.Metadata.ContentSha256 == metadata.ContentSha256)
                    return ElarionStreamedFile.FromStream(download.Content, metadata.ContentType, download);

                await download.DisposeAsync().ConfigureAwait(false);
                return AppError.Conflict(
                    "The file was replaced while it was opened. Request it again.", ErrorCodes.ConcurrencyConflict);
            },
            metadata.ContentType,
            metadata.Size) with {
            EntityTag = metadata.ContentSha256
        };
    }

    /// <summary>
    /// Retrieves a blob with its content fully buffered into memory.
    /// </summary>
    /// <returns>The buffered blob, or <c>null</c> when it does not exist.</returns>
    public static async Task<BlobContent?> DownloadContentAsync(
        this IBlobStore store,
        BlobRef blobRef,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(store);

        await using var download = await store.OpenReadAsync(blobRef, cancellationToken).ConfigureAwait(false);
        if (download is null) return null;

        var data = await ReadToArrayAsync(download, cancellationToken).ConfigureAwait(false);
        var metadata = download.Metadata;

        return new BlobContent {
            Id = metadata.Id,
            Container = metadata.Container,
            Name = metadata.Name,
            ContentType = metadata.ContentType,
            Size = metadata.Size,
            CreatedAt = metadata.CreatedAt,
            Data = data
        };
    }

    /// <summary>
    /// Reads the full content of a blob into a byte array.
    /// </summary>
    /// <returns>The content bytes, or <c>null</c> when the blob does not exist.</returns>
    public static async Task<byte[]?> ReadAllBytesAsync(
        this IBlobStore store,
        BlobRef blobRef,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(store);

        await using var download = await store.OpenReadAsync(blobRef, cancellationToken).ConfigureAwait(false);
        if (download is null) return null;

        return await ReadToArrayAsync(download, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies a blob's content to the supplied destination stream.
    /// </summary>
    /// <returns><c>true</c> when the blob existed and was copied; otherwise <c>false</c>.</returns>
    public static async Task<bool> DownloadToAsync(
        this IBlobStore store,
        BlobRef blobRef,
        Stream destination,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(destination);

        await using var download = await store.OpenReadAsync(blobRef, cancellationToken).ConfigureAwait(false);
        if (download is null) return false;

        await download.Content.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Enumerates every blob under a prefix, walking <see cref="IBlobStore.ListAsync"/> page by page —
    /// the flat (recursive) enumeration migration and backup tooling wants.
    /// </summary>
    /// <param name="store">The store to enumerate.</param>
    /// <param name="container">The container to list.</param>
    /// <param name="prefix">Only names starting with this prefix, or <c>null</c> for all.</param>
    /// <param name="state">Only blobs in this lifecycle state, or <c>null</c> for all.</param>
    /// <param name="pageSize">The page size used for the underlying listing calls.</param>
    /// <param name="cancellationToken">Token used to cancel the enumeration.</param>
    public static async IAsyncEnumerable<BlobMetadata> ListAllAsync(
        this IBlobStore store,
        string container,
        string? prefix = null,
        BlobLifecycleState? state = null,
        int pageSize = 500,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(container);

        string? continuationToken = null;
        do {
            var page = await store.ListAsync(
                new BlobListRequest {
                    Container = container,
                    Prefix = prefix,
                    State = state,
                    PageSize = pageSize,
                    ContinuationToken = continuationToken
                },
                cancellationToken).ConfigureAwait(false);

            foreach (var blob in page.Blobs) yield return blob;

            continuationToken = page.ContinuationToken;
        } while (continuationToken is not null);
    }

    /// <summary>
    /// Gets the SHA-256 of a blob's content, as 64 lower-case hex characters: the one the store recorded while saving
    /// it (<see cref="BlobMetadata.ContentSha256"/>), or, for a blob without one, computed by reading the content once.
    /// </summary>
    /// <remarks>
    /// Use it where one code path must work for every blob — old blobs, blobs from another producer, Azure staged
    /// uploads — instead of reading <see cref="BlobMetadata.ContentSha256"/> and falling back by hand. A computed hash
    /// is not written back: the store's metadata stays what the store recorded.
    /// </remarks>
    /// <returns>The hash, or <c>null</c> when the blob does not exist.</returns>
    public static async Task<string?> GetContentSha256Async(
        this IBlobStore store,
        BlobRef blobRef,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(store);

        var metadata = await store.GetMetadataAsync(blobRef, cancellationToken).ConfigureAwait(false);
        if (metadata is null) return null;
        if (metadata.ContentSha256 is { } recorded) return recorded;

        var download = await store.OpenReadAsync(blobRef, cancellationToken).ConfigureAwait(false);
        if (download is null) return null;

        await using (download) {
            var hash = await SHA256.HashDataAsync(download.Content, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexStringLower(hash);
        }
    }

    private static async Task<BlobRef> SaveAndDisposeAsync(
        IBlobStore store,
        BlobUploadRequest request,
        Stream content,
        CancellationToken cancellationToken) {
        await using (content.ConfigureAwait(false)) {
            return await store.SaveAsync(request, content, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> ReadToArrayAsync(BlobDownload download, CancellationToken cancellationToken) {
        if (download.Content is MemoryStream buffered && buffered.TryGetBuffer(out var segment))
            return segment.AsSpan().ToArray();

        var capacity = download.Metadata.Size is > 0 and <= int.MaxValue ? (int)download.Metadata.Size : 0;
        using var memory = new MemoryStream(capacity);
        await download.Content.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }
}
