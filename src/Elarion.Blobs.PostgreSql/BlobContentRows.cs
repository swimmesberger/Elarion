using System.Buffers;
using System.Data;
using System.Security.Cryptography;
using Elarion.Sql;
using Npgsql;
using NpgsqlTypes;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The statements on the content rows of <c>blob_contents</c> (ADR-0250): a write that cuts a stream of unknown length
/// into rows and hashes it on the way, the row queries the two read streams run, and the hash of a blob's rows.
/// </summary>
internal static class BlobContentRows {
    /// <summary>The table, as the statements name it.</summary>
    public const string Table = BlobContentRowSqlMapper.TableName;

    /// <summary>
    /// Writes <paramref name="content"/> as the rows of <paramref name="blobId"/> from offset 0, one row of at most
    /// <paramref name="rowSize"/> bytes per <c>INSERT</c>, hashing the bytes as they pass, and returns how many were
    /// written. One row is in memory at a time; the source is read to its end and never disposed.
    /// </summary>
    /// <param name="connection">The session's connection.</param>
    /// <param name="transaction">The transaction the rows join.</param>
    /// <param name="blobId">The blob the rows belong to; it has no rows yet.</param>
    /// <param name="content">The source.</param>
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
        Stream content,
        long? expectedLength,
        int rowSize,
        IncrementalHash sha256,
        CancellationToken cancellationToken) {
        var buffer = ArrayPool<byte>.Shared.Rent(rowSize);
        try {
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false)) {
                command.Transaction = transaction;
                command.CommandText = $"INSERT INTO {Table} (blob_id, byte_offset, data) VALUES ($1, $2, $3)";
                var offset = new NpgsqlParameter<long>();
                var data = new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea };
                command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = blobId });
                command.Parameters.Add(offset);
                command.Parameters.Add(data);

                long written = 0;
                var rows = 0;
                while (true) {
                    var wanted = expectedLength is long declared ? (int)Math.Min(rowSize, declared - written + 1) : rowSize;
                    var read = await content
                        .ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, false, cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0) break;
                    if (written + read > expectedLength) throw LengthMismatch(expectedLength.Value);

                    sha256.AppendData(buffer, 0, read);
                    offset.TypedValue = written;
                    data.TypedValue = buffer.AsMemory(0, read);
                    // A blob of one row is one statement; from the second row on, the INSERT is prepared once and
                    // only bound and executed per row.
                    if (++rows == 2) await command.PrepareAsync(cancellationToken).ConfigureAwait(false);
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    written += read;

                    if (read < wanted) break;
                }

                if (expectedLength is long expected && written != expected) throw LengthMismatch(expected);
                return written;
            }
        }
        finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static InvalidOperationException LengthMismatch(long expected) {
        return new InvalidOperationException(
            $"The actual content length did not match the expected {expected} bytes (the declared " +
            $"{nameof(BlobUploadRequest)}.{nameof(BlobUploadRequest.ContentLength)} hint).");
    }

    /// <summary>
    /// Reads the rows of <paramref name="blobId"/> in one statement on <paramref name="connection"/> and returns their
    /// total length and SHA-256, checking that each row starts where the one before it ended. The reader closes before
    /// the call returns, so it may run on the session's connection.
    /// </summary>
    public static async Task<(long Length, string Sha256)> HashAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string blobId,
        CancellationToken cancellationToken) {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try {
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false)) {
                command.Transaction = transaction;
                command.CommandText = $"SELECT byte_offset, data FROM {Table} WHERE blob_id = $1 ORDER BY byte_offset";
                command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = blobId });
                var reader = await command
                    .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    long length = 0;
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                        if (reader.GetInt64(0) != length)
                            throw new InvalidOperationException(
                                $"The content rows of blob {blobId} are not contiguous at byte {length}.");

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
    /// The statement of a streaming read on a connection of its own: the rows of the bytes from
    /// <paramref name="start"/> to <paramref name="end"/>, in offset order, from the row that holds
    /// <paramref name="start"/> on. It returns no row unless the blob still has <paramref name="size"/> and
    /// <paramref name="sha256"/>, the metadata the download carries, so a blob saved again between the metadata read and
    /// this statement is noticed instead of served under the old metadata.
    /// </summary>
    public static NpgsqlCommand CreateRangeCommand(
        NpgsqlConnection connection,
        string blobId,
        long size,
        string? sha256,
        long start,
        long end) {
        var command = connection.CreateCommand();
        // The first row is the one that holds `start`: the greatest offset at or below it, found on the index.
        var from = start == 0
            ? ""
            : $" AND c.byte_offset >= (SELECT max(byte_offset) FROM {Table} WHERE blob_id = $1 AND byte_offset <= $4)";
        command.CommandText =
            $"""
             SELECT c.byte_offset, c.data FROM {Table} AS c
             JOIN {StoredBlobSqlMapper.TableName} AS b ON b.id = c.blob_id
             WHERE c.blob_id = $1 AND b.size = $2 AND b.content_sha256 IS NOT DISTINCT FROM $3
               AND c.byte_offset < $5{from}
             ORDER BY c.byte_offset
             """;
        AddGuard(command, blobId, size, sha256);
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = start });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = end });
        return command;
    }

    /// <summary>
    /// The statement a session read runs per row: the row of <paramref name="blobId"/> that holds byte
    /// <c>$4</c>, under the same metadata guard as <see cref="CreateRangeCommand"/>.
    /// </summary>
    public static Func<NpgsqlConnection, NpgsqlTransaction?, long, NpgsqlCommand> BlobRowAt(
        string blobId,
        long size,
        string? sha256) {
        return (connection, transaction, position) => {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                $"""
                 SELECT c.byte_offset, octet_length(c.data), c.data FROM {Table} AS c
                 JOIN {StoredBlobSqlMapper.TableName} AS b ON b.id = c.blob_id
                 WHERE c.blob_id = $1 AND b.size = $2 AND b.content_sha256 IS NOT DISTINCT FROM $3
                   AND c.byte_offset <= $4
                 ORDER BY c.byte_offset DESC LIMIT 1
                 """;
            AddGuard(command, blobId, size, sha256);
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = position });
            return command;
        };
    }

    /// <summary>The statement a session read of a staged upload's rows runs per row: the row that holds byte <c>$2</c>.</summary>
    public static Func<NpgsqlConnection, NpgsqlTransaction?, long, NpgsqlCommand> UploadRowAt(string uploadId) {
        return (connection, transaction, position) => {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                $"""
                 SELECT byte_offset, octet_length(data), data FROM {Table}
                 WHERE upload_id = $1 AND byte_offset <= $2
                 ORDER BY byte_offset DESC LIMIT 1
                 """;
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = uploadId });
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = position });
            return command;
        };
    }

    private static void AddGuard(NpgsqlCommand command, string blobId, long size, string? sha256) {
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = blobId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = size });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)sha256 ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
    }

    /// <summary>The failure of a read whose rows no longer match the metadata it started with.</summary>
    public static IOException Changed(string owner, long position) {
        return new IOException(
            $"The content of {owner} changed or was deleted while it was read (at byte {position}); open it again.");
    }
}

/// <summary>
/// A blob's content read from the rows one statement on a connection of its own returns (ADR-0250): each row's
/// <c>data</c> streams from the wire in <see cref="CommandBehavior.SequentialAccess"/>, so neither this process nor the
/// database server holds more than about one row of it. The reader, its command and its connection belong to the
/// <see cref="BlobDownload"/>, which disposes them after this stream.
/// </summary>
/// <remarks>
/// It checks the rows as it goes: the first starts at or before the first byte asked for, each next one where the one
/// before it ended, and together they reach the last byte asked for. A gap, or fewer bytes than the metadata states,
/// fails the read with an <see cref="IOException"/> instead of ending it early. The opener may have read the first row
/// already, to learn whether the statement's guard let any row through (<c>positioned</c>).
/// </remarks>
internal sealed class RowReaderContentStream(
    NpgsqlDataReader reader,
    string blobId,
    long start,
    long end,
    bool positioned) : Stream {
    private bool _positioned = positioned;
    private Stream? _row;
    private readonly long _start = start;
    private long _position = start;
    private long _rowPosition;
    private bool _first = true;
    private bool _finished;
    private byte[]? _skip;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => end - _start;

    public override long Position {
        get => _position - _start;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) {
        ValidateBufferArguments(buffer, offset, count);
        return ReadCoreAsync(buffer.AsMemory(offset, count), false, CancellationToken.None).AsTask().GetAwaiter()
            .GetResult();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
        return ReadCoreAsync(buffer, true, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
        ValidateBufferArguments(buffer, offset, count);
        return ReadCoreAsync(buffer.AsMemory(offset, count), true, cancellationToken).AsTask();
    }

    // One body for both: with async false every call it makes completes synchronously.
    private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, bool async, CancellationToken cancellationToken) {
        if (buffer.IsEmpty || _finished) return 0;

        while (true) {
            if (_position >= end) {
                await FinishAsync(async, cancellationToken).ConfigureAwait(false);
                return 0;
            }

            if (_row is null) await NextRowAsync(async, cancellationToken).ConfigureAwait(false);

            // Bytes of the first row before the range: the server sends whole rows.
            while (_rowPosition < _position) {
                _skip ??= new byte[8192];
                var toSkip = (int)Math.Min(_skip.Length, _position - _rowPosition);
                var skipped = async
                    ? await _row!.ReadAsync(_skip.AsMemory(0, toSkip), cancellationToken).ConfigureAwait(false)
                    : _row!.Read(_skip, 0, toSkip);
                if (skipped == 0) break;

                _rowPosition += skipped;
            }

            var wanted = (int)Math.Min(buffer.Length, end - _position);
            var read = _rowPosition < _position
                ? 0
                : async
                    ? await _row!.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false)
                    : _row!.Read(buffer.Span[..wanted]);
            if (read == 0) {
                await DisposeRowAsync(async).ConfigureAwait(false);
                continue;
            }

            _position += read;
            _rowPosition += read;
            return read;
        }
    }

    private async ValueTask NextRowAsync(bool async, CancellationToken cancellationToken) {
        var more = _positioned || (async ? await reader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read());
        _positioned = false;
        if (!more) throw BlobContentRows.Changed($"blob {blobId}", _position);

        var offset = reader.GetInt64(0);
        // The first row holds the first byte asked for; every next one starts where the one before it ended.
        if (_first ? offset > _position : offset != _rowPosition)
            throw BlobContentRows.Changed($"blob {blobId}", _position);

        _first = false;
        _rowPosition = offset;
        _row = async ? await reader.GetStreamAsync(1, cancellationToken).ConfigureAwait(false) : reader.GetStream(1);
    }

    private async ValueTask FinishAsync(bool async, CancellationToken cancellationToken) {
        if (_finished) return;

        _finished = true;
        await DisposeRowAsync(async).ConfigureAwait(false);
        // The statement ends at the last row the range needs; a further row overlaps the ones read.
        var more = async ? await reader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read();
        if (more) throw BlobContentRows.Changed($"blob {blobId}", _position);
    }

    private async ValueTask DisposeRowAsync(bool async) {
        if (_row is null) return;

        if (async) await _row.DisposeAsync().ConfigureAwait(false);
        else _row.Dispose();
        _row = null;
    }

    public override void Flush() {
    }

    public override long Seek(long offset, SeekOrigin origin) {
        throw new NotSupportedException();
    }

    public override void SetLength(long value) {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) {
        throw new NotSupportedException();
    }

    protected override void Dispose(bool disposing) {
        if (disposing) _row?.Dispose();
        _row = null;
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync() {
        await DisposeRowAsync(true).ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Content read one row per statement on the scope's SQL session (ADR-0250): what a read inside an open transaction
/// uses, since only the session's connection sees the transaction's own writes, and a reader left open on it would
/// block every other statement of the scope. Between two rows the connection is free, so the caller may run other
/// statements while it reads, and the read goes on after the transaction ends; then each row is read as committed.
/// </summary>
/// <remarks>
/// Every row is fetched by the position of the next byte, under the guard the fetch statement carries, so a row that no
/// longer exists or no longer holds that byte fails the read with an <see cref="IOException"/>. One row is in memory at
/// a time, in a pooled buffer; a row stored before ADR-0250 holds a whole blob and is read whole, as before.
/// </remarks>
internal sealed class SessionContentStream(
    ISqlStatementSession session,
    Func<NpgsqlConnection, NpgsqlTransaction?, long, NpgsqlCommand> rowAt,
    string owner,
    long start,
    long end) : Stream {
    private byte[]? _buffer;
    private long _bufferOffset;
    private int _bufferLength;
    private readonly long _start = start;
    private long _position = start;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => end - _start;

    public override long Position {
        get => _position - _start;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) {
        ValidateBufferArguments(buffer, offset, count);
        return ReadCoreAsync(buffer.AsMemory(offset, count), false, CancellationToken.None).AsTask().GetAwaiter()
            .GetResult();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
        return ReadCoreAsync(buffer, true, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
        ValidateBufferArguments(buffer, offset, count);
        return ReadCoreAsync(buffer.AsMemory(offset, count), true, cancellationToken).AsTask();
    }

    private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, bool async, CancellationToken cancellationToken) {
        if (buffer.IsEmpty || _position >= end) return 0;

        if (_buffer is null || _position >= _bufferOffset + _bufferLength)
            await FetchAsync(async, cancellationToken).ConfigureAwait(false);

        var index = (int)(_position - _bufferOffset);
        var count = (int)Math.Min(Math.Min(buffer.Length, _bufferLength - index), end - _position);
        _buffer!.AsSpan(index, count).CopyTo(buffer.Span);
        _position += count;
        return count;
    }

    private async ValueTask FetchAsync(bool async, CancellationToken cancellationToken) {
        var connection = (NpgsqlConnection)(async
            ? await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false)
            : session.GetConnectionAsync(cancellationToken).AsTask().GetAwaiter().GetResult());
        var command = rowAt(connection, (NpgsqlTransaction?)session.CurrentTransaction, _position);
        await using (command.ConfigureAwait(false)) {
            const CommandBehavior behavior = CommandBehavior.SequentialAccess | CommandBehavior.SingleRow;
            var reader = async
                ? await command.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false)
                : command.ExecuteReader(behavior);
            await using (reader.ConfigureAwait(false)) {
                var found = async ? await reader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read();
                if (!found) throw BlobContentRows.Changed(owner, _position);

                var offset = reader.GetInt64(0);
                var length = reader.GetInt32(1);
                if (offset > _position || offset + length <= _position) throw BlobContentRows.Changed(owner, _position);

                if (_buffer is null || _buffer.Length < length) {
                    if (_buffer is not null) ArrayPool<byte>.Shared.Return(_buffer);
                    _buffer = null;
                    _buffer = ArrayPool<byte>.Shared.Rent(length);
                }

                var row = async ? await reader.GetStreamAsync(2, cancellationToken).ConfigureAwait(false) : reader.GetStream(2);
                await using (row.ConfigureAwait(false)) {
                    if (async) await row.ReadExactlyAsync(_buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                    else row.ReadExactly(_buffer, 0, length);
                }

                _bufferOffset = offset;
                _bufferLength = length;
            }
        }
    }

    public override void Flush() {
    }

    public override long Seek(long offset, SeekOrigin origin) {
        throw new NotSupportedException();
    }

    public override void SetLength(long value) {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) {
        throw new NotSupportedException();
    }

    protected override void Dispose(bool disposing) {
        if (_buffer is not null) ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = null;
        base.Dispose(disposing);
    }
}
