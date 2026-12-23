using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The durable PostgreSQL <see cref="IStagedUploadStore"/>, written once against the scope's <see cref="ISqlSession"/>
/// (ADR-0145): a session is a row of <c>staged_uploads</c>, and the bytes it received are content rows of
/// <c>blob_contents</c> that it holds until completion (ADR-0254), so an upload survives a restart and any instance can
/// resume it.
/// </summary>
/// <remarks>
/// <para>
/// An append cuts the chunk into rows of at most <see cref="PostgreSqlBlobStoreOptions.ContentRowSize"/> bytes as it
/// reads it, and writes each with one statement that also advances the session's offset, guarded on the offset the row
/// starts at: a stale or concurrent append changes nothing and is reported as a conflict. Outside a transaction each
/// row commits on its own, so an append that breaks off keeps the rows it finished, as tus asks ("store as much of the
/// received data as possible"), and the client resumes from the offset a status probe reports. One row is in memory at
/// a time.
/// </para>
/// <para>
/// Completion reads the rows back once for the SHA-256 and hands them to the blob with one <c>UPDATE</c> of their owner,
/// which leaves their stored bytes where they are, whatever place the completion names (ADR-0258). When the registered
/// <see cref="IBlobStore"/> is not the PostgreSQL store, completion streams the rows into it through
/// <see cref="IBlobStore.SaveAsync"/> instead.
/// </para>
/// </remarks>
internal sealed class PostgreSqlStagedUploadStore(
    ISqlSession session,
    IUnitOfWork unitOfWork,
    IBlobStore blobStore,
    IOptions<PostgreSqlBlobStoreOptions> options,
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
            BlobId = null
        };

        await session.InsertAsync(row, cancellationToken).ConfigureAwait(false);
        return Map(row);
    }

    /// <inheritdoc />
    public async Task<StagedUpload?> GetAsync(string uploadId, CancellationToken cancellationToken) {
        var row = await FindAsync(uploadId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : Map(row);
    }

    /// <inheritdoc />
    public async Task<StagedUpload> AppendAsync(
        string uploadId,
        long offset,
        Stream chunk,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(chunk);

        // A cheap pre-check, so a stale request is refused before its body is read; the statement per row is the guard.
        var row = await FindAsync(uploadId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.BlobId is not null || offset != row.Offset)
            throw new StagedUploadConflictException(
                $"Upload session '{uploadId}' does not exist, is complete, or is not at offset {offset}.");

        // A declared length caps the read to the remaining bytes; a deferred length reads the caller's whole
        // (caller-bounded) chunk.
        var remaining = row.Length is long declared ? declared - row.Offset : long.MaxValue;
        if (remaining <= 0) return Map(row);

        var position = offset;
        var connection = await session.GetNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            // One statement per row: it advances the session's offset only from where the row starts and inserts the
            // row only if it did, so the guard and the bytes it admits are one atomic step.
            command.CommandText =
                $"""
                 WITH advanced AS (
                     UPDATE {StagedUploadRowSqlMapper.TableName} SET upload_offset = upload_offset + $3
                     WHERE id = $1 AND upload_offset = $2 AND blob_id IS NULL
                     RETURNING id)
                 INSERT INTO {BlobContentRows.Table} (upload_id, byte_offset, content)
                 SELECT id, $2, $4 FROM advanced
                 """;
            var at = new NpgsqlParameter<long>();
            var length = new NpgsqlParameter<long>();
            var data = new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea };
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = uploadId });
            command.Parameters.Add(at);
            command.Parameters.Add(length);
            command.Parameters.Add(data);

            var rows = 0;
            position += await BlobContentRows.CutAsync(
                    chunk,
                    options.Value.ContentRowSize,
                    remaining,
                    async (written, bytes) => {
                        command.Transaction = (NpgsqlTransaction?)session.CurrentTransaction;
                        at.TypedValue = offset + written;
                        length.TypedValue = bytes.Length;
                        data.TypedValue = bytes;
                        if (++rows == 2) await command.PrepareAsync(cancellationToken).ConfigureAwait(false);
                        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                            throw new StagedUploadConflictException(
                                $"Upload session '{uploadId}' is no longer at offset {offset + written}.");
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return Map(row) with { Offset = position };
    }

    /// <inheritdoc />
    public async Task<StagedUpload> CompleteAsync(
        string uploadId,
        StagedUploadCompletion completion,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(completion);

        // Write the pending blob and stamp the session's blob_id atomically: a crash between the two would leave a
        // finished session without its blob reference, and the garbage collector would later delete the blob silently.
        // The blob store writes on the same session, so its statements join the same transaction.
        return await session
            .RunAtomicallyAsync(
                unitOfWork, () => CompleteCoreAsync(uploadId, completion, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<StagedUpload> CompleteCoreAsync(
        string uploadId,
        StagedUploadCompletion completion,
        CancellationToken cancellationToken) {
        // The row lock holds every append off until the transaction ends; an append waiting on it then finds the
        // session complete and reports a conflict. Every append that committed before is in the rows read below.
        var row = await session
            .QueryFirstOrDefaultAsync<StagedUploadRow>(
                $"{StagedUploadRow.Select} WHERE id = {uploadId} FOR UPDATE",
                cancellationToken)
            .ConfigureAwait(false);

        if (row is null) throw new StagedUploadConflictException($"Upload session '{uploadId}' does not exist.");

        if (row.BlobId is not null) {
            completion.EnsureRepeats(uploadId, row.Container!, row.Name!, row.ContentSha256);
            return Map(row);
        }

        if (row.Length is long declared && row.Offset != declared)
            throw new StagedUploadConflictException(
                $"Upload session '{uploadId}' declares {declared} bytes but received {row.Offset}.");

        var (container, name) = completion.PlaceFor(row.Container, row.Name);
        var request = new BlobUploadRequest {
            Container = container,
            Name = name,
            ContentType = row.ContentType,
            ContentLength = row.Offset,
            ExpectedContentSha256 = completion.ExpectedContentSha256,
            InitialState = completion.BlobState,
            ExpiresAt = completion.BlobExpiresAt,
            OwnerId = row.OwnerId
        };
        BlobRef blobRef;
        string? contentSha256;
        if (blobStore is PostgreSqlBlobStore postgreSql) {
            (blobRef, contentSha256) = await postgreSql
                .AdoptStagedContentAsync(request, uploadId, row.Offset, cancellationToken)
                .ConfigureAwait(false);
        }
        else {
            var content = new SessionContentStream(
                session,
                BlobContentRows.UploadPieceAt(uploadId, options.Value.ContentRowSize, row.Offset),
                $"staged upload {uploadId}",
                0,
                row.Offset);
            await using (content.ConfigureAwait(false)) {
                blobRef = await blobStore.SaveAsync(request, content, cancellationToken).ConfigureAwait(false);
            }

            contentSha256 = completion.ExpectedContentSha256;
            // The content now lives in the other store.
            await session.ExecuteOnContentAsync(
                    $"DELETE FROM {BlobContentRow.Table} WHERE upload_id = {uploadId}",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // Mark complete where the blob went, seal a deferred length at the received byte count, and stamp the
        // completed-retention deadline. The session holds no rows any more: they belong to the blob.
        var sessionExpiresAt = completion.SessionExpiresAt;
        var affected = await session.ExecuteAsync(
                $"""
                 UPDATE {StagedUploadRow.Table}
                 SET blob_id = {blobRef.Value}, length = {row.Offset}, expires_at = {sessionExpiresAt},
                     container = {container}, name = {name}, content_sha256 = {contentSha256}
                 WHERE id = {uploadId} AND blob_id IS NULL AND upload_offset = {row.Offset}
                 """,
                cancellationToken)
            .ConfigureAwait(false);

        if (affected == 0)
            // Unreachable while the row lock holds; kept as the guard it was before the lock.
            throw new StagedUploadConflictException(
                $"Upload session '{uploadId}' changed concurrently while completing.");

        return Map(row with { Length = row.Offset, ExpiresAt = sessionExpiresAt, BlobId = blobRef.Value });
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string uploadId, CancellationToken cancellationToken) {
        // The rows it holds go with it: blob_contents references staged_uploads with ON DELETE CASCADE.
        await session
            .ExecuteOnContentAsync($"DELETE FROM {StagedUploadRow.Table} WHERE id = {uploadId}", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> DeleteExpiredAsync(DateTimeOffset olderThanUtc, int batchSize,
        CancellationToken cancellationToken) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        // Reaps both kinds of expired session by their eligibility instant: an incomplete session past its upload
        // expiry (the "abort incomplete multipart upload" analog), with the rows it holds by the cascade, and a
        // completed one past its completed-retention window (completion stamps expires_at), so completed rows do not
        // grow the staging table without bound. A completed row still lives long enough for a status probe to fetch
        // its blob reference; it holds no content, which went to the blob.
        var batch = await session.QueryAsync<ExpiredContentRow>(
                $"""
                 SELECT id, CASE WHEN blob_id IS NULL THEN upload_offset ELSE 0 END AS size FROM {StagedUploadRow.Table}
                 WHERE expires_at < {olderThanUtc}
                 ORDER BY expires_at
                 LIMIT {batchSize}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return await ExpiredContent.DeleteInPartsAsync(
                batch,
                ids => session.ExecuteOnContentAsync(
                    $"DELETE FROM {StagedUploadRow.Table} WHERE id = ANY({ids}) AND expires_at < {olderThanUtc}",
                    cancellationToken))
            .ConfigureAwait(false);
    }

    // Status probes and the append pre-check read the session row only: its bytes are rows of their own, so a HEAD or
    // PATCH on a large in-progress upload never transfers what was received so far.
    private Task<StagedUploadRow?> FindAsync(string uploadId, CancellationToken cancellationToken) {
        return session.QueryFirstOrDefaultAsync<StagedUploadRow>(
            $"{StagedUploadRow.Select} WHERE id = {uploadId}",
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
}
