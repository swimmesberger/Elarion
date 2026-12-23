namespace Elarion.Blobs;

/// <summary>
/// Stores and retrieves binary content.
/// </summary>
/// <remarks>
/// The interface is streaming-first: content flows in and out as <see cref="Stream"/> so callers
/// are never required to buffer a whole blob in memory. Ergonomic <c>byte[]</c>, file, buffered,
/// and copy-to conveniences are provided by <see cref="BlobStoreExtensions"/> over this minimal
/// core, so every backend gets them for free and a new backend implements only the primitives.
/// </remarks>
public interface IBlobStore {
    /// <summary>
    /// Stores a blob from a content stream and returns a lightweight reference to it.
    /// </summary>
    /// <param name="request">Identity and metadata for the blob being stored.</param>
    /// <param name="content">
    /// The content to store. Read to its end; the store records the actual number of bytes read as
    /// <see cref="BlobMetadata.Size"/> regardless of <see cref="BlobUploadRequest.ContentLength"/>.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>A reference to the stored blob.</returns>
    /// <exception cref="BlobDigestMismatchException">
    /// The content does not have the <see cref="BlobUploadRequest.ExpectedContentSha256"/>. Nothing was stored, and a blob
    /// saved under the same name before is unchanged.
    /// </exception>
    Task<BlobRef> SaveAsync(BlobUploadRequest request, Stream content, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a stored blob, or a part of it, for streaming reads.
    /// <see cref="BlobStoreExtensions.OpenReadAsync(IBlobStore, BlobRef, CancellationToken)"/> opens the whole blob.
    /// </summary>
    /// <remarks>
    /// A store reads and sends only the part asked for, give or take one unit of its storage: it never reads the bytes
    /// before the part to get to it. It settles the options with <see cref="BlobReadOptions.Within"/> against the size of
    /// the very version whose bytes it opens, so the metadata and the content of one download always belong together.
    /// </remarks>
    /// <param name="blobRef">Reference to the blob.</param>
    /// <param name="options">The part to open.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>
    /// A disposable <see cref="BlobDownload"/> carrying the metadata of the whole blob, the range it holds and an open
    /// content stream of that range, or <c>null</c> when the blob does not exist. The caller must dispose the result.
    /// </returns>
    Task<BlobDownload?> OpenReadAsync(BlobRef blobRef, BlobReadOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Copies a blob to another place in this store. The content does not pass through the application.
    /// </summary>
    /// <remarks>
    /// The copy has the content, the content type, the size and the recorded hash of one version of the source, and is
    /// independent of it afterwards. Its state, expiry and owner are the target's, never the source's. A blob at the
    /// target is replaced as <see cref="SaveAsync"/> replaces it. When the target is the source itself, the content stays
    /// and the blob takes the target's state, expiry and owner.
    /// </remarks>
    /// <param name="source">Reference to the blob to copy.</param>
    /// <param name="target">The place of the copy, and its lifecycle and owner.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>
    /// A reference to the copy, or <c>null</c> when the source does not exist; the target is then unchanged.
    /// </returns>
    /// <exception cref="InvalidOperationException">The target is pending, and a committed blob is stored there.</exception>
    Task<BlobRef?> CopyAsync(BlobRef source, BlobTarget target, CancellationToken cancellationToken);

    /// <summary>
    /// Moves a blob to another place in this store, or renames it. The content does not pass through the application.
    /// </summary>
    /// <remarks>
    /// The same rules as for <see cref="CopyAsync"/>, but the source is gone afterwards: use the returned reference from
    /// then on. A store that keeps its content apart from the metadata moves it without writing it again. A store without
    /// transactions copies the blob and then deletes the source, so a failure in between leaves both. When the target is
    /// the source itself, the blob stays and takes the target's state, expiry and owner.
    /// </remarks>
    /// <param name="source">Reference to the blob to move.</param>
    /// <param name="target">The new place, and the lifecycle and owner the blob has there.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>
    /// A reference to the blob at its new place, or <c>null</c> when the source does not exist; the target is then
    /// unchanged.
    /// </returns>
    /// <exception cref="InvalidOperationException">The target is pending, and a committed blob is stored there.</exception>
    Task<BlobRef?> MoveAsync(BlobRef source, BlobTarget target, CancellationToken cancellationToken);

    /// <summary>
    /// Retrieves metadata without loading the blob content.
    /// </summary>
    /// <param name="blobRef">Reference to the blob.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The blob metadata, or <c>null</c> when it does not exist.</returns>
    Task<BlobMetadata?> GetMetadataAsync(BlobRef blobRef, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a blob by reference.
    /// </summary>
    /// <param name="blobRef">Reference to the blob.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns><c>true</c> when the blob existed and was deleted; otherwise <c>false</c>.</returns>
    Task<bool> DeleteAsync(BlobRef blobRef, CancellationToken cancellationToken);

    /// <summary>
    /// Checks whether a blob exists.
    /// </summary>
    /// <param name="blobRef">Reference to the blob.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns><c>true</c> when the blob exists; otherwise <c>false</c>.</returns>
    Task<bool> ExistsAsync(BlobRef blobRef, CancellationToken cancellationToken);

    /// <summary>
    /// Lists one page of blobs, optionally rolled up into virtual directories by a delimiter (the
    /// S3/Azure prefix-plus-delimiter model — see <see cref="BlobListRequest"/>).
    /// </summary>
    /// <param name="request">Container, prefix/delimiter, state filter, and paging inputs.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>
    /// The page, with entries in lexicographic (ordinal) name order. A missing container yields an
    /// empty page, not an error. Listing is a browse/ops surface (admin UIs, migration and backup
    /// tooling) — an application queries its own entities for "which blobs belong to X", it does not
    /// enumerate the store.
    /// </returns>
    Task<BlobListing> ListAsync(BlobListRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the containers known to the store, in ascending name order.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The container names.</returns>
    Task<IReadOnlyList<string>> ListContainersAsync(CancellationToken cancellationToken);
}
