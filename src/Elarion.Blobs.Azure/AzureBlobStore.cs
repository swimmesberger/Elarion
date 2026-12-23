using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Logging;

namespace Elarion.Blobs.Azure;

/// <summary>
/// Azure Blob Storage <see cref="IBlobStore"/> + <see cref="IBlobLifecycle"/> implementation.
/// </summary>
/// <remarks>
/// <para>
/// A blob reference is <c>{container}/{name}</c>, so an upsert of the same container/name overwrites in
/// place and keeps its reference — matching the PostgreSQL store's semantics. Containers are created on
/// demand and must satisfy Azure container naming rules (the framework applies no transformation).
/// </para>
/// <para>
/// The pending/committed lifecycle lives in blob metadata (<c>elarion_state</c>, <c>elarion_expires_at</c>).
/// Two documented deltas from the transactional PostgreSQL store: <see cref="CommitAsync"/> takes effect
/// immediately (Azure has no ambient transaction to join — if the caller's surrounding transaction rolls
/// back, the blob stays committed), and the commit-versus-collection race is closed with ETag
/// preconditions instead of row locks. <see cref="DeleteExpiredPendingAsync"/> scans container listings
/// with metadata, which fits the framework's 1–10 node tier; at larger scale replace the collector with
/// Azure lifecycle-management policies.
/// </para>
/// <para>
/// A save reads the content in 4 MiB blocks and hashes them on the way, so the content's SHA-256
/// (<see cref="BlobMetadata.ContentSha256"/>) is written with the blob, in <c>elarion_content_sha256</c>: content up to
/// one block is one Put Blob, larger content is staged block by block and committed with the hash. A blob that
/// <see cref="AzureStagedUploadStore"/> completes by a server-side copy has a recorded hash only when the completion was
/// held to one.
/// </para>
/// </remarks>
public sealed class AzureBlobStore(
    BlobServiceClient client,
    ILogger<AzureBlobStore> logger) : IBlobStore, IBlobLifecycle {
    /// <summary>The block a save reads, hashes and stages at a time; content up to it is one Put Blob.</summary>
    internal const int BlockSize = 4 * 1024 * 1024;

    // How often a read opens again when the blob was overwritten between its metadata and its content.
    private const int OpenAttempts = 3;

    // How often a copy starts again when its source or its target was overwritten after the store looked at it.
    private const int CopyAttempts = 3;

    private readonly ConcurrentDictionary<string, byte> _ensuredContainers = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public async Task<BlobRef> SaveAsync(
        BlobUploadRequest request,
        Stream content,
        CancellationToken cancellationToken) {
        ValidateUploadRequest(request);
        ArgumentNullException.ThrowIfNull(content);

        var container = await EnsureContainerAsync(request.Container, cancellationToken);

        // The hash joins them once the content has been read.
        var metadata = AzureBlobMetadata.OfBlob(request.InitialState, request.ExpiresAt, request.OwnerId, null);

        await UploadHashedAsync(
            container.GetBlockBlobClient(request.Name),
            content,
            new BlobHttpHeaders { ContentType = request.ContentType },
            metadata,
            request.ExpectedContentSha256,
            cancellationToken);

        var location = new AzureBlobLocation(request.Container, request.Name);
        logger.LogInformation(
            "Blob stored: {Container}/{Name} ({ContentType})",
            request.Container,
            request.Name,
            request.ContentType);

        return location.ToBlobRef();
    }

    /// <summary>
    /// Writes <paramref name="content"/> in blocks of <see cref="BlockSize"/>, hashing each block as it is read, so the
    /// content's SHA-256 is part of the metadata the final request writes: one Put Blob for content that fits a block,
    /// otherwise staged blocks and a block-list commit. Memory stays at one block, whatever the content's size. Content
    /// without the expected hash never reaches that final request, so the blob stored before stays as it was; the service
    /// drops blocks that nobody commits after a week.
    /// </summary>
    private static async Task UploadHashedAsync(
        BlockBlobClient blob,
        Stream content,
        BlobHttpHeaders headers,
        Dictionary<string, string> metadata,
        string? expectedSha256,
        CancellationToken cancellationToken) {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        try {
            var read = await content.ReadAtLeastAsync(buffer.AsMemory(0, BlockSize), BlockSize, false, cancellationToken);
            sha256.AppendData(buffer, 0, read);
            if (read < BlockSize) {
                RecordHash();
                await blob.UploadAsync(
                    new MemoryStream(buffer, 0, read, false),
                    new BlobUploadOptions { HttpHeaders = headers, Metadata = metadata },
                    cancellationToken);
                return;
            }

            // Block ids are unique to this save, so a concurrent save of the same name stages its own blocks; all ids
            // of one blob have the same length, as the service requires.
            var saveId = Guid.CreateVersion7();
            var blockIds = new List<string>();
            while (read > 0) {
                var blockId = Convert.ToBase64String(
                    Encoding.ASCII.GetBytes($"{saveId:N}{blockIds.Count.ToString("d6", CultureInfo.InvariantCulture)}"));
                await blob.StageBlockAsync(
                    blockId, new MemoryStream(buffer, 0, read, false), cancellationToken: cancellationToken);
                blockIds.Add(blockId);

                read = await content.ReadAtLeastAsync(buffer.AsMemory(0, BlockSize), BlockSize, false, cancellationToken);
                sha256.AppendData(buffer, 0, read);
            }

            RecordHash();
            await blob.CommitBlockListAsync(
                blockIds,
                new CommitBlockListOptions { HttpHeaders = headers, Metadata = metadata },
                cancellationToken);
        }
        finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void RecordHash() {
            var hash = Convert.ToHexStringLower(sha256.GetHashAndReset());
            BlobDigestMismatchException.ThrowIfMismatch(expectedSha256, hash);
            metadata[AzureBlobMetadata.ContentSha256Key] = hash;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The service copies the blob. It reads one version of the source, or the store starts again. When the service
    /// takes longer than the request, readers find an empty blob at the target until it is done, and a copy that fails
    /// then leaves an empty one: a blob replaced this way is not brought back. The service replaces a blob only with one
    /// of the same type, so a copy of a completed staged upload (an append blob) does not replace a saved blob (a block
    /// blob), or the other way round; delete the target first.
    /// </remarks>
    public async Task<BlobRef?> CopyAsync(BlobRef source, BlobTarget target, CancellationToken cancellationToken) {
        var copy = await CopyBlobAsync(source, target, cancellationToken);
        if (copy is null) return null;

        logger.LogInformation(
            "Blob copied: {Source} to {Container}/{Name}", source.Value, target.Container, target.Name);
        return copy.Value.Target;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A copy, with its limits, and then the deletion of the source in the version that was copied. When the deletion
    /// fails, both blobs are there; move again. A blob saved at the source in between stays there.
    /// </remarks>
    public async Task<BlobRef?> MoveAsync(BlobRef source, BlobTarget target, CancellationToken cancellationToken) {
        var copy = await CopyBlobAsync(source, target, cancellationToken);
        if (copy is not { } moved) return null;

        if (moved.Target != source)
            try {
                await ClientOf(AzureBlobLocation.Parse(source)).DeleteIfExistsAsync(
                    conditions: new BlobRequestConditions { IfMatch = moved.SourceVersion },
                    cancellationToken: cancellationToken);
            }
            catch (RequestFailedException ex) when (ex.Status == 412) {
                // Saved anew since it was copied: that is another blob, and not the one that was moved.
            }

        logger.LogInformation(
            "Blob moved: {Source} to {Container}/{Name}", source.Value, target.Container, target.Name);
        return moved.Target;
    }

    private async Task<(BlobRef Target, ETag SourceVersion)?> CopyBlobAsync(
        BlobRef source,
        BlobTarget target,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.Container, nameof(target));
        ArgumentException.ThrowIfNullOrWhiteSpace(target.Name, nameof(target));
        var sourceLocation = AzureBlobLocation.Parse(source);
        var targetLocation = new AzureBlobLocation(target.Container, target.Name);
        var sourceBlob = ClientOf(sourceLocation);
        var targetBlob = ClientOf(targetLocation);

        for (var attempt = 1;; attempt++) {
            BlobProperties properties;
            try {
                properties = await sourceBlob.GetPropertiesAsync(cancellationToken: cancellationToken);
            }
            catch (RequestFailedException ex) when (ex.Status == 404) {
                return null;
            }

            var metadata = AzureBlobMetadata.OfBlob(
                target.InitialState,
                target.ExpiresAt,
                target.OwnerId,
                AzureBlobMetadata.ContentSha256Of(properties.Metadata));
            var sourceVersion = new BlobRequestConditions { IfMatch = properties.ETag };
            try {
                if (sourceLocation == targetLocation) {
                    if (target.InitialState == BlobLifecycleState.Pending)
                        AzureBlobReplacement.ThrowIfCommitted(sourceBlob, properties);
                    await sourceBlob.SetMetadataAsync(metadata, sourceVersion, cancellationToken);
                }
                else {
                    await EnsureContainerAsync(target.Container, cancellationToken);
                    var copy = await targetBlob.StartCopyFromUriAsync(
                        sourceBlob.Uri,
                        new BlobCopyFromUriOptions {
                            Metadata = metadata,
                            SourceConditions = sourceVersion,
                            DestinationConditions = await AzureBlobReplacement.ConditionsAsync(
                                targetBlob, target.InitialState, cancellationToken)
                        },
                        cancellationToken);
                    await copy.WaitForCompletionAsync(cancellationToken);
                }

                return (targetLocation.ToBlobRef(), properties.ETag);
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412 && attempt < CopyAttempts) {
                // The source or the target changed since it was looked at: look again.
            }
            catch (RequestFailedException ex) when (ex.Status == 412) {
                throw new IOException(
                    $"Blob {source.Value} or its target kept changing while it was copied; copy it again.", ex);
            }
        }
    }

    private BlobClient ClientOf(AzureBlobLocation location) {
        return client.GetBlobContainerClient(location.Container).GetBlobClient(location.Name);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A part is one ranged download, so the service sends its bytes and no others. The whole blob is opened as the SDK's
    /// seekable stream, which fetches it piece by piece.
    /// </remarks>
    public async Task<BlobDownload?> OpenReadAsync(
        BlobRef blobRef,
        BlobReadOptions options,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        var location = AzureBlobLocation.Parse(blobRef);
        var blob = client.GetBlobContainerClient(location.Container).GetBlobClient(location.Name);

        for (var attempt = 1;; attempt++)
            try {
                var properties = (await blob.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
                var metadata = ToMetadata(location, properties);
                var range = options.Within(metadata.Size);
                // The service refuses a range without bytes, so nothing is asked for.
                if (range.Length == 0) return new BlobDownload(metadata, new MemoryStream([], false), range);

                // Only the version the metadata describes, so a blob overwritten in between is noticed.
                var sameVersion = new BlobRequestConditions { IfMatch = properties.ETag };
                if (range.Length == metadata.Size)
                    return new BlobDownload(
                        metadata,
                        await blob.OpenReadAsync(
                            new BlobOpenReadOptions(false) { Conditions = sameVersion }, cancellationToken));

                var part = await blob.DownloadStreamingAsync(
                    new BlobDownloadOptions {
                        Range = new HttpRange(range.Offset, range.Length), Conditions = sameVersion
                    },
                    cancellationToken);
                return new BlobDownload(metadata, part.Value.Content, range);
            }
            catch (RequestFailedException ex) when (ex.Status == 404) {
                return null;
            }
            catch (RequestFailedException ex) when (ex.Status == 412) {
                // Overwritten between its metadata and its content: read both again.
                if (attempt == OpenAttempts)
                    throw new IOException(
                        $"The content of blob {blobRef.Value} kept changing while it was opened; open it again.", ex);
            }
    }

    /// <inheritdoc />
    public async Task<BlobMetadata?> GetMetadataAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        var location = AzureBlobLocation.Parse(blobRef);
        var blob = client.GetBlobContainerClient(location.Container).GetBlobClient(location.Name);

        try {
            var properties = await blob.GetPropertiesAsync(cancellationToken: cancellationToken);
            return ToMetadata(location, properties.Value);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        var location = AzureBlobLocation.Parse(blobRef);
        var blob = client.GetBlobContainerClient(location.Container).GetBlobClient(location.Name);

        var response = await blob.DeleteIfExistsAsync(cancellationToken: cancellationToken);
        if (response.Value) logger.LogInformation("Blob deleted: {BlobRef}", blobRef.Value);

        return response.Value;
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        var location = AzureBlobLocation.Parse(blobRef);
        var blob = client.GetBlobContainerClient(location.Container).GetBlobClient(location.Name);
        var response = await blob.ExistsAsync(cancellationToken);
        return response.Value;
    }

    /// <inheritdoc />
    public async Task<BlobListing> ListAsync(BlobListRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Container, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.PageSize, nameof(request));

        var container = client.GetBlobContainerClient(request.Container);
        var prefix = string.IsNullOrEmpty(request.Prefix) ? null : request.Prefix;
        var continuationToken = string.IsNullOrEmpty(request.ContinuationToken) ? null : request.ContinuationToken;
        var blobs = new List<BlobMetadata>();
        var prefixes = new List<string>();
        string? nextToken = null;

        // The service pages natively (continuation tokens are Azure's own). A blob without Elarion
        // state metadata (written by another producer) reads as Committed. The lifecycle-state filter
        // is applied per page after listing — Azure cannot filter by metadata server-side — so a
        // filtered page may carry fewer items than PageSize while more remain (documented on
        // BlobListRequest.State).
        try {
            if (request.Delimiter is { Length: > 0 } delimiter) {
                var pageable = container.GetBlobsByHierarchyAsync(
                    BlobTraits.Metadata, BlobStates.None, delimiter, prefix, cancellationToken);
                await foreach (var page in pageable.AsPages(continuationToken, request.PageSize)) {
                    foreach (var item in page.Values)
                        if (item.IsPrefix)
                            prefixes.Add(item.Prefix);
                        else
                            AddIfMatchesState(blobs, request, item.Blob);

                    nextToken = string.IsNullOrEmpty(page.ContinuationToken) ? null : page.ContinuationToken;
                    break;
                }
            }
            else {
                var pageable = container.GetBlobsAsync(
                    new GetBlobsOptions { Traits = BlobTraits.Metadata, Prefix = prefix }, cancellationToken);
                await foreach (var page in pageable.AsPages(continuationToken, request.PageSize)) {
                    foreach (var item in page.Values) AddIfMatchesState(blobs, request, item);

                    nextToken = string.IsNullOrEmpty(page.ContinuationToken) ? null : page.ContinuationToken;
                    break;
                }
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 404) {
            // A missing container yields an empty listing, matching the relational store.
        }

        return new BlobListing {
            Blobs = blobs,
            Prefixes = prefixes,
            ContinuationToken = nextToken
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListContainersAsync(CancellationToken cancellationToken) {
        var names = new List<string>();
        await foreach (var containerItem in client.GetBlobContainersAsync(cancellationToken: cancellationToken))
            names.Add(containerItem.Name);

        return names;
    }

    private void AddIfMatchesState(List<BlobMetadata> blobs, BlobListRequest request, BlobItem item) {
        var state = item.Metadata is not null && AzureBlobMetadata.IsPending(item.Metadata)
            ? BlobLifecycleState.Pending
            : BlobLifecycleState.Committed;
        if (request.State is { } filter && filter != state) return;

        var location = new AzureBlobLocation(request.Container, item.Name);
        blobs.Add(new BlobMetadata {
            Id = location.ToBlobRef().Value,
            Container = location.Container,
            Name = location.Name,
            ContentType = item.Properties.ContentType ?? "application/octet-stream",
            Size = item.Properties.ContentLength ?? 0,
            CreatedAt = item.Properties.CreatedOn ?? default,
            State = state,
            OwnerId = item.Metadata is null
                ? null
                : AzureBlobMetadata.Decode(item.Metadata, AzureBlobMetadata.OwnerKey),
            ContentSha256 = item.Metadata is null ? null : AzureBlobMetadata.ContentSha256Of(item.Metadata)
        });
    }

    /// <inheritdoc />
    public async Task<bool> CommitAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        var location = AzureBlobLocation.Parse(blobRef);
        var blob = client.GetBlobContainerClient(location.Container).GetBlobClient(location.Name);

        // ETag-guarded metadata flip, retried on concurrent modification: the garbage collector deletes
        // only with the ETag it listed, so whichever of commit/collect lands first invalidates the other.
        for (var attempt = 0;; attempt++) {
            BlobProperties properties;
            try {
                properties = await blob.GetPropertiesAsync(cancellationToken: cancellationToken);
            }
            catch (RequestFailedException ex) when (ex.Status == 404) {
                return false;
            }

            if (!AzureBlobMetadata.IsPending(properties.Metadata)) return true;

            var metadata = new Dictionary<string, string>(properties.Metadata, StringComparer.Ordinal) {
                [AzureBlobMetadata.StateKey] = AzureBlobMetadata.CommittedState
            };
            metadata.Remove(AzureBlobMetadata.ExpiresAtKey);

            try {
                await blob.SetMetadataAsync(
                    metadata,
                    new BlobRequestConditions { IfMatch = properties.ETag },
                    cancellationToken);
                logger.LogDebug("Committed blob {BlobRef}", blobRef.Value);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 412 && attempt < 3) {
                // Concurrently modified; re-read and retry.
            }
            catch (RequestFailedException ex) when (ex.Status == 404) {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> DeleteExpiredPendingAsync(
        DateTimeOffset olderThanUtc,
        int batchSize,
        CancellationToken cancellationToken) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        // Metadata-filtered listing across the account's containers. Only blobs carrying the Elarion
        // state metadata are ever considered, so foreign blobs in shared accounts are untouched. Each
        // delete is ETag-guarded, so a blob committed between the listing and the delete is left alone.
        var deleted = 0;
        await foreach (var containerItem in client.GetBlobContainersAsync(cancellationToken: cancellationToken)) {
            var container = client.GetBlobContainerClient(containerItem.Name);
            var listing = container.GetBlobsAsync(
                new GetBlobsOptions { Traits = BlobTraits.Metadata }, cancellationToken);
            await foreach (var blobItem in listing) {
                if (blobItem.Metadata is null || !AzureBlobMetadata.IsPending(blobItem.Metadata)) continue;

                if (AzureBlobMetadata.ParseInstant(blobItem.Metadata, AzureBlobMetadata.ExpiresAtKey)
                        is not { } expiresAt || expiresAt >= olderThanUtc)
                    continue;

                try {
                    var response = await container.GetBlobClient(blobItem.Name).DeleteIfExistsAsync(
                        conditions: new BlobRequestConditions { IfMatch = blobItem.Properties.ETag },
                        cancellationToken: cancellationToken);
                    if (response.Value) deleted++;
                }
                catch (RequestFailedException ex) when (ex.Status == 412) {
                    // Committed (or replaced) concurrently; leave it alone.
                }

                if (deleted >= batchSize) {
                    LogCollected(deleted);
                    return deleted;
                }
            }
        }

        LogCollected(deleted);
        return deleted;
    }

    internal async Task<BlobContainerClient> EnsureContainerAsync(string containerName,
        CancellationToken cancellationToken) {
        var container = client.GetBlobContainerClient(containerName);
        if (_ensuredContainers.ContainsKey(containerName)) return container;

        await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        _ensuredContainers.TryAdd(containerName, 0);
        return container;
    }

    private void LogCollected(int deleted) {
        if (deleted > 0) logger.LogInformation("Garbage collected {Count} expired pending blob(s).", deleted);
    }

    private static BlobMetadata ToMetadata(AzureBlobLocation location, BlobProperties properties) {
        return new BlobMetadata {
            Id = location.ToBlobRef().Value,
            Container = location.Container,
            Name = location.Name,
            ContentType = properties.ContentType,
            Size = properties.ContentLength,
            CreatedAt = properties.CreatedOn,
            State = AzureBlobMetadata.IsPending(properties.Metadata)
                ? BlobLifecycleState.Pending
                : BlobLifecycleState.Committed,
            OwnerId = AzureBlobMetadata.Decode(properties.Metadata, AzureBlobMetadata.OwnerKey),
            ContentSha256 = AzureBlobMetadata.ContentSha256Of(properties.Metadata)
        };
    }

    private static void ValidateUploadRequest(BlobUploadRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Container, nameof(request));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name, nameof(request));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ContentType, nameof(request));
    }
}
