using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The PostgreSQL <see cref="IBlobStore"/> and <see cref="IBlobLifecycle"/>, written once against the scope's
/// <see cref="ISqlSession"/> (ADR-0145): the metadata is a row of <c>stored_blobs</c>, the content a <c>bytea</c> row of
/// <c>blob_contents</c>, and both join the unit of work's transaction when one is open, whether the handler wrote
/// through the session or through an EF Core context enlisted in it (ADR-0142).
/// </summary>
/// <remarks>
/// <para>
/// Writes stream a seekable source straight through the Npgsql binary protocol without buffering. A non-seekable
/// source streams without buffering too when the caller supplies a <see cref="BlobUploadRequest.ContentLength"/> hint
/// (the protocol needs the length up front; the bytes are verified against the hint so the recorded size stays
/// truthful); without a hint it is buffered first only to learn its length. Every write hashes the bytes as they pass
/// and records their SHA-256 (<see cref="BlobMetadata.ContentSha256"/>) in the same transaction as the content. With no
/// transaction open, the metadata and the content are written in a unit of work the store begins and commits itself on
/// the session, so they land together or not at all.
/// </para>
/// <para>
/// Reads <b>stream</b>: <see cref="OpenReadAsync"/> opens a connection of its own from the data source the scope's
/// <see cref="ISqlDatabase"/> hands out (the session's own, so the same database, pool and type mapping) and reads
/// through <see cref="CommandBehavior.SequentialAccess"/> and <see cref="DbDataReader.GetStream"/>, with the reader,
/// command and connection owned by the returned <see cref="BlobDownload"/>. The session's connection cannot host that
/// reader: it would outlive the call and block every other statement of the scope. A read inside an open transaction
/// must see the transaction's own uncommitted writes, so it runs on the session's connection and is buffered.
/// </para>
/// </remarks>
internal sealed class PostgreSqlBlobStore(
    ISqlSession session,
    IUnitOfWork unitOfWork,
    ISqlDatabase database,
    ILogger<PostgreSqlBlobStore> logger,
    TimeProvider timeProvider) : IBlobStore, IBlobLifecycle {
    private const int Pending = (int)BlobLifecycleState.Pending;
    private const int Committed = (int)BlobLifecycleState.Committed;

    /// <inheritdoc />
    public async Task<BlobRef> SaveAsync(
        BlobUploadRequest request,
        Stream content,
        CancellationToken cancellationToken) {
        ValidateUploadRequest(request);
        ArgumentNullException.ThrowIfNull(content);

        // The bytea bind needs the exact length up front. A seekable source streams without buffering. A non-seekable
        // source streams without buffering too when the caller supplies a ContentLength hint (verified against the
        // actual bytes); otherwise it is buffered here only to learn the length. Every path reads through a
        // HintedLengthStream, which hashes the bytes as they pass. The caller's stream is never disposed: they own it.
        if (content.CanSeek)
            return await WriteAsync(request, content, content.Length - content.Position, cancellationToken)
                .ConfigureAwait(false);

        if (request.ContentLength is long hint) {
            ArgumentOutOfRangeException.ThrowIfNegative(hint, nameof(request));
            return await WriteAsync(request, content, hint, cancellationToken).ConfigureAwait(false);
        }

        var bufferedStream = new MemoryStream();
        await using (bufferedStream.ConfigureAwait(false)) {
            await content.CopyToAsync(bufferedStream, cancellationToken).ConfigureAwait(false);
            bufferedStream.Position = 0;
            return await WriteAsync(request, bufferedStream, bufferedStream.Length, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<BlobRef> WriteAsync(
        BlobUploadRequest request,
        Stream content,
        long size,
        CancellationToken cancellationToken) {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        // With no transaction open, the store begins a unit of work on the session for the three statements below, so
        // the metadata, the content and its hash land together or not at all. Inside the caller's transaction they
        // simply join it.
        var unit = session.CurrentTransaction is null
            ? await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false)
            : null;
        string blobId;
        try {
            blobId = await UpsertMetadataAsync(request, size, cancellationToken).ConfigureAwait(false);

            var counted = new HintedLengthStream(content, size, sha256);
            await UpsertContentStreamAsync(blobId, counted, cancellationToken).ConfigureAwait(false);
            await VerifyLengthAsync(counted, size, cancellationToken).ConfigureAwait(false);

            // Taken from the bytes just written, and recorded in the same transaction as them.
            var hash = Convert.ToHexStringLower(sha256.GetHashAndReset());
            await session.ExecuteAsync(
                    $"UPDATE {StoredBlob.Table} SET content_sha256 = {hash} WHERE id = {blobId}",
                    cancellationToken)
                .ConfigureAwait(false);

            if (unit is not null) await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (unit is not null) await unit.DisposeAsync().ConfigureAwait(false);
        }

        logger.LogInformation(
            "Blob stored: {BlobId} ({Container}/{Name}, {Size} bytes)",
            blobId,
            request.Container,
            request.Name,
            size);

        return new BlobRef { Value = blobId };
    }

    // The bytes written must be exactly the declared size: a short source, or a ContentLength hint below the real
    // length, would otherwise record a wrong size and hash.
    private static async Task VerifyLengthAsync(HintedLengthStream counted, long size, CancellationToken cancellationToken) {
        if (counted.BytesRead != size || await counted.HasUnreadInnerDataAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException(
                $"The actual content length did not match the expected {size} bytes (the declared " +
                $"{nameof(BlobUploadRequest)}.{nameof(BlobUploadRequest.ContentLength)} hint, or the remaining " +
                "length of a seekable stream).");
    }

    /// <inheritdoc />
    public async Task<BlobDownload?> OpenReadAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        ValidateBlobRef(blobRef);

        var metadata = await FindAsync(blobRef.Value, cancellationToken).ConfigureAwait(false);
        if (metadata is null) return null;

        // A read inside an open transaction must see the transaction's own uncommitted writes, and the session's
        // connection cannot host a reader that outlives this call, so the transactional path is buffered.
        if (session.CurrentTransaction is not null)
            return await OpenBufferedReadAsync(metadata, blobRef, cancellationToken).ConfigureAwait(false);

        // Streaming path: a connection of its own whose lifetime the returned BlobDownload owns, so the content flows
        // straight from the wire without materializing the blob in memory.
        var connection = await database.GetDataSource().OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        DbCommand? command = null;
        DbDataReader? reader = null;
        var transferred = false;
        try {
            command = CreateSelectContentCommand(connection, null, blobRef.Value);
            reader = await command
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;

            var content = reader.GetStream(0);
            var download = new BlobDownload(
                ToMetadata(metadata), content, new StreamingReadResources(connection, command, reader));
            transferred = true;

            return download;
        }
        finally {
            if (!transferred) {
                if (reader is not null) await reader.DisposeAsync().ConfigureAwait(false);
                if (command is not null) await command.DisposeAsync().ConfigureAwait(false);
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<BlobDownload?> OpenBufferedReadAsync(
        StoredBlob metadata,
        BlobRef blobRef,
        CancellationToken cancellationToken) {
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = CreateSelectContentCommand(connection, session.CurrentTransaction, blobRef.Value);
        await using (command.ConfigureAwait(false)) {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false)) {
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;

                var data = reader.GetFieldValue<byte[]>(0);
                return new BlobDownload(ToMetadata(metadata), new MemoryStream(data, false));
            }
        }
    }

    private static DbCommand CreateSelectContentCommand(DbConnection connection, DbTransaction? transaction, string blobId) {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT data FROM {BlobContentRowSqlMapper.TableName} WHERE blob_id = $1";
        var parameter = command.CreateParameter();
        parameter.Value = blobId;
        command.Parameters.Add(parameter);
        return command;
    }

    /// <summary>
    /// The resources behind a streaming read, disposed by <see cref="BlobDownload"/> after the content stream.
    /// Idempotent, so a double-disposed download stays safe.
    /// </summary>
    private sealed class StreamingReadResources(
        DbConnection connection,
        DbCommand command,
        DbDataReader reader) : IAsyncDisposable {
        private int _disposed;

        public async ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            await reader.DisposeAsync().ConfigureAwait(false);
            await command.DisposeAsync().ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<BlobMetadata?> GetMetadataAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        ValidateBlobRef(blobRef);

        var blob = await FindAsync(blobRef.Value, cancellationToken).ConfigureAwait(false);
        return blob is null ? null : ToMetadata(blob);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(BlobRef blobRef, CancellationToken cancellationToken) {
        ValidateBlobRef(blobRef);

        // The content row goes with it: blob_contents references stored_blobs with ON DELETE CASCADE.
        var deleted = await session
            .ExecuteAsync($"DELETE FROM {StoredBlob.Table} WHERE id = {blobRef.Value}", cancellationToken)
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

        // A bounded, set-based delete; the collector runs it on a scope of its own, so it commits independently of any
        // caller's transaction. The scan rides the partial index, and the outer predicate re-checks the pending state,
        // so a blob committed between the scan and the delete is left alone. Content rows go with the cascade.
        var deleted = await session.ExecuteAsync(
                $"""
                 DELETE FROM {StoredBlob.Table}
                 WHERE id IN (
                     SELECT id FROM {StoredBlob.Table}
                     WHERE state = {Pending} AND expires_at IS NOT NULL AND expires_at < {olderThanUtc}
                     ORDER BY expires_at
                     LIMIT {batchSize})
                   AND state = {Pending} AND expires_at IS NOT NULL AND expires_at < {olderThanUtc}
                 """,
                cancellationToken)
            .ConfigureAwait(false);

        if (deleted > 0) logger.LogInformation("Garbage collected {Count} expired pending blob(s).", deleted);
        return deleted;
    }

    // Inserts the metadata row, or updates the one stored under the same (container, name), and returns its id; the
    // hash is cleared until the content write records the new one. The upsert refuses to turn a committed blob back
    // into a pending one: application data already references it, and an expiry would make it collectable.
    private async Task<string> UpsertMetadataAsync(
        BlobUploadRequest request,
        long size,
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
                 VALUES ({newId}, {request.Container}, {request.Name}, {request.ContentType}, {size}, {createdAt},
                         {state}, {expiresAt}, {request.OwnerId}, NULL)
                 ON CONFLICT (container, name) DO UPDATE SET
                     content_type = EXCLUDED.content_type, size = EXCLUDED.size, created_at = EXCLUDED.created_at,
                     state = EXCLUDED.state, expires_at = EXCLUDED.expires_at, owner_id = EXCLUDED.owner_id,
                     content_sha256 = NULL
                 WHERE NOT (blob.state = {Committed} AND EXCLUDED.state = {Pending})
                 RETURNING id
                 """,
                cancellationToken)
            .ConfigureAwait(false);

        if (id is null)
            throw new InvalidOperationException(
                $"Blob {request.Container}/{request.Name} is committed; re-saving it as pending would make it " +
                "eligible for garbage collection.");

        logger.LogDebug("Stored the metadata of blob {BlobId} ({Container}/{Name})", id, request.Container, request.Name);
        return id;
    }

    private async Task UpsertContentStreamAsync(string blobId, Stream content, CancellationToken cancellationToken) {
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (connection is not NpgsqlConnection npgsql)
            throw new InvalidOperationException(
                $"The PostgreSQL blob store needs an Npgsql connection, but the SQL session runs on a " +
                $"{connection.GetType().Name}. Register the database with AddElarionPostgreSql.");

        var command = npgsql.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = (NpgsqlTransaction?)session.CurrentTransaction;
            command.CommandText =
                $"INSERT INTO {BlobContentRowSqlMapper.TableName} (blob_id, data) VALUES ($1, $2) " +
                "ON CONFLICT (blob_id) DO UPDATE SET data = EXCLUDED.data";
            command.Parameters.Add(new NpgsqlParameter { Value = blobId });
            command.Parameters.Add(new NpgsqlParameter { Value = content, NpgsqlDbType = NpgsqlDbType.Bytea });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<StoredBlob?> FindAsync(string id, CancellationToken cancellationToken) {
        return session.QueryFirstOrDefaultAsync<StoredBlob>($"{StoredBlob.Select} WHERE id = {id}", cancellationToken);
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

    private static void ValidateBlobRef(BlobRef blobRef) {
        ArgumentException.ThrowIfNullOrWhiteSpace(blobRef.Value, nameof(blobRef));
    }
}
