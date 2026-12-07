using Elarion.Abstractions.Pipeline;
using Elarion.Sql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The durable PostgreSQL <see cref="IStagedUploadStore"/>, written once against the scope's <see cref="ISqlSession"/>
/// (ADR-0145): it stages the in-progress bytes in a <c>bytea</c> column of <c>staged_uploads</c>, so an upload survives
/// a restart and any instance can resume it.
/// </summary>
/// <remarks>
/// Each chunk is appended with one conditional <c>UPDATE … SET data = data || …</c> guarded on the current offset, so
/// a stale or concurrent append is rejected as a conflict. The staged bytes are buffered in memory per chunk and again
/// at completion; for the very large uploads where that matters, a later step is large-object or chunk-row storage.
/// </remarks>
internal sealed class PostgreSqlStagedUploadStore(
    ISqlSession session,
    IUnitOfWork unitOfWork,
    IBlobStore blobStore,
    TimeProvider timeProvider) : IStagedUploadStore {
    /// <inheritdoc />
    public async Task<StagedUpload> CreateAsync(StagedUploadCreation creation, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(creation);

        var row = new StagedUploadRow {
            Id = Guid.CreateVersion7().ToString("N"),
            Container = creation.Container,
            Name = creation.Name,
            Length = creation.Length,
            Offset = 0,
            ContentType = creation.ContentType,
            Metadata = creation.Metadata,
            OwnerId = creation.OwnerId,
            ExpiresAt = creation.ExpiresAt,
            CreatedAt = timeProvider.GetUtcNow(),
            BlobId = null,
            Data = []
        };

        await session.InsertAsync(row, cancellationToken).ConfigureAwait(false);
        return Map(row);
    }

    /// <inheritdoc />
    public async Task<StagedUpload?> GetAsync(string uploadId, CancellationToken cancellationToken) {
        var row = await FindHeaderAsync(uploadId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : Map(row);
    }

    /// <inheritdoc />
    public async Task<StagedUpload> AppendAsync(
        string uploadId,
        long offset,
        Stream chunk,
        CancellationToken cancellationToken) {
        var row = await FindHeaderAsync(uploadId, cancellationToken).ConfigureAwait(false);

        if (row is null || row.BlobId is not null || offset != row.Offset)
            throw new StagedUploadConflictException(
                $"Upload session '{uploadId}' does not exist, is complete, or is not at offset {offset}.");

        // A declared length caps the read to the remaining bytes; a deferred length reads the caller's whole
        // (caller-bounded) chunk.
        var remaining = row.Length is long declared ? declared - row.Offset : long.MaxValue;
        var bytes = await ReadAtMostAsync(chunk, remaining, cancellationToken).ConfigureAwait(false);
        long length = bytes.Length;

        // Conditional append: only advances a row still at the expected offset and not yet completed, so a concurrent
        // or replayed append affects no row and is reported as a conflict.
        var affected = await session.ExecuteAsync(
                $"""
                 UPDATE {StagedUploadRow.Table} SET data = data || {bytes}, upload_offset = upload_offset + {length}
                 WHERE id = {uploadId} AND upload_offset = {offset} AND blob_id IS NULL
                 """,
                cancellationToken)
            .ConfigureAwait(false);

        if (affected == 0)
            throw new StagedUploadConflictException($"Upload session '{uploadId}' is no longer at offset {offset}.");

        return Map(row) with { Offset = offset + length };
    }

    /// <inheritdoc />
    public async Task<StagedUpload> CompleteAsync(
        string uploadId,
        StagedUploadCompletion completion,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(completion);

        // Write the pending blob and stamp the session's blob_id atomically: a crash between the two would leave a
        // finished session without its blob reference, and the garbage collector would later delete the blob silently.
        // One transaction makes both land or neither: the caller's when one is open, otherwise a unit of work begun
        // here on the session. The blob store writes on the same session, so its save joins it.
        var unit = session.CurrentTransaction is null
            ? await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false)
            : null;
        try {
            var row = await session
                .QueryFirstOrDefaultAsync<StagedUploadRow>(
                    $"{StagedUploadRow.Select} WHERE id = {uploadId}",
                    cancellationToken)
                .ConfigureAwait(false);

            if (row is null) throw new StagedUploadConflictException($"Upload session '{uploadId}' does not exist.");

            if (row.BlobId is not null) return Map(row);

            if (row.Length is long declared && row.Offset != declared)
                throw new StagedUploadConflictException(
                    $"Upload session '{uploadId}' declares {declared} bytes but received {row.Offset}.");

            var blobRef = await blobStore.SaveAsync(
                    new BlobUploadRequest {
                        Container = row.Container,
                        Name = row.Name,
                        ContentType = row.ContentType,
                        ContentLength = row.Offset,
                        InitialState = BlobLifecycleState.Pending,
                        ExpiresAt = completion.BlobExpiresAt,
                        OwnerId = row.OwnerId
                    },
                    new MemoryStream(row.Data, false),
                    cancellationToken)
                .ConfigureAwait(false);

            // Mark complete, seal a deferred length at the received byte count, drop the staged bytes (the content now
            // lives in the blob), and stamp the completed-retention deadline. Guarded on the loaded offset, so a
            // concurrent append between the read and this stamp is a conflict instead of silently losing its bytes.
            var sessionExpiresAt = completion.SessionExpiresAt;
            var affected = await session.ExecuteAsync(
                    $"""
                     UPDATE {StagedUploadRow.Table}
                     SET blob_id = {blobRef.Value}, length = {row.Offset}, data = ''::bytea,
                         expires_at = {sessionExpiresAt}
                     WHERE id = {uploadId} AND blob_id IS NULL AND upload_offset = {row.Offset}
                     """,
                    cancellationToken)
                .ConfigureAwait(false);

            if (affected == 0)
                // A concurrent completion or append won the race. Not committing the unit of work begun here also
                // discards the duplicate blob written above; inside a caller's transaction, the duplicate pending blob
                // is reclaimed by garbage collection.
                throw new StagedUploadConflictException(
                    $"Upload session '{uploadId}' changed concurrently while completing.");

            if (unit is not null) await unit.CommitAsync(cancellationToken).ConfigureAwait(false);

            return Map(row with {
                Length = row.Offset,
                ExpiresAt = sessionExpiresAt,
                BlobId = blobRef.Value,
                Data = []
            });
        }
        finally {
            if (unit is not null) await unit.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string uploadId, CancellationToken cancellationToken) {
        await session.ExecuteAsync($"DELETE FROM {StagedUploadRow.Table} WHERE id = {uploadId}", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> DeleteExpiredAsync(DateTimeOffset olderThanUtc, int batchSize,
        CancellationToken cancellationToken) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        // Reaps both kinds of expired session by their eligibility instant: an incomplete session past its upload
        // expiry (the "abort incomplete multipart upload" analog), and a completed one past its completed-retention
        // window (completion stamps expires_at), so completed rows do not grow the staging table without bound. A
        // completed row still lives long enough for a status probe to fetch its blob reference.
        return await session.ExecuteAsync(
                $"""
                 DELETE FROM {StagedUploadRow.Table}
                 WHERE id IN (
                     SELECT id FROM {StagedUploadRow.Table}
                     WHERE expires_at < {olderThanUtc}
                     ORDER BY expires_at
                     LIMIT {batchSize})
                   AND expires_at < {olderThanUtc}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    // Status probes and the append pre-check read only the session header, never the staged bytea, so a HEAD or PATCH
    // on a large in-progress upload does not transfer everything received so far. Only CompleteAsync reads the data.
    private Task<StagedUploadHeader?> FindHeaderAsync(string uploadId, CancellationToken cancellationToken) {
        return session.QueryFirstOrDefaultAsync<StagedUploadHeader>(
            $"{StagedUploadHeader.Select} WHERE id = {uploadId}",
            cancellationToken);
    }

    private static StagedUpload Map(StagedUploadRow row) {
        return new StagedUpload {
            Id = row.Id,
            Length = row.Length,
            Offset = row.Offset,
            ContentType = row.ContentType,
            Metadata = row.Metadata,
            OwnerId = row.OwnerId,
            ExpiresAt = row.ExpiresAt,
            BlobRef = row.BlobId is null ? null : new BlobRef { Value = row.BlobId }
        };
    }

    private static StagedUpload Map(StagedUploadHeader row) {
        return new StagedUpload {
            Id = row.Id,
            Length = row.Length,
            Offset = row.Offset,
            ContentType = row.ContentType,
            Metadata = row.Metadata,
            OwnerId = row.OwnerId,
            ExpiresAt = row.ExpiresAt,
            BlobRef = row.BlobId is null ? null : new BlobRef { Value = row.BlobId }
        };
    }

    private static async Task<byte[]> ReadAtMostAsync(Stream source, long max, CancellationToken cancellationToken) {
        if (max <= 0) return [];

        using var buffer = new MemoryStream();
        var rent = new byte[81920];
        long total = 0;
        while (total < max) {
            var toRead = (int)Math.Min(rent.Length, max - total);
            var read = await source.ReadAsync(rent.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;

            buffer.Write(rent, 0, read);
            total += read;
        }

        return buffer.ToArray();
    }
}
