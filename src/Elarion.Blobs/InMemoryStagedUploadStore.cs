using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Blobs;

/// <summary>
/// In-memory <see cref="IStagedUploadStore"/>: the single-instance default. Staged bytes live in
/// process, so in-progress uploads do not survive a restart and are not shared across instances — use a
/// durable provider-backed store (for example PostgreSQL or Azure staging) for those guarantees.
/// </summary>
/// <remarks>
/// Registered as a singleton so staging state persists across the requests of one upload; the scoped
/// <see cref="IBlobStore"/> is resolved on a fresh scope at completion (the completed blob is its own
/// unit of work).
/// </remarks>
public sealed class InMemoryStagedUploadStore(IServiceScopeFactory scopeFactory) : IStagedUploadStore {
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<StagedUpload> CreateAsync(StagedUploadCreation creation, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(creation);

        var id = Guid.CreateVersion7().ToString("N");
        var upload = new StagedUpload {
            Id = id,
            Length = creation.Length,
            Offset = 0,
            ContentType = creation.ContentType,
            Metadata = creation.Metadata,
            OwnerId = creation.OwnerId,
            ExpiresAt = creation.ExpiresAt,
            BlobRef = null
        };

        _entries[id] = new Entry(creation.Container, creation.Name, upload);
        return Task.FromResult(upload);
    }

    /// <inheritdoc />
    public Task<StagedUpload?> GetAsync(string uploadId, CancellationToken cancellationToken) {
        return Task.FromResult(_entries.TryGetValue(uploadId, out var entry) ? entry.Upload : null);
    }

    /// <inheritdoc />
    public async Task<StagedUpload> AppendAsync(
        string uploadId,
        long offset,
        Stream chunk,
        CancellationToken cancellationToken) {
        if (!_entries.TryGetValue(uploadId, out var entry))
            throw new StagedUploadConflictException($"Upload session '{uploadId}' does not exist.");

        await entry.Gate.WaitAsync(cancellationToken);
        try {
            ThrowIfDeleted(entry, uploadId);
            var upload = entry.Upload;
            if (upload.IsComplete)
                throw new StagedUploadConflictException($"Upload session '{uploadId}' is already complete.");

            if (offset != upload.Offset)
                throw new StagedUploadConflictException(
                    $"The append offset {offset} does not match the current offset {upload.Offset}.");

            // A previous append may have failed mid-chunk (for example a client disconnect while reading
            // the caller's stream), leaving partial bytes past the committed offset. Truncate back to the
            // committed offset so each append is atomic-per-chunk — the protocol-correct resend of the
            // whole chunk then lands after the last committed byte, matching the conditional-append
            // guarantees of the durable stores.
            entry.Buffer.SetLength(upload.Offset);
            entry.Buffer.Position = upload.Offset;

            // A declared length caps the read to the remaining bytes; a deferred length reads the caller's
            // whole (caller-bounded) chunk.
            var remaining = upload.Length is long length ? length - upload.Offset : long.MaxValue;
            var written = await CopyAtMostAsync(chunk, entry.Buffer, remaining, cancellationToken);
            upload = upload with { Offset = upload.Offset + written };

            entry.Upload = upload;
            return upload;
        }
        finally {
            entry.Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<StagedUpload> CompleteAsync(
        string uploadId,
        StagedUploadCompletion completion,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(completion);

        if (!_entries.TryGetValue(uploadId, out var entry))
            throw new StagedUploadConflictException($"Upload session '{uploadId}' does not exist.");

        await entry.Gate.WaitAsync(cancellationToken);
        try {
            ThrowIfDeleted(entry, uploadId);
            var upload = entry.Upload;
            if (upload.IsComplete) {
                completion.EnsureRepeats(uploadId, entry.Container!, entry.Name!, entry.ContentSha256);
                return upload;
            }

            if (upload.Length is long declared && upload.Offset != declared)
                throw new StagedUploadConflictException(
                    $"Upload session '{uploadId}' declares {declared} bytes but received {upload.Offset}.");

            var (container, name) = completion.PlaceFor(entry.Container, entry.Name);
            var blobRef = await SaveBlobAsync(entry, upload, container, name, completion, cancellationToken);
            entry.Container = container;
            entry.Name = name;
            entry.ContentSha256 = completion.ExpectedContentSha256;
            upload = upload with {
                // A deferred length seals at the received byte count.
                Length = upload.Offset,
                ExpiresAt = completion.SessionExpiresAt,
                BlobRef = blobRef
            };

            entry.Upload = upload;
            return upload;
        }
        finally {
            entry.Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string uploadId, CancellationToken cancellationToken) {
        if (_entries.TryRemove(uploadId, out var entry)) await DisposeEntryAsync(entry, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> DeleteExpiredAsync(DateTimeOffset olderThanUtc, int batchSize,
        CancellationToken cancellationToken) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        // Reap by expiry regardless of completion: an incomplete session past its upload-expiry window,
        // and a completed session past its completed-retention window (stamped at completion), so session
        // records do not accumulate in memory unbounded.
        var expired = _entries
            .Where(pair => pair.Value.Upload.ExpiresAt < olderThanUtc)
            .Select(pair => pair.Key)
            .Take(batchSize)
            .ToList();

        foreach (var key in expired)
            if (_entries.TryRemove(key, out var entry))
                await DisposeEntryAsync(entry, cancellationToken);

        return expired.Count;
    }

    // Disposal takes the per-entry gate and flags the entry first, so a delete racing an in-flight
    // append surfaces as the same conflict the durable stores report (their conditional appends affect
    // zero rows once the session row is gone) instead of an ObjectDisposedException from the buffer.
    private static async Task DisposeEntryAsync(Entry entry, CancellationToken cancellationToken) {
        await entry.Gate.WaitAsync(cancellationToken);
        try {
            entry.Deleted = true;
            entry.Buffer.Dispose();
        }
        finally {
            entry.Gate.Release();
        }
    }

    private static void ThrowIfDeleted(Entry entry, string uploadId) {
        if (entry.Deleted) throw new StagedUploadConflictException($"Upload session '{uploadId}' does not exist.");
    }

    private async Task<BlobRef> SaveBlobAsync(
        Entry entry,
        StagedUpload upload,
        string container,
        string name,
        StagedUploadCompletion completion,
        CancellationToken cancellationToken) {
        entry.Buffer.Position = 0;

        // Resolve the (scoped) blob store on a fresh scope: completing the upload is its own unit of
        // work, independent of any request scope.
        await using var scope = scopeFactory.CreateAsyncScope();
        var blobStore = scope.ServiceProvider.GetRequiredService<IBlobStore>();
        var blobRef = await blobStore.SaveAsync(
            new BlobUploadRequest {
                Container = container,
                Name = name,
                ContentType = upload.ContentType,
                ContentLength = upload.Offset,
                ExpectedContentSha256 = completion.ExpectedContentSha256,
                InitialState = completion.BlobState,
                ExpiresAt = completion.BlobExpiresAt,
                OwnerId = upload.OwnerId
            },
            entry.Buffer,
            cancellationToken);

        // The bytes now live in the blob; drop the staging buffer but keep the (small) session record so
        // a client can still resolve the blob reference until the session expires.
        entry.Buffer.Dispose();
        entry.Buffer = new MemoryStream();
        return blobRef;
    }

    private static async Task<long> CopyAtMostAsync(Stream source, Stream destination, long max,
        CancellationToken cancellationToken) {
        if (max <= 0) return 0;

        var buffer = new byte[81920];
        long total = 0;
        while (total < max) {
            var toRead = (int)Math.Min(buffer.Length, max - total);
            var read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
            if (read == 0) break;

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            total += read;
        }

        return total;
    }

    private sealed class Entry(string? container, string? name, StagedUpload upload) {
        /// <summary>Where the blob goes: as created, then as completed.</summary>
        public string? Container { get; set; } = container;

        public string? Name { get; set; } = name;

        /// <summary>The digest the completion confirmed; the blob store recorded any other with the blob.</summary>
        public string? ContentSha256 { get; set; }

        public StagedUpload Upload { get; set; } = upload;

        public MemoryStream Buffer { get; set; } = new();

        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>Set under the gate when the session is deleted, so a racing append/complete conflicts cleanly.</summary>
        public bool Deleted { get; set; }
    }
}
