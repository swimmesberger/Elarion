using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The PostgreSQL <see cref="IBlobStore"/> and <see cref="IBlobLifecycle"/>, written once against the scope's
/// <see cref="ISqlSession"/> (ADR-0145): the metadata is a row of <c>stored_blobs</c>, the content rows of
/// <c>blob_contents</c> of at most <see cref="PostgreSqlBlobStoreOptions.ContentRowSize"/> bytes each (ADR-0254), and
/// both join the unit of work's transaction when one is open, whether the handler wrote through the session or through
/// an EF Core context enlisted in it (ADR-0142).
/// </summary>
/// <remarks>
/// <para>
/// Writes cut the source into rows as they read it, one <c>INSERT</c> per row: no length needs to be known up front,
/// one row is in memory at a time, and there is no size limit but the database's. Every write hashes the bytes as they
/// pass and records their size and SHA-256 (<see cref="BlobMetadata.ContentSha256"/>) in the same transaction as the
/// content. With no transaction open, the metadata and the content are written in a unit of work the store begins and
/// commits itself on the session; in the caller's transaction they stand behind a savepoint. Either way they land
/// together or not at all, and a write that fails leaves the blob stored before as it was. A copy duplicates the rows
/// inside the server, and a move hands them to the target without writing them again (ADR-0258); both run the same way.
/// </para>
/// <para>
/// Reads <b>stream</b>. Outside a transaction, <see cref="OpenReadAsync"/> opens a
/// connection of its own from the data source the scope's <see cref="ISqlDatabase"/> hands out (the session's own, so
/// the same database, pool and type mapping), reads the metadata on it and then the rows of one statement through
/// <see cref="CommandBehavior.SequentialAccess"/>, with the reader, command and connection owned by the returned
/// <see cref="BlobDownload"/>. The session stays out of it, because it keeps its connection until the scope ends:
/// downloads that each held that one while they wait for their own would wait for each other once the pool is empty.
/// </para>
/// <para>
/// Inside a transaction the read must see the transaction's own writes, so it runs on the session's connection, one
/// statement per row, which leaves the connection free between rows and lets the read go on after the transaction ends.
/// Either way, about one row is in memory at a time, in this process and in the database server.
/// </para>
/// </remarks>
internal sealed class PostgreSqlBlobStore(
    ISqlSession session,
    ISqlSessionEnlistment enlistment,
    IUnitOfWork unitOfWork,
    ISqlDatabase database,
    IOptions<PostgreSqlBlobStoreOptions> storeOptions,
    ILogger<PostgreSqlBlobStore> logger,
    TimeProvider timeProvider) : IBlobStore, IBlobLifecycle {
    private const int Pending = (int)BlobLifecycleState.Pending;
    private const int Committed = (int)BlobLifecycleState.Committed;

    // How often a streaming read opens again when the blob was saved anew between its metadata and its content.
    private const int OpenAttempts = 3;

    /// <inheritdoc />
    public async Task<BlobRef> SaveAsync(
        BlobUploadRequest request,
        Stream content,
        CancellationToken cancellationToken) {
        ValidateUploadRequest(request);
        ArgumentNullException.ThrowIfNull(content);
        // Only a source that cannot tell its length is held to the declared one, so a transfer that breaks off is not
        // stored as if it were whole. A seekable source ends where it ends, whatever the hint says.
        var expectedLength = content.CanSeek ? null : request.ContentLength;
        if (expectedLength is long hint) ArgumentOutOfRangeException.ThrowIfNegative(hint, nameof(request));

        var (blobId, size) = await session
            .RunAtomicallyAsync(
                unitOfWork, () => WriteBlobAsync(request, content, expectedLength, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        logger.LogInformation(
            "Blob stored: {BlobId} ({Container}/{Name}, {Size} bytes)",
            blobId,
            request.Container,
            request.Name,
            size);

        return new BlobRef { Value = blobId };
    }

    private async Task<(string BlobId, long Size)> WriteBlobAsync(
        BlobUploadRequest request,
        Stream content,
        long? expectedLength,
        CancellationToken cancellationToken) {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var connection = await session.GetNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (blobId, replaces) = await UpsertMetadataAsync(request, cancellationToken).ConfigureAwait(false);

        // Until the source ends, content that is replaced keeps its rows, size and hash: the source may be a download of
        // this very blob, read on this transaction.
        var startOffset = replaces ? BlobContentRows.ReplacementOffset : 0;
        var size = await BlobContentRows.WriteAsync(
                connection,
                (NpgsqlTransaction?)session.CurrentTransaction,
                blobId,
                startOffset,
                content,
                expectedLength,
                storeOptions.Value.ContentRowSize,
                sha256,
                cancellationToken)
            .ConfigureAwait(false);

        if (replaces) {
            await session.ExecuteOnContentAsync(
                    $"DELETE FROM {BlobContentRow.Table} WHERE blob_id = {blobId} AND byte_offset >= 0",
                    cancellationToken)
                .ConfigureAwait(false);
            // Changes the rows' offset only, so their stored bytes stay where they were written.
            await session.ExecuteOnContentAsync(
                    $"UPDATE {BlobContentRow.Table} SET byte_offset = byte_offset - {startOffset} WHERE blob_id = {blobId}",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // Taken from the bytes just written, and recorded in the same transaction as them. On a mismatch the exception
        // takes back that transaction, or the savepoint in the caller's.
        var hash = Convert.ToHexStringLower(sha256.GetHashAndReset());
        BlobDigestMismatchException.ThrowIfMismatch(request.ExpectedContentSha256, hash);
        await RecordContentAsync(blobId, size, hash, cancellationToken).ConfigureAwait(false);
        return (blobId, size);
    }

    private async Task RecordContentAsync(string blobId, long size, string? hash, CancellationToken cancellationToken) {
        await session.ExecuteAsync(
                $"UPDATE {StoredBlob.Table} SET size = {size}, content_sha256 = {hash} WHERE id = {blobId}",
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Makes the content rows a staged upload holds the content of a blob (ADR-0254): upserts the blob's metadata as
    /// <see cref="SaveAsync"/> does, drops the content it had, hands the upload's rows to it with one <c>UPDATE</c>,
    /// which keeps every row's stored bytes where they are, and records the size and the SHA-256 it reads back from
    /// them. Runs in the caller's open transaction, which must hold the upload's row lock so no append adds a row
    /// meanwhile.
    /// </summary>
    /// <returns>The blob, and the SHA-256 of its content.</returns>
    internal async Task<(BlobRef BlobRef, string ContentSha256)> AdoptStagedContentAsync(
        BlobUploadRequest request,
        string uploadId,
        long size,
        CancellationToken cancellationToken) {
        ValidateUploadRequest(request);
        if (session.CurrentTransaction is null)
            throw new InvalidOperationException("Adopting a staged upload's rows needs the transaction of its completion.");

        // The hash of a staged upload cannot be kept across appends (ADR-0099, ADR-0258), so it is read back once, in
        // this transaction: the rows travel from the database, but none is written again. It is read before anything is
        // written, so a mismatch costs no write and the blob at the target is locked only for the hand-over.
        var connection = await session.GetNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (length, hash) = await BlobContentRows
            .HashUploadAsync(connection, (NpgsqlTransaction?)session.CurrentTransaction, uploadId, cancellationToken)
            .ConfigureAwait(false);
        if (length != size)
            throw new InvalidOperationException(
                $"Staged upload '{uploadId}' holds {length} bytes in its rows, but its offset is {size}.");

        BlobDigestMismatchException.ThrowIfMismatch(request.ExpectedContentSha256, hash);

        var (blobId, replaces) = await UpsertMetadataAsync(request, cancellationToken).ConfigureAwait(false);
        if (replaces) await DeleteContentAsync(blobId, cancellationToken).ConfigureAwait(false);
        await session.ExecuteOnContentAsync(
                $"UPDATE {BlobContentRow.Table} SET blob_id = {blobId}, upload_id = NULL WHERE upload_id = {uploadId}",
                cancellationToken)
            .ConfigureAwait(false);
        await RecordContentAsync(blobId, size, hash, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Blob stored from staged upload {UploadId}: {BlobId} ({Container}/{Name}, {Size} bytes)",
            uploadId,
            blobId,
            request.Container,
            request.Name,
            size);

        return (new BlobRef { Value = blobId }, hash);
    }

    private async Task DeleteContentAsync(string blobId, CancellationToken cancellationToken) {
        await session
            .ExecuteOnContentAsync($"DELETE FROM {BlobContentRow.Table} WHERE blob_id = {blobId}", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One statement in the server duplicates the rows, so the copy costs the storage and the write-ahead log of the
    /// content. It reads the source's metadata and rows from one snapshot, and waits for no save of the source. Until the
    /// transaction ends, the source can be saved but not deleted or moved.
    /// </remarks>
    public async Task<BlobRef?> CopyAsync(BlobRef source, BlobTarget target, CancellationToken cancellationToken) {
        ValidateBlobRef(source);
        ValidateTarget(target);

        var copy = await session
            .RunAtomicallyAsync(
                unitOfWork, () => CopyBlobAsync(source.Value, target, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        if (copy is { } stored)
            logger.LogInformation(
                "Blob copied: {SourceId} to {BlobId} ({Container}/{Name})",
                source.Value, stored.Value, target.Container, target.Name);

        return copy;
    }

    private async Task<BlobRef?> CopyBlobAsync(string sourceId, BlobTarget target, CancellationToken cancellationToken) {
        // Keeps the source from being deleted before its rows are read; a save of it is not held up.
        var source = await session
            .QueryFirstOrDefaultAsync<StoredBlob>(
                $"{StoredBlob.Select} WHERE id = {sourceId} FOR KEY SHARE", cancellationToken)
            .ConfigureAwait(false);
        if (source is null) return null;

        var (blobId, replaces) = await UpsertMetadataAsync(RequestFor(target, source), cancellationToken)
            .ConfigureAwait(false);
        // Onto itself: the content, its size and its hash are there already.
        if (blobId == sourceId) return new BlobRef { Value = blobId };

        if (replaces) await DeleteContentAsync(blobId, cancellationToken).ConfigureAwait(false);
        var connection = await session.GetNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await BlobContentRows
            .CopyAsync(
                connection,
                (NpgsqlTransaction?)session.CurrentTransaction,
                sourceId,
                blobId,
                storeOptions.Value.ContentRowSize,
                cancellationToken)
            .ConfigureAwait(false);
        return new BlobRef { Value = blobId };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Hands the content rows to the target with one <c>UPDATE</c> of their owner, which leaves their stored bytes where
    /// they are, so a move costs the same few kilobytes of write-ahead log per hundred rows whatever the rows hold.
    /// </remarks>
    public async Task<BlobRef?> MoveAsync(BlobRef source, BlobTarget target, CancellationToken cancellationToken) {
        ValidateBlobRef(source);
        ValidateTarget(target);

        var moved = await session
            .RunAtomicallyAsync(
                unitOfWork, () => MoveBlobAsync(source.Value, target, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        if (moved is { } stored)
            logger.LogInformation(
                "Blob moved: {SourceId} to {BlobId} ({Container}/{Name})",
                source.Value, stored.Value, target.Container, target.Name);

        return moved;
    }

    private async Task<BlobRef?> MoveBlobAsync(string sourceId, BlobTarget target, CancellationToken cancellationToken) {
        // Waits for a save of the source to end and holds off the next one, so the rows and the metadata moved are one
        // version.
        var source = await session
            .QueryFirstOrDefaultAsync<StoredBlob>(
                $"{StoredBlob.Select} WHERE id = {sourceId} FOR UPDATE", cancellationToken)
            .ConfigureAwait(false);
        if (source is null) return null;

        var (blobId, replaces) = await UpsertMetadataAsync(RequestFor(target, source), cancellationToken)
            .ConfigureAwait(false);
        if (blobId == sourceId) return new BlobRef { Value = blobId };

        if (replaces) await DeleteContentAsync(blobId, cancellationToken).ConfigureAwait(false);
        await session.ExecuteOnContentAsync(
                $"UPDATE {BlobContentRow.Table} SET blob_id = {blobId} WHERE blob_id = {sourceId}", cancellationToken)
            .ConfigureAwait(false);
        await RecordContentAsync(blobId, source.Size, source.ContentSha256, cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync($"DELETE FROM {StoredBlob.Table} WHERE id = {sourceId}", cancellationToken)
            .ConfigureAwait(false);
        return new BlobRef { Value = blobId };
    }

    private static BlobUploadRequest RequestFor(BlobTarget target, StoredBlob source) {
        return new BlobUploadRequest {
            Container = target.Container,
            Name = target.Name,
            ContentType = source.ContentType,
            InitialState = target.InitialState,
            ExpiresAt = target.ExpiresAt,
            OwnerId = target.OwnerId
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// The rows that hold the part are found by their offset on the index, and the server sends only the part's bytes.
    /// </remarks>
    public async Task<BlobDownload?> OpenReadAsync(
        BlobRef blobRef,
        BlobReadOptions options,
        CancellationToken cancellationToken) {
        ValidateBlobRef(blobRef);
        ArgumentNullException.ThrowIfNull(options);

        return session.CurrentTransaction is not null
            ? await OpenSessionReadAsync(blobRef, options, cancellationToken).ConfigureAwait(false)
            : await OpenStreamingReadAsync(blobRef, options, cancellationToken).ConfigureAwait(false);
    }

    // A read inside an open transaction must see the transaction's own writes, and only the session's connection does; a
    // reader left open on it would block every other statement of the scope, so the read fetches one row per statement.
    private async Task<BlobDownload?> OpenSessionReadAsync(
        BlobRef blobRef,
        BlobReadOptions options,
        CancellationToken cancellationToken) {
        var metadata = await FindAsync(session, blobRef.Value, cancellationToken).ConfigureAwait(false);
        if (metadata is null) return null;

        var range = options.Within(metadata.Size);
        return new BlobDownload(
            ToMetadata(metadata),
            new SessionContentStream(
                session,
                BlobContentRows.BlobPieceAt(metadata, storeOptions.Value.ContentRowSize, range.Offset + range.Length),
                $"blob {metadata.Id}",
                range.Offset,
                range.Offset + range.Length),
            range);
    }

    // Streaming path: metadata and content on one connection whose lifetime the returned BlobDownload owns, so the
    // content flows straight from the wire without materializing the blob in memory.
    private async Task<BlobDownload?> OpenStreamingReadAsync(
        BlobRef blobRef,
        BlobReadOptions options,
        CancellationToken cancellationToken) {
        var own = await OpenOwnSessionAsync(cancellationToken).ConfigureAwait(false);
        var transferred = false;
        try {
            for (var attempt = 1; ; attempt++) {
                var metadata = await FindAsync(own, blobRef.Value, cancellationToken).ConfigureAwait(false);
                if (metadata is null) return null;

                var range = options.Within(metadata.Size);
                // Nothing to read (an empty blob, or a part without bytes): no statement, and the connection goes back.
                if (range.Length == 0)
                    return new BlobDownload(ToMetadata(metadata), new MemoryStream([], false), range);

                var download = await OpenContentAsync(own, metadata, range, cancellationToken).ConfigureAwait(false);
                if (download is not null) {
                    transferred = true;
                    return download;
                }

                // The blob was saved again or deleted between its metadata and its content: read both again.
                if (attempt == OpenAttempts) throw BlobContentRows.Changed($"blob {blobRef.Value}", range.Offset);
            }
        }
        finally {
            if (!transferred) await own.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The download owns `own` from here on. Null when the statement's guard finds the blob changed since its metadata was
    // read; `own` is then free for another attempt.
    private async Task<BlobDownload?> OpenContentAsync(
        ISqlOwnedSession own,
        StoredBlob metadata,
        ByteRange range,
        CancellationToken cancellationToken) {
        var start = range.Offset;
        var end = range.Offset + range.Length;
        var connection = await own.GetNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = BlobContentRows.CreateRangeCommand(
            connection, metadata, storeOptions.Value.ContentRowSize, start, end);
        NpgsqlDataReader? reader = null;
        var transferred = false;
        try {
            reader = await command
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                .ConfigureAwait(false);
            // The part starts with a row, unless the guard refused the statement.
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;

            var download = new BlobDownload(
                ToMetadata(metadata),
                new RowReaderContentStream(command, reader, metadata.Id, start, end),
                range,
                new StreamingReadResources(own, command, reader));
            transferred = true;

            return download;
        }
        finally {
            if (!transferred) {
                if (reader is not null) await reader.DisposeAsync().ConfigureAwait(false);
                await command.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // A connection beside the scope's session, from the same database.
    private ValueTask<ISqlOwnedSession> OpenOwnSessionAsync(CancellationToken cancellationToken) {
        // Asking the session for its connection opens none, and refuses a scope whose database changed after its first
        // statement, as every statement on the session does.
        _ = enlistment.Connection;
        return database.OpenSessionAsync(cancellationToken);
    }

    /// <summary>
    /// The resources behind a streaming read, disposed by <see cref="BlobDownload"/> after the content stream.
    /// Idempotent, so a double-disposed download stays safe.
    /// </summary>
    private sealed class StreamingReadResources(
        ISqlOwnedSession own,
        DbCommand command,
        DbDataReader reader) : IAsyncDisposable {
        private int _disposed;

        public async ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            await reader.DisposeAsync().ConfigureAwait(false);
            await command.DisposeAsync().ConfigureAwait(false);
            await own.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<BlobMetadata?> GetMetadataAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        ValidateBlobRef(blobRef);

        // The metadata of a streamed file is read before its content is opened, in the same scope: a session opened for it
        // would hold its connection for as long as the download runs. An open one is used, so no second one is needed.
        if (session.CurrentTransaction is not null || enlistment.Connection.State is ConnectionState.Open) {
            var blob = await FindAsync(session, blobRef.Value, cancellationToken).ConfigureAwait(false);
            return blob is null ? null : ToMetadata(blob);
        }

        var own = await OpenOwnSessionAsync(cancellationToken).ConfigureAwait(false);
        await using (own.ConfigureAwait(false)) {
            var blob = await FindAsync(own, blobRef.Value, cancellationToken).ConfigureAwait(false);
            return blob is null ? null : ToMetadata(blob);
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        ValidateBlobRef(blobRef);

        // The content rows go with it: blob_contents references stored_blobs with ON DELETE CASCADE.
        var deleted = await session
            .ExecuteOnContentAsync($"DELETE FROM {StoredBlob.Table} WHERE id = {blobRef.Value}", cancellationToken)
            .ConfigureAwait(false);
        if (deleted == 0) return false;

        logger.LogInformation("Blob deleted: {BlobId}", blobRef.Value);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        ValidateBlobRef(blobRef);

        return await session
            .QueryValueAsync<bool>(
                $"SELECT EXISTS (SELECT 1 FROM {StoredBlob.Table} WHERE id = {blobRef.Value})",
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<BlobListing> ListAsync(BlobListRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Container, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.PageSize, nameof(request));

        // Phase 1: one grouped, keyset-paginated query computes the page of entries — blob names and, under a
        // delimiter, the distinct virtual-directory prefixes — in ordinal (COLLATE "C") order. Fetching one extra row
        // tells whether a next page exists without a trailing empty page.
        var entries = await QueryEntriesAsync(request, request.PageSize + 1, cancellationToken).ConfigureAwait(false);
        var hasMore = entries.Count > request.PageSize;
        if (hasMore) entries.RemoveAt(entries.Count - 1);

        // Phase 2: hydrate the metadata of the blob entries (an entry deleted between the two phases is simply
        // omitted). Prefix entries need no second query.
        var blobNames = entries.Where(entry => !entry.IsPrefix).Select(entry => entry.Entry).ToArray();
        var rowsByName = blobNames.Length == 0
            ? []
            : (await session.QueryAsync<StoredBlob>(
                    $"{StoredBlob.Select} WHERE container = {request.Container} AND name = ANY({SqlArray.Of(blobNames)})",
                    cancellationToken)
                .ConfigureAwait(false))
            .ToDictionary(blob => blob.Name, StringComparer.Ordinal);

        var blobs = new List<BlobMetadata>(blobNames.Length);
        var prefixes = new List<string>();
        foreach (var entry in entries)
            if (entry.IsPrefix)
                prefixes.Add(entry.Entry);
            else if (rowsByName.TryGetValue(entry.Entry, out var row)) blobs.Add(ToMetadata(row));

        return new BlobListing {
            Blobs = blobs,
            Prefixes = prefixes,
            ContinuationToken = hasMore && entries.Count > 0 ? EncodeListToken(entries[^1]) : null
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListContainersAsync(CancellationToken cancellationToken) {
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = session.CurrentTransaction;
            command.CommandText = $"SELECT DISTINCT container FROM {StoredBlobSqlMapper.TableName} ORDER BY container";
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false)) {
                var containers = new List<string>();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    containers.Add(reader.GetString(0));

                return containers;
            }
        }
    }

    private async Task<List<BlobListEntryRow>> QueryEntriesAsync(
        BlobListRequest request,
        int limit,
        CancellationToken cancellationToken) {
        // Ordering and the keyset comparison use COLLATE "C", so pages are ordinal-ordered and pagination is stable
        // whatever the database's default collation.
        var prefix = request.Prefix ?? string.Empty;
        var (afterEntry, afterIsPrefix) = DecodeListToken(request.ContinuationToken);

        var filter = new SqlStatement(
            $"container = {request.Container} AND substr(name, 1, length({prefix})) = {prefix}");
        if (request.State is { } state) filter += new SqlStatement($" AND state = {(int)state}");

        SqlStatement sql;
        if (request.Delimiter is { Length: > 0 } delimiter) {
            // The position of the delimiter within the name after the prefix; above 0, the row rolls up into a
            // (delimiter-inclusive) virtual-directory prefix instead of a blob entry.
            var position = new SqlStatement($"strpos(substr(name, length({prefix}) + 1), {delimiter})");
            sql = new SqlStatement(
                $"""
                 SELECT e.entry, e.is_prefix FROM (
                     SELECT DISTINCT
                         CASE WHEN {position} > 0
                              THEN substr(name, 1, length({prefix}) + {position} + length({delimiter}) - 1)
                              ELSE name END AS entry,
                         {position} > 0 AS is_prefix
                     FROM {StoredBlob.Table} WHERE {filter}) AS e
                 """);
            if (afterEntry is not null)
                sql += new SqlStatement($" WHERE (e.entry COLLATE \"C\", e.is_prefix) > ({afterEntry}, {afterIsPrefix})");

            sql += new SqlStatement($" ORDER BY e.entry COLLATE \"C\", e.is_prefix LIMIT {limit}");
        }
        else {
            sql = new SqlStatement($"SELECT name AS entry, false AS is_prefix FROM {StoredBlob.Table} WHERE {filter}");
            if (afterEntry is not null) sql += new SqlStatement($" AND name COLLATE \"C\" > {afterEntry}");

            sql += new SqlStatement($" ORDER BY name COLLATE \"C\" LIMIT {limit}");
        }

        return await session.QueryAsync<BlobListEntryRow>(sql, cancellationToken).ConfigureAwait(false);
    }

    private static string EncodeListToken(BlobListEntryRow entry) {
        return (entry.IsPrefix ? "p|" : "b|") + entry.Entry;
    }

    private static (string? Entry, bool IsPrefix) DecodeListToken(string? token) {
        if (token is null) return (null, false);

        if (token.Length < 2 || token[1] != '|' || token[0] is not ('b' or 'p'))
            throw new ArgumentException("The continuation token is not from this store.", nameof(token));

        return (token[2..], token[0] == 'p');
    }

    /// <inheritdoc />
    public async Task<bool> CommitAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        ValidateBlobRef(blobRef);
        logger.LogDebug("Committing blob {BlobId}", blobRef.Value);

        // One guarded UPDATE on the session. Inside the caller's transaction it commits with the caller's writes and
        // write-locks the row until then, so the garbage collector's delete (which re-checks the pending state) cannot
        // reclaim the still-pending row between this call and the commit. Outside one it is durable at once.
        var promoted = await session.ExecuteAsync(
                $"""
                 UPDATE {StoredBlob.Table} SET state = {Committed}, expires_at = NULL
                 WHERE id = {blobRef.Value} AND state = {Pending}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (promoted > 0) return true;

        // Nothing to promote: already committed (idempotent), or gone (collected, or never stored).
        return await ExistsAsync(blobRef, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> DeleteExpiredPendingAsync(
        DateTimeOffset olderThanUtc,
        int batchSize,
        CancellationToken cancellationToken) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        // The collector runs this on a scope of its own, so each part commits on its own, independently of any caller's
        // transaction. The scan rides the partial index, and each delete checks the pending state and the expiry again,
        // so a blob committed after the scan is left alone. Content rows go with the cascade.
        var batch = await session.QueryAsync<ExpiredContentRow>(
                $"""
                 SELECT id, size FROM {StoredBlob.Table}
                 WHERE state = {Pending} AND expires_at IS NOT NULL AND expires_at < {olderThanUtc}
                 ORDER BY expires_at
                 LIMIT {batchSize}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        var deleted = await ExpiredContent.DeleteInPartsAsync(
                batch,
                ids => session.ExecuteOnContentAsync(
                    $"""
                     DELETE FROM {StoredBlob.Table}
                     WHERE id = ANY({ids})
                       AND state = {Pending} AND expires_at IS NOT NULL AND expires_at < {olderThanUtc}
                     """,
                    cancellationToken))
            .ConfigureAwait(false);

        if (deleted > 0) logger.LogInformation("Garbage collected {Count} expired pending blob(s).", deleted);
        return deleted;
    }

    // Inserts the metadata row, or updates the one stored under the same (container, name), and answers its id and
    // whether it was there before. Size and hash are recorded with the content; until then a replaced blob keeps its old
    // ones. The upsert refuses to turn a committed blob back into a pending one: application data already references it,
    // and an expiry would make it collectable.
    private async Task<(string Id, bool Replaces)> UpsertMetadataAsync(
        BlobUploadRequest request,
        CancellationToken cancellationToken) {
        // The lifecycle state and expiry come from the request: a plain save is committed (no expiry), a pre-upload
        // transport saves pending with an expiry. Only a pending blob keeps its expiry, so a committed blob is never
        // reclaimed by accident.
        var state = (int)request.InitialState;
        var expiresAt = request.InitialState == BlobLifecycleState.Pending ? request.ExpiresAt : null;
        var createdAt = timeProvider.GetUtcNow();
        var newId = Guid.CreateVersion7().ToString();

        var id = await session.QueryValueOrDefaultAsync<string>(
                $"""
                 INSERT INTO {StoredBlob.Table} AS blob
                     (id, container, name, content_type, size, created_at, state, expires_at, owner_id, content_sha256)
                 VALUES ({newId}, {request.Container}, {request.Name}, {request.ContentType}, 0, {createdAt},
                         {state}, {expiresAt}, {request.OwnerId}, NULL)
                 ON CONFLICT (container, name) DO UPDATE SET
                     content_type = EXCLUDED.content_type, created_at = EXCLUDED.created_at,
                     state = EXCLUDED.state, expires_at = EXCLUDED.expires_at, owner_id = EXCLUDED.owner_id
                 WHERE NOT (blob.state = {Committed} AND EXCLUDED.state = {Pending})
                 RETURNING id
                 """,
                cancellationToken)
            .ConfigureAwait(false);

        if (id is null)
            throw new InvalidOperationException(
                $"Blob {request.Container}/{request.Name} is committed; replacing it with a pending one would make it " +
                "eligible for garbage collection.");

        logger.LogDebug("Stored the metadata of blob {BlobId} ({Container}/{Name})", id, request.Container, request.Name);
        return (id, id != newId);
    }

    private static Task<StoredBlob?> FindAsync(
        ISqlStatementSession on,
        string id,
        CancellationToken cancellationToken) {
        return on.QueryFirstOrDefaultAsync<StoredBlob>($"{StoredBlob.Select} WHERE id = {id}", cancellationToken);
    }

    private static BlobMetadata ToMetadata(StoredBlob blob) {
        return new BlobMetadata {
            Id = blob.Id,
            Container = blob.Container,
            Name = blob.Name,
            ContentType = blob.ContentType,
            Size = blob.Size,
            CreatedAt = blob.CreatedAt,
            State = blob.State,
            OwnerId = blob.OwnerId,
            ContentSha256 = blob.ContentSha256
        };
    }

    private static void ValidateUploadRequest(BlobUploadRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Container, nameof(request));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name, nameof(request));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ContentType, nameof(request));
    }

    private static void ValidateTarget(BlobTarget target) {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.Container, nameof(target));
        ArgumentException.ThrowIfNullOrWhiteSpace(target.Name, nameof(target));
    }

    private static void ValidateBlobRef(BlobRef blobRef) {
        ArgumentException.ThrowIfNullOrWhiteSpace(blobRef.Value, nameof(blobRef));
    }
}
