using System.Buffers;
using System.Data;
using System.Security.Cryptography;
using Elarion.Sql;
using Npgsql;
using NpgsqlTypes;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The statements on the content rows of <c>blob_contents</c> (ADR-0254): a write that cuts a stream of unknown length
/// into rows and hashes it on the way, the copy inside the server, the row queries the two read streams run, and the hash
/// of a staged upload's rows.
/// </summary>
internal static class BlobContentRows {
    /// <summary>The table, as the statements name it.</summary>
    public const string Table = BlobContentRowSqlMapper.TableName;

    /// <summary>
    /// Where the rows of a save that replaces content start until it takes the old rows' place: far below zero, so the
    /// new rows stand beside the old ones, which a source may still be reading, and no read finds them.
    /// </summary>
    public const long ReplacementOffset = long.MinValue / 2;

    // A value PostgreSQL stored compressed: only content from before ADR-0254 can be. Neither function reads the value.
    // Every cut of such a value decompresses it from its start, so it is cut once, to the part, and not into pieces.
    private const string IsCompressed = "pg_column_size(r.content) < octet_length(r.content)";

    /// <summary>The session's connection as an Npgsql one, opened when it is closed.</summary>
    /// <exception cref="InvalidOperationException">The session runs on another provider.</exception>
    public static async ValueTask<NpgsqlConnection> GetNpgsqlConnectionAsync(
        this ISqlStatementSession session,
        CancellationToken cancellationToken) {
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        return connection as NpgsqlConnection
               ?? throw new InvalidOperationException(
                   $"The PostgreSQL blob store needs an Npgsql connection, but the SQL session runs on a " +
                   $"{connection.GetType().Name}. Register the database with AddElarionPostgreSql.");
    }

    /// <summary>
    /// Runs a statement whose duration grows with the content it deletes or hands over, also by the cascade from a blob or
    /// a staged upload, in the transaction the session has open. It answers only when it is done, which for much content
    /// outlasts any timeout meant for a query, so it has none; the caller's token ends it.
    /// </summary>
    /// <returns>The number of rows the statement itself affected, without the cascade.</returns>
    public static async Task<int> ExecuteOnContentAsync(
        this ISqlSession session,
        SqlInterpolatedStringHandler sql,
        CancellationToken cancellationToken) {
        var statement = new SqlStatement(sql);
        var connection = await session.GetNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = statement.CreateCommand(connection);
        await using (command.ConfigureAwait(false)) {
            command.Transaction = session.CurrentTransaction;
            command.CommandTimeout = 0;
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Cuts <paramref name="content"/> into rows of at most <paramref name="rowSize"/> bytes and hands each to
    /// <paramref name="writeRow"/> with the number of bytes before it. One row is in memory at a time, in a pooled
    /// buffer; the source is never disposed.
    /// </summary>
    /// <param name="content">The source.</param>
    /// <param name="rowSize">The largest row.</param>
    /// <param name="limit">The number of bytes to stop at; a longer source is not read further.</param>
    /// <param name="writeRow">Writes one row; the memory is valid until its task completes.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The number of bytes handed out.</returns>
    public static async Task<long> CutAsync(
        Stream content,
        int rowSize,
        long limit,
        Func<long, ReadOnlyMemory<byte>, Task> writeRow,
        CancellationToken cancellationToken) {
        var buffer = ArrayPool<byte>.Shared.Rent(rowSize);
        try {
            long written = 0;
            while (written < limit) {
                var wanted = (int)Math.Min(rowSize, limit - written);
                var read = await content
                    .ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, false, cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;

                await writeRow(written, buffer.AsMemory(0, read)).ConfigureAwait(false);
                written += read;
                if (read < wanted) break;
            }

            return written;
        }
        finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Writes <paramref name="content"/> as rows of <paramref name="blobId"/> from <paramref name="startOffset"/> on,
    /// one <c>INSERT</c> per row, hashing the bytes as they pass, and returns how many were written.
    /// </summary>
    /// <param name="connection">The session's connection.</param>
    /// <param name="transaction">The transaction the rows join.</param>
    /// <param name="blobId">The blob the rows belong to.</param>
    /// <param name="startOffset">The offset of the first row: 0, or <see cref="ReplacementOffset"/>.</param>
    /// <param name="content">The source, read to its end.</param>
    /// <param name="expectedLength">
    /// The length the caller declared, or <see langword="null"/>. A source that is shorter or longer fails the write, so
    /// a declared length stays truthful; reading stops one byte past it, so a longer source is not read to its end.
    /// </param>
    /// <param name="rowSize">The largest row.</param>
    /// <param name="sha256">The hash the bytes are appended to.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="InvalidOperationException">The source did not have <paramref name="expectedLength"/> bytes.</exception>
    public static async Task<long> WriteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string blobId,
        long startOffset,
        Stream content,
        long? expectedLength,
        int rowSize,
        IncrementalHash sha256,
        CancellationToken cancellationToken) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = $"INSERT INTO {Table} (blob_id, byte_offset, content) VALUES ($1, $2, $3)";
            var offset = new NpgsqlParameter<long>();
            var data = new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea };
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = blobId });
            command.Parameters.Add(offset);
            command.Parameters.Add(data);

            var rows = 0;
            var limit = expectedLength is long declared and < long.MaxValue ? declared + 1 : long.MaxValue;
            var written = await CutAsync(
                    content,
                    rowSize,
                    limit,
                    async (position, row) => {
                        if (position + row.Length > expectedLength) throw LengthMismatch(expectedLength.Value);

                        sha256.AppendData(row.Span);
                        offset.TypedValue = startOffset + position;
                        data.TypedValue = row;
                        // A blob of one row is one statement; from the second row on, the INSERT is prepared once and
                        // only bound and executed per row.
                        if (++rows == 2) await command.PrepareAsync(cancellationToken).ConfigureAwait(false);
                        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (expectedLength is long expected && written != expected) throw LengthMismatch(expected);
            return written;
        }
    }

    private static InvalidOperationException LengthMismatch(long expected) {
        return new InvalidOperationException(
            $"The actual content length did not match the expected {expected} bytes (the declared " +
            $"{nameof(BlobUploadRequest)}.{nameof(BlobUploadRequest.ContentLength)} hint).");
    }

    /// <summary>
    /// Duplicates the rows of <paramref name="sourceId"/> for <paramref name="targetId"/>, which has a metadata row and no
    /// content, and gives it the source's content type, size and hash. One statement, so all of it comes from one version
    /// of the source, also while another transaction saves that anew. The server copies one row after another; a row
    /// longer than <paramref name="rowSize"/>, content from before ADR-0254 or of a larger setting, is cut on the way
    /// unless PostgreSQL stored it compressed.
    /// </summary>
    public static async Task CopyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sourceId,
        string targetId,
        int rowSize,
        CancellationToken cancellationToken) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            // It answers when the last row is written, which for a large blob outlasts any timeout meant for a query; the
            // caller's token ends it.
            command.CommandTimeout = 0;
            command.CommandText =
                $"""
                 WITH source AS (
                     SELECT content_type, size, content_sha256 FROM {StoredBlobSqlMapper.TableName} WHERE id = $1),
                 copied AS (
                     INSERT INTO {Table} (blob_id, byte_offset, content)
                     SELECT $2, r.byte_offset + piece,
                            CASE WHEN octet_length(r.content) <= r.length THEN r.content
                                 ELSE substring(r.content FROM piece + 1 FOR r.length) END
                     FROM (
                         SELECT r.byte_offset, r.content,
                                CASE WHEN {IsCompressed} THEN octet_length(r.content) ELSE $3 END AS length
                         FROM {Table} AS r WHERE r.blob_id = $1
                         ORDER BY r.byte_offset
                     ) AS r
                     CROSS JOIN LATERAL generate_series(0, octet_length(r.content) - 1, r.length) AS piece)
                 UPDATE {StoredBlobSqlMapper.TableName} AS target
                 SET content_type = source.content_type, size = source.size, content_sha256 = source.content_sha256
                 FROM source WHERE target.id = $2
                 """;
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = sourceId });
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = targetId });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = rowSize });
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                // Unreachable while the caller's lock on the source holds.
                throw new InvalidOperationException($"Blob {sourceId} was deleted while it was copied.");
        }
    }

    /// <summary>
    /// Reads the rows staged upload <paramref name="uploadId"/> holds in one statement on <paramref name="connection"/>
    /// and returns their total length and SHA-256, checking that each row starts where the one before it ended. The
    /// reader closes before the call returns, so it may run on the session's connection.
    /// </summary>
    public static async Task<(long Length, string Sha256)> HashUploadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string uploadId,
        CancellationToken cancellationToken) {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try {
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false)) {
                command.Transaction = transaction;
                command.CommandText =
                    $"SELECT byte_offset, content FROM {Table} WHERE upload_id = $1 ORDER BY byte_offset";
                command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = uploadId });
                var reader = await command
                    .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    long length = 0;
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                        if (reader.GetInt64(0) != length)
                            throw new InvalidOperationException(
                                $"The content rows of staged upload {uploadId} are not contiguous at byte {length}.");

                        var row = await reader.GetStreamAsync(1, cancellationToken).ConfigureAwait(false);
                        await using (row.ConfigureAwait(false)) {
                            int read;
                            while ((read = await row.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0) {
                                sha256.AppendData(buffer, 0, read);
                                length += read;
                            }
                        }
                    }

                    return (length, Convert.ToHexStringLower(sha256.GetHashAndReset()));
                }
            }
        }
        finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The statement of a streaming read on a connection of its own: the bytes from <paramref name="start"/> to
    /// <paramref name="end"/> as pieces in offset order, and no byte beside them. A row of at most
    /// <paramref name="pieceSize"/> bytes is one piece; a longer one, content from before ADR-0254 or of a larger row
    /// size, is cut into several. The server cuts the first and the last piece to the part, and reads of a row only the
    /// TOAST chunks that hold what it sends. It returns no row unless the blob still
    /// has the size and hash of <paramref name="blob"/>, the metadata the download carries, so a blob saved again between
    /// the metadata read and this statement is noticed instead of served under the old metadata.
    /// </summary>
    public static NpgsqlCommand CreateRangeCommand(
        NpgsqlConnection connection,
        StoredBlob blob,
        int pieceSize,
        long start,
        long end) {
        var command = connection.CreateCommand();
        // The first row is the one that holds `start`: the greatest offset at or below it, found on the index.
        var from = start == 0
            ? ""
            : $" AND c.byte_offset >= (SELECT max(byte_offset) FROM {Table} WHERE blob_id = $1 AND byte_offset <= $4)";
        // The pieces are laid out and ordered on the row headers alone; the outer query cuts one value per row it sends.
        command.CommandText =
            $"""
             SELECT p.byte_offset + p.first, substring(p.content FROM p.first + 1 FOR p.past - p.first)
             FROM (
                 SELECT r.byte_offset, r.content,
                        greatest(piece, $4 - r.byte_offset)::int AS first,
                        least(piece + r.length, $5 - r.byte_offset)::int AS past
                 FROM (
                     SELECT r.byte_offset, r.content,
                            CASE WHEN {IsCompressed} THEN octet_length(r.content) ELSE $6 END AS length
                     FROM (
                         SELECT c.byte_offset, c.content FROM {Table} AS c
                         JOIN {StoredBlobSqlMapper.TableName} AS b ON b.id = c.blob_id
                         WHERE c.blob_id = $1 AND b.size = $2 AND b.content_sha256 IS NOT DISTINCT FROM $3
                           AND c.byte_offset < $5{from}
                     ) AS r
                 ) AS r
                 CROSS JOIN LATERAL generate_series(0, octet_length(r.content) - 1, r.length) AS piece
                 WHERE r.byte_offset + piece < $5 AND r.byte_offset + piece + r.length > $4
                 ORDER BY r.byte_offset, piece
             ) AS p
             """;
        AddGuard(command, blob);
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = start });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = end });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = pieceSize });
        return command;
    }

    /// <summary>
    /// The statement a session read runs per piece: at most <paramref name="pieceSize"/> bytes of <paramref name="blob"/>
    /// from byte <c>$4</c> to the end of the row that holds it, or to <paramref name="end"/>, under the same metadata
    /// guard as <see cref="CreateRangeCommand"/>.
    /// </summary>
    public static Func<NpgsqlConnection, NpgsqlTransaction?, long, NpgsqlCommand> BlobPieceAt(
        StoredBlob blob,
        int pieceSize,
        long end) {
        return (connection, transaction, position) => {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = PieceOf(
                $"""
                 SELECT c.byte_offset, c.content FROM {Table} AS c
                 JOIN {StoredBlobSqlMapper.TableName} AS b ON b.id = c.blob_id
                 WHERE c.blob_id = $1 AND b.size = $2 AND b.content_sha256 IS NOT DISTINCT FROM $3
                   AND c.byte_offset <= $4
                 ORDER BY c.byte_offset DESC LIMIT 1
                 """,
                "$4",
                "$5",
                "$6");
            AddGuard(command, blob);
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = position });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = pieceSize });
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = end });
            return command;
        };
    }

    /// <summary>
    /// The statement a session read of a staged upload's rows runs per piece: at most <paramref name="pieceSize"/> bytes
    /// from byte <c>$2</c> on, up to <paramref name="end"/>.
    /// </summary>
    public static Func<NpgsqlConnection, NpgsqlTransaction?, long, NpgsqlCommand> UploadPieceAt(
        string uploadId,
        int pieceSize,
        long end) {
        return (connection, transaction, position) => {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = PieceOf(
                $"""
                 SELECT byte_offset, content FROM {Table}
                 WHERE upload_id = $1 AND byte_offset <= $2
                 ORDER BY byte_offset DESC LIMIT 1
                 """,
                "$2",
                "$3",
                "$4");
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = uploadId });
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = position });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = pieceSize });
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = end });
            return command;
        };
    }

    // The bytes of the one row `row` selects from `position` on: a piece, or all of a compressed value, and in both cases
    // nothing past `end`. No row when the row ends before the position.
    private static string PieceOf(string row, string position, string pieceSize, string end) {
        return $"""
                SELECT substring(r.content FROM ({position} - r.byte_offset)::int + 1
                                 FOR least(CASE WHEN {IsCompressed} THEN octet_length(r.content) ELSE {pieceSize} END,
                                           {end} - {position})::int)
                FROM ({row}) AS r
                WHERE r.byte_offset + octet_length(r.content) > {position}
                """;
    }

    private static void AddGuard(NpgsqlCommand command, StoredBlob blob) {
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = blob.Id });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = blob.Size });
        command.Parameters.Add(new NpgsqlParameter {
            Value = (object?)blob.ContentSha256 ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text
        });
    }

    /// <summary>The failure of a read whose rows no longer match the metadata it started with.</summary>
    public static IOException Changed(string owner, long position) {
        return new IOException(
            $"The content of {owner} changed or was deleted while it was read (at byte {position}); open it again.");
    }
}
