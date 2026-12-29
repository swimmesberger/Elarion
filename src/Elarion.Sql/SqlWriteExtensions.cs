using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Elarion.Sql;

/// <summary>
/// Internal write plumbing (ADR-0058): full-row inserts from the generated <c>InsertCommandText</c> + typed
/// <c>BindInsertParameters</c>, behind the single public surface (<see cref="SqlSessionExtensions"/>), which passes
/// the session's ambient transaction through. <c>InsertManyAsync</c> sends the rows in chunks, each one statement over
/// arrays or one batch of inserts (ADR-0179), not bulk COPY — the fastest load is <c>CopyInAsync</c> on the session
/// (binary COPY, ADR-0174). Not public: the per-call <see cref="DbTransaction"/> parameter is exactly the
/// forget-to-thread-it footgun the session surface exists to remove.
/// </summary>
internal static class SqlWriteExtensions {
    /// <summary>The rows of one statement over arrays: few enough that its arrays stay small, many enough to amortize it.</summary>
    internal const int ArrayChunkRows = 5_000;

    /// <summary>The inserts of one batch: the number EF Core's PostgreSQL provider sends in one batch.</summary>
    internal const int BatchChunkRows = 1_000;

    /// <summary>
    /// Inserts one row via the generated full-row INSERT and returns the row as stored: read back with
    /// <c>RETURNING</c> when the record has a <see cref="SqlGeneratedAttribute">[SqlGenerated]</see> column, else
    /// the row that was given.
    /// </summary>
    public static async Task<T> InsertAsync<T>(
        this DbConnection connection, T row, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default, SqlTenantStamp? tenant = null, ISqlStatementSession? session = null)
        where T : ISqlRecord<T> {
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false)) {
                if (transaction is not null) command.Transaction = transaction;

                T.BindInsertParameters(command, row);
                tenant?.Apply(command);
                if (T.InsertReturningCommandText is not { } returning) {
                    command.CommandText = T.InsertCommandText;
                    SqlCommandListeners.Notify(command);
                    await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
                    return row;
                }

                command.CommandText = returning;
                SqlCommandListeners.Notify(command);
                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        throw new InvalidOperationException("The insert returned no row.");

                    // The generated INSERT … RETURNING lists the record's columns in declaration order.
                    return T.SqlMapper.ReadInColumnOrder(reader);
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Inserts every row via the generated full-row INSERT and answers the total affected row count, all or none: in
    /// <paramref name="transaction"/>, else in one of its own when the rows take more than one statement (ADR-0179). On
    /// PostgreSQL one <c>INSERT … SELECT * FROM unnest(…)</c> per chunk of rows; a batch of one insert per row instead
    /// for a record with an array column, for a record generated without the Npgsql provider, and for a
    /// <paramref name="sqlSuffix"/> other than <c>ON CONFLICT … DO NOTHING</c>, which then applies to each row as it
    /// does to a single insert; one insert per row on a provider without batches (SQLite), on one reused command.
    /// <paramref name="sqlSuffix"/> is appended verbatim to the INSERT (e.g. <c>" ON CONFLICT DO NOTHING"</c>). No row
    /// sends no statement.
    /// </summary>
    public static async Task<int> InsertManyAsync<T>(
        this DbConnection connection, IEnumerable<T> rows, string? sqlSuffix = null,
        DbTransaction? transaction = null, CancellationToken cancellationToken = default, SqlTenantStamp? tenant = null)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(rows);
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            using var chunks = new RowChunks<T>(rows);
            return (int)await InsertAllAsync(connection, chunks, sqlSuffix, transaction, cancellationToken, tenant)
                .ConfigureAwait(false);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Inserts the rows of a stream that stands on its first row as
    /// <see cref="InsertManyAsync{T}(DbConnection, IEnumerable{T}, string?, DbTransaction?, CancellationToken, SqlTenantStamp?)"/>
    /// inserts a sequence's, reading the stream one statement's rows at a time; always in <paramref name="transaction"/> or
    /// in one of its own, since whether more rows follow is only known once the stream answers. The caller disposes the
    /// stream.
    /// </summary>
    public static async Task<long> InsertStreamAsync<T>(
        this DbConnection connection, IAsyncEnumerator<T> stream, string? sqlSuffix, DbTransaction? transaction,
        SqlTenantStamp? tenant, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            using var chunks = new RowChunks<T>(stream);
            return await InsertAllAsync(connection, chunks, sqlSuffix, transaction, cancellationToken, tenant)
                .ConfigureAwait(false);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static Task<long> InsertAllAsync<T>(
        DbConnection connection, RowChunks<T> chunks, string? sqlSuffix, DbTransaction? transaction,
        CancellationToken cancellationToken, SqlTenantStamp? tenant)
        where T : ISqlRecord<T> {
        if (T.InsertMany is { ArrayCommandText: { } arrayText } arrays
            && SuffixHoldsForManyRows(sqlSuffix)
            && SqlProviderDetection.IsNpgsql(connection)) {
            chunks.Size = ArrayChunkRows;
            return InsertChunksAsync(connection, chunks, arrayText + sqlSuffix, arrays, transaction, cancellationToken, tenant);
        }

        var commandText = T.InsertCommandText + sqlSuffix;
        if (connection.CanCreateBatch) {
            chunks.Size = BatchChunkRows;
            return InsertChunksAsync(connection, chunks, commandText, null, transaction, cancellationToken, tenant);
        }

        chunks.Size = 1;
        return InsertRowsAsync(connection, chunks, commandText, transaction, cancellationToken, tenant);
    }

    /// <summary>
    /// Whether one statement over many rows does with <paramref name="sqlSuffix"/> what one insert per row does: no
    /// suffix, or <c>ON CONFLICT … DO NOTHING</c>, which skips a row that conflicts with an earlier row of the same
    /// statement as it skips one already stored. <c>DO UPDATE</c> fails on a row one statement affects twice, so any
    /// other suffix keeps one insert per row.
    /// </summary>
    private static bool SuffixHoldsForManyRows(string? sqlSuffix) {
        return string.IsNullOrWhiteSpace(sqlSuffix)
               || sqlSuffix.AsSpan().TrimEnd().EndsWith("DO NOTHING", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Sends the rows in chunks, each one statement over arrays (<paramref name="arrays"/>) or one batch of inserts:
    /// one chunk is atomic on its own, more run in the caller's transaction or in one of their own.
    /// </summary>
    private static async Task<long> InsertChunksAsync<T>(
        DbConnection connection, RowChunks<T> chunks, string commandText, SqlManyRows<T>? arrays,
        DbTransaction? transaction, CancellationToken cancellationToken, SqlTenantStamp? tenant)
        where T : ISqlRecord<T> {
        if (!await chunks.MoveNextAsync().ConfigureAwait(false)) return 0;

        var own = transaction is null && !chunks.IsLast
            ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try {
            var written = 0L;
            var first = true;
            do {
                written += arrays is null
                    ? await SendBatchAsync(connection, transaction ?? own, commandText, chunks, first, tenant,
                        cancellationToken).ConfigureAwait(false)
                    : await SendArraysAsync(connection, transaction ?? own, commandText, arrays, chunks, first, tenant,
                        cancellationToken).ConfigureAwait(false);
                first = false;
            } while (await chunks.MoveNextAsync().ConfigureAwait(false));

            if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);

            return written;
        }
        catch {
            // Not the caller's token: a cancelled one would throw from the rollback and hide the failure.
            if (own is not null) await own.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            throw;
        }
        finally {
            if (own is not null) await own.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<int> SendArraysAsync<T>(
        DbConnection connection, DbTransaction? transaction, string commandText, SqlManyRows<T> arrays,
        RowChunks<T> chunks, bool first, SqlTenantStamp? tenant, CancellationToken cancellationToken) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = commandText;
            arrays.BindArrays(command, chunks.Current);
            tenant?.Apply(command);
            // The insert is one statement the caller chose to run per chunk: a listener counting repeated statements
            // hears it once, not once per chunk.
            if (first) SqlCommandListeners.Notify(command);
            return await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> SendBatchAsync<T>(
        DbConnection connection, DbTransaction? transaction, string commandText, RowChunks<T> chunks, bool first,
        SqlTenantStamp? tenant, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var batch = connection.CreateBatch();
        await using (batch.ConfigureAwait(false)) {
            batch.Transaction = transaction;
            Fill(batch, connection, commandText, chunks.Current, first, tenant);
            return await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // The generated binder adds its parameters to a command: each row is bound on one scratch command, and its
        // parameters move to the row's command of the batch.
        static void Fill(DbBatch batch, DbConnection connection, string commandText, ReadOnlySpan<T> rows, bool first,
            SqlTenantStamp? tenant) {
            using var scratch = connection.CreateCommand();
            scratch.CommandText = commandText;
            var parameters = new List<DbParameter>();
            for (var i = 0; i < rows.Length; i++) {
                T.BindInsertParameters(scratch, rows[i]);
                tenant?.Apply(scratch.Parameters);
                // The batch is one statement the caller chose to run per row: a listener counting repeated statements
                // hears it once, not once per row.
                if (first && i == 0) SqlCommandListeners.Notify(scratch);

                foreach (DbParameter parameter in scratch.Parameters) parameters.Add(parameter);
                scratch.Parameters.Clear();
                var command = batch.CreateBatchCommand();
                command.CommandText = commandText;
                foreach (var parameter in parameters) command.Parameters.Add(parameter);
                parameters.Clear();
                batch.BatchCommands.Add(command);
            }
        }
    }

    /// <summary>
    /// One insert per row on a provider without batches, all in the caller's transaction or in one of their own. The
    /// command is created once and bound anew per row, so the provider prepares the statement once.
    /// </summary>
    private static async Task<long> InsertRowsAsync<T>(
        DbConnection connection, RowChunks<T> rows, string commandText, DbTransaction? transaction,
        CancellationToken cancellationToken, SqlTenantStamp? tenant)
        where T : ISqlRecord<T> {
        var own = transaction is null
            ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try {
            var written = 0L;
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false)) {
                command.Transaction = transaction ?? own;
                command.CommandText = commandText;
                var first = true;
                while (await rows.MoveNextAsync().ConfigureAwait(false)) {
                    command.Parameters.Clear();
                    T.BindInsertParameters(command, rows.Current[0]);
                    tenant?.Apply(command);
                    if (first) SqlCommandListeners.Notify(command);
                    first = false;
                    written += await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);

            return written;
        }
        catch {
            // Not the caller's token: a cancelled one would throw from the rollback and hide the failure.
            if (own is not null) await own.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            throw;
        }
        finally {
            if (own is not null) await own.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Executes a non-query statement in the given transaction; returns the affected row count.</summary>
    public static async Task<int> ExecuteAsync(
        this DbConnection connection, SqlStatement sql, DbTransaction transaction,
        CancellationToken cancellationToken = default, ISqlStatementSession? session = null) {
        ArgumentNullException.ThrowIfNull(transaction);
        var command = sql.CreateCommandToRun(connection);
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc cref="ExecuteAsync(DbConnection, SqlStatement, DbTransaction, CancellationToken, ISqlStatementSession)"/>
    public static Task<int> ExecuteAsync(
        this DbConnection connection, SqlInterpolatedStringHandler sql, DbTransaction transaction,
        CancellationToken cancellationToken = default) {
        return connection.ExecuteAsync(new SqlStatement(sql), transaction, cancellationToken);
    }

    /// <summary>
    /// The rows of an insert in chunks of at most <see cref="Size"/> rows: slices of an array or a list as they are, any
    /// other sequence buffered a chunk at a time in a pooled array, with one row read ahead to tell the last chunk. A
    /// stream is buffered without that row, so its last chunk is not told apart: awaiting a row that may be long in coming
    /// would hold back the rows already read.
    /// </summary>
    private sealed class RowChunks<T> : IDisposable {
        private readonly T[]? _array;
        private readonly List<T>? _list;
        private readonly IEnumerator<T>? _enumerator;
        private readonly IAsyncEnumerator<T>? _stream;
        private T[]? _buffer;
        private int _start;
        private int _count;
        private bool _readAhead;
        private bool _done;

        public RowChunks(IEnumerable<T> rows) {
            if (rows is T[] array) _array = array;
            else if (rows is List<T> list) _list = list;
            else _enumerator = rows.GetEnumerator();
        }

        /// <summary>The chunks of a stream that stands on its first row; the caller disposes the stream.</summary>
        public RowChunks(IAsyncEnumerator<T> stream) {
            _stream = stream;
            _readAhead = true;
        }

        /// <summary>The most rows of a chunk, set before the first one is read.</summary>
        public int Size { get; set; }

        /// <summary>The rows of the current chunk.</summary>
        public ReadOnlySpan<T> Current =>
            _array is not null ? _array.AsSpan(_start, _count)
            : _list is not null ? CollectionsMarshal.AsSpan(_list).Slice(_start, _count)
            : _buffer.AsSpan(0, _count);

        /// <summary>Whether no row is known to follow the current chunk; never for the chunk of a stream.</summary>
        public bool IsLast { get; private set; }

        public ValueTask<bool> MoveNextAsync() {
            return _stream is null ? new ValueTask<bool>(MoveNext()) : ReadChunkAsync(_stream);
        }

        private async ValueTask<bool> ReadChunkAsync(IAsyncEnumerator<T> stream) {
            // Standing on a row no chunk holds happens once, on the first row.
            if (_done || (!_readAhead && !await stream.MoveNextAsync().ConfigureAwait(false))) {
                _done = true;
                return false;
            }

            _readAhead = false;
            _buffer ??= ArrayPool<T>.Shared.Rent(Size);
            _count = 0;
            _buffer[_count++] = stream.Current;
            while (_count < Size) {
                if (!await stream.MoveNextAsync().ConfigureAwait(false)) {
                    _done = true;
                    break;
                }

                _buffer[_count++] = stream.Current;
            }

            return true;
        }

        private bool MoveNext() {
            if (_enumerator is null) {
                var length = _array?.Length ?? _list!.Count;
                _start += _count;
                if (_start >= length) return false;

                _count = Math.Min(Size, length - _start);
                IsLast = _start + _count >= length;
                return true;
            }

            if (_done || (!_readAhead && !_enumerator.MoveNext())) {
                _done = true;
                return false;
            }

            _buffer ??= ArrayPool<T>.Shared.Rent(Size);
            _count = 0;
            _buffer[_count++] = _enumerator.Current;
            while (_count < Size) {
                if (!_enumerator.MoveNext()) {
                    _done = IsLast = true;
                    return true;
                }

                _buffer[_count++] = _enumerator.Current;
            }

            _readAhead = _enumerator.MoveNext();
            _done = IsLast = !_readAhead;
            return true;
        }

        public void Dispose() {
            _enumerator?.Dispose();
            if (_buffer is null) return;

            ArrayPool<T>.Shared.Return(_buffer, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            _buffer = null;
        }
    }
}
