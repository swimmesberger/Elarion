using System.Buffers;
using System.Data;
using Elarion.Sql;
using Npgsql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// A forward-only read of the content bytes from <paramref name="start"/> to <paramref name="end"/>: what the two ways to
/// read content rows share.
/// </summary>
internal abstract class ContentReadStream(long start, long end) : Stream {
    /// <summary>The next byte to hand out, counted from the start of the content.</summary>
    protected long NextByte { get; set; } = start;

    /// <summary>The position after the last byte to hand out, counted from the start of the content.</summary>
    protected long End { get; } = end;

    private long Start { get; } = start;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => End - Start;

    public override long Position {
        get => NextByte - Start;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) {
        ValidateBufferArguments(buffer, offset, count);
        // A synchronous read has no token to pass on. With async false every call completes synchronously, so waiting for
        // the task blocks no thread on another.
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

    /// <summary>One body for both: with <paramref name="async"/> false it calls only synchronous database methods.</summary>
    protected abstract ValueTask<int> ReadCoreAsync(Memory<byte> buffer, bool async, CancellationToken cancellationToken);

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
}

/// <summary>
/// A blob's content read from the pieces one statement on a connection of its own returns (ADR-0254): each piece streams
/// from the wire in <see cref="CommandBehavior.SequentialAccess"/>, so neither this process nor the database server holds
/// more than about one of it. The reader, its command and its connection belong to the <see cref="BlobDownload"/>, which
/// disposes them after this stream.
/// </summary>
/// <remarks>
/// <para>
/// The opener has read the first row already, to learn whether the statement's guard let any through. The stream checks
/// the pieces as it goes: the first starts at or before the first byte asked for, each next one where the one before it
/// ended, and together they reach the last byte asked for. A gap, or fewer bytes than the metadata states, fails the read
/// with an <see cref="IOException"/> instead of ending it early.
/// </para>
/// <para>
/// Closed before its end, it cancels the statement first: Npgsql reads a result to its end before it gives the connection
/// back, so a download given up early would otherwise fetch the rest of the blob.
/// </para>
/// </remarks>
internal sealed class RowReaderContentStream(
    NpgsqlCommand command,
    NpgsqlDataReader reader,
    string blobId,
    long start,
    long end) : ContentReadStream(start, end) {
    private bool _first = true;
    private Stream? _piece;
    private long _piecePosition;
    private bool _finished;
    private bool _closed;
    private byte[]? _skip;

    protected override async ValueTask<int> ReadCoreAsync(
        Memory<byte> buffer,
        bool async,
        CancellationToken cancellationToken) {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (buffer.IsEmpty || _finished) return 0;

        while (true) {
            if (NextByte >= End) {
                await FinishAsync(async, cancellationToken).ConfigureAwait(false);
                return 0;
            }

            if (_piece is null) await NextPieceAsync(async, cancellationToken).ConfigureAwait(false);

            // Bytes of the first piece before the range: the server sends whole pieces.
            while (_piecePosition < NextByte) {
                _skip ??= new byte[8192];
                var toSkip = (int)Math.Min(_skip.Length, NextByte - _piecePosition);
                var skipped = async
                    ? await _piece!.ReadAsync(_skip.AsMemory(0, toSkip), cancellationToken).ConfigureAwait(false)
                    : _piece!.Read(_skip, 0, toSkip);
                if (skipped == 0) break;

                _piecePosition += skipped;
            }

            var wanted = (int)Math.Min(buffer.Length, End - NextByte);
            var read = _piecePosition < NextByte
                ? 0
                : async
                    ? await _piece!.ReadAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false)
                    : _piece!.Read(buffer.Span[..wanted]);
            if (read == 0) {
                await DisposePieceAsync(async).ConfigureAwait(false);
                continue;
            }

            NextByte += read;
            _piecePosition += read;
            return read;
        }
    }

    private async ValueTask NextPieceAsync(bool async, CancellationToken cancellationToken) {
        if (!_first && !(async ? await reader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read()))
            throw BlobContentRows.Changed($"blob {blobId}", NextByte);

        var offset = reader.GetInt64(0);
        // The first piece holds the first byte asked for; every next one starts where the one before it ended.
        if (_first ? offset > NextByte : offset != _piecePosition)
            throw BlobContentRows.Changed($"blob {blobId}", NextByte);

        _first = false;
        _piecePosition = offset;
        _piece = async ? await reader.GetStreamAsync(1, cancellationToken).ConfigureAwait(false) : reader.GetStream(1);
    }

    private async ValueTask FinishAsync(bool async, CancellationToken cancellationToken) {
        _finished = true;
        await DisposePieceAsync(async).ConfigureAwait(false);
        // The statement ends at the last piece the range needs; a further one overlaps the ones read.
        var more = async ? await reader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read();
        if (more) throw BlobContentRows.Changed($"blob {blobId}", NextByte);
    }

    private async ValueTask DisposePieceAsync(bool async) {
        if (_piece is null) return;

        var piece = _piece;
        _piece = null;
        if (async) await piece.DisposeAsync().ConfigureAwait(false);
        else piece.Dispose();
    }

    // As an unbuffered query of the SQL session does: a failing cancel only costs the read it would have saved, so it
    // never replaces the exception that ended the read. In an ambient transaction, which the connection joined, a
    // cancelled statement would abort that transaction, so the rest is read there.
    private void CancelUnlessRead() {
        if (_closed) return;

        _closed = true;
        if (NextByte >= End || System.Transactions.Transaction.Current is not null) return;

        try {
            command.Cancel();
        }
        catch {
            // Disposing the reader reads the rest of the result instead.
        }
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            CancelUnlessRead();
            _piece?.Dispose();
        }

        _piece = null;
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync() {
        CancelUnlessRead();
        await DisposePieceAsync(true).ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Content read one piece per statement on the scope's SQL session (ADR-0254): what a read inside an open transaction
/// uses, since only the session's connection sees the transaction's own writes, and a reader left open on it would
/// block every other statement of the scope. Between two pieces the connection is free, so the caller may run other
/// statements while it reads, and the read goes on after the transaction ends; then each piece is read as committed.
/// </summary>
/// <remarks>
/// Every piece is fetched by the position of the next byte, under the guard the fetch statement carries, so a row that no
/// longer exists or no longer holds that byte fails the read with an <see cref="IOException"/>. One piece is in memory at
/// a time, in a pooled buffer.
/// </remarks>
internal sealed class SessionContentStream(
    ISqlStatementSession session,
    Func<NpgsqlConnection, NpgsqlTransaction?, long, NpgsqlCommand> pieceAt,
    string owner,
    long start,
    long end) : ContentReadStream(start, end) {
    private byte[]? _buffer;
    private int _bufferIndex;
    private int _bufferLength;
    private bool _closed;

    protected override async ValueTask<int> ReadCoreAsync(
        Memory<byte> buffer,
        bool async,
        CancellationToken cancellationToken) {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (buffer.IsEmpty || NextByte >= End) return 0;

        if (_bufferIndex >= _bufferLength) await FetchAsync(async, cancellationToken).ConfigureAwait(false);

        var count = (int)Math.Min(Math.Min(buffer.Length, _bufferLength - _bufferIndex), End - NextByte);
        _buffer!.AsSpan(_bufferIndex, count).CopyTo(buffer.Span);
        _bufferIndex += count;
        NextByte += count;
        return count;
    }

    private async ValueTask FetchAsync(bool async, CancellationToken cancellationToken) {
        // The session opens its connection asynchronously only; inside the scope's transaction it is open, and the call
        // completes at once.
        var connection = async
            ? await session.GetNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false)
            : session.GetNpgsqlConnectionAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        var command = pieceAt(connection, (NpgsqlTransaction?)session.CurrentTransaction, NextByte);
        await using (command.ConfigureAwait(false)) {
            const CommandBehavior behavior = CommandBehavior.SequentialAccess | CommandBehavior.SingleRow;
            var reader = async
                ? await command.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false)
                : command.ExecuteReader(behavior);
            await using (reader.ConfigureAwait(false)) {
                var found = async ? await reader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read();
                if (!found) throw BlobContentRows.Changed(owner, NextByte);

                var piece = async
                    ? await reader.GetStreamAsync(0, cancellationToken).ConfigureAwait(false)
                    : reader.GetStream(0);
                await using (piece.ConfigureAwait(false)) {
                    var length = checked((int)piece.Length);
                    _bufferIndex = _bufferLength = 0;
                    if (_buffer is null || _buffer.Length < length) {
                        if (_buffer is not null) ArrayPool<byte>.Shared.Return(_buffer);
                        _buffer = null;
                        _buffer = ArrayPool<byte>.Shared.Rent(length);
                    }

                    if (async)
                        await piece.ReadExactlyAsync(_buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                    else piece.ReadExactly(_buffer, 0, length);
                    _bufferLength = length;
                }
            }
        }
    }

    protected override void Dispose(bool disposing) {
        _closed = true;
        if (_buffer is not null) ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = null;
        base.Dispose(disposing);
    }
}
