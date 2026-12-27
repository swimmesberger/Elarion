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
        CancellationToken cancellationToken = default, SqlTenantStamp? tenant = null)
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
                    await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    return row;
                }

                command.CommandText = returning;
                SqlCommandListeners.Notify(command);
                var reader = await command.RunReaderAsync(CommandBehavior.SingleResult, cancellationToken)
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
        // An array or a list is sliced as it is; any other sequence is read as a stream is.
        if (rows is T[] or List<T>)
            return await InsertManyAsync(connection, rows, null, sqlSuffix, transaction, cancellationToken, tenant)
                .ConfigureAwait(false);

        var source = new SqlRowSource<T>(rows);
        await using (source.ConfigureAwait(false)) {
            return await InsertManyAsync(connection, null, source, sqlSuffix, transaction, cancellationToken, tenant)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The <see cref="InsertManyAsync{T}(DbConnection, IEnumerable{T}, string, DbTransaction, CancellationToken, SqlTenantStamp)"/>
    /// of rows read one after the other, a stream's among them: holds at most one statement's rows.
    /// </summary>
    public static Task<int> InsertManyAsync<T>(
        this DbConnection connection, SqlRowSource<T> rows, string? sqlSuffix, DbTransaction? transaction,
        CancellationToken cancellationToken, SqlTenantStamp? tenant)
        where T : ISqlRecord<T> {
        return InsertManyAsync(connection, null, rows, sqlSuffix, transaction, cancellationToken, tenant);
    }

    // The rows are an array or a list, or a source.
    private static async Task<int> InsertManyAsync<T>(
        DbConnection connection, IEnumerable<T>? list, SqlRowSource<T>? source, string? sqlSuffix,
        DbTransaction? transaction, CancellationToken cancellationToken, SqlTenantStamp? tenant)
        where T : ISqlRecord<T> {
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            if (T.InsertMany is { ArrayCommandText: { } arrayText } arrays
                && SuffixHoldsForManyRows(sqlSuffix)
                && SqlProviderDetection.IsNpgsql(connection))
                return await InsertChunksAsync(connection, new RowChunks<T>(list, source, ArrayChunkRows), arrayText + sqlSuffix, arrays, transaction,
                    cancellationToken, tenant).ConfigureAwait(false);

            var commandText = T.InsertCommandText + sqlSuffix;
            if (connection.CanCreateBatch)
                return await InsertChunksAsync(connection, new RowChunks<T>(list, source, BatchChunkRows), commandText, null,
                    transaction, cancellationToken, tenant).ConfigureAwait(false);

            return await InsertRowsAsync(connection, new RowChunks<T>(list, source, 1), commandText, transaction, cancellationToken, tenant)
                .ConfigureAwait(false);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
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
    private static async Task<int> InsertChunksAsync<T>(
        DbConnection connection, RowChunks<T> rows, string commandText, SqlManyRows<T>? arrays,
        DbTransaction? transaction, CancellationToken cancellationToken, SqlTenantStamp? tenant)
        where T : ISqlRecord<T> {
        using var chunks = rows;
        if (!await chunks.MoveNextAsync().ConfigureAwait(false)) return 0;

        var own = transaction is null && !chunks.IsLast
            ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try {
            var written = 0;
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
    private static async Task<int> InsertRowsAsync<T>(
        DbConnection connection, RowChunks<T> rows, string commandText, DbTransaction? transaction,
        CancellationToken cancellationToken, SqlTenantStamp? tenant)
        where T : ISqlRecord<T> {
        using var chunks = rows;
        var own = transaction is null
            ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try {
            var written = 0;
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false)) {
                command.Transaction = transaction ?? own;
                command.CommandText = commandText;
                var first = true;
                while (await chunks.MoveNextAsync().ConfigureAwait(false)) {
                    command.Parameters.Clear();
                    T.BindInsertParameters(command, chunks.Current[0]);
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
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(transaction);
        var command = sql.CreateCommandToRun(connection);
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            return await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc cref="ExecuteAsync(DbConnection, SqlStatement, DbTransaction, CancellationToken)"/>
    public static Task<int> ExecuteAsync(
        this DbConnection connection, SqlInterpolatedStringHandler sql, DbTransaction transaction,
        CancellationToken cancellationToken = default) {
        return connection.ExecuteAsync(new SqlStatement(sql), transaction, cancellationToken);
    }

    /// <summary>
    /// The rows of an insert in chunks of at most a given size: slices of an array or a list as they are, the rows of a
    /// source buffered a chunk at a time in a pooled array, with one row read ahead to tell the last chunk. The caller
    /// disposes the source.
    /// </summary>
    private sealed class RowChunks<T>(IEnumerable<T>? rows, SqlRowSource<T>? source, int size) : IDisposable {
        private readonly T[]? _array = rows as T[];
        private readonly List<T>? _list = rows as List<T>;
        private T[]? _buffer;
        private int _start;
        private bool _readAhead;
        private bool _done;

        /// <summary>The rows of the current chunk.</summary>
        public ReadOnlySpan<T> Current =>
            _array is not null ? _array.AsSpan(_start, Count)
            : _list is not null ? CollectionsMarshal.AsSpan(_list).Slice(_start, Count)
            : _buffer.AsSpan(0, Count);

        private int Count { get; set; }

        /// <summary>Whether no row follows the current chunk.</summary>
        public bool IsLast { get; private set; }

        public ValueTask<bool> MoveNextAsync() {
            if (source is not null) return ReadChunkAsync(source);

            var length = _array?.Length ?? _list!.Count;
            _start += Count;
            if (_start >= length) return new ValueTask<bool>(false);

            Count = Math.Min(size, length - _start);
            IsLast = _start + Count >= length;
            return new ValueTask<bool>(true);
        }

        private async ValueTask<bool> ReadChunkAsync(SqlRowSource<T> rows) {
            if (_done || (!_readAhead && !await rows.MoveNextAsync().ConfigureAwait(false))) {
                _done = true;
                return false;
            }

            _buffer ??= ArrayPool<T>.Shared.Rent(size);
            Count = 0;
            _buffer[Count++] = rows.Current;
            while (Count < size) {
                if (!await rows.MoveNextAsync().ConfigureAwait(false)) {
                    _done = IsLast = true;
                    return true;
                }

                _buffer[Count++] = rows.Current;
            }

            _readAhead = await rows.MoveNextAsync().ConfigureAwait(false);
            _done = IsLast = !_readAhead;
            return true;
        }

        public void Dispose() {
            if (_buffer is null) return;

            ArrayPool<T>.Shared.Return(_buffer, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            _buffer = null;
        }
    }
}
