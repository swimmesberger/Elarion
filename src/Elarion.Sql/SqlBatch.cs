using System.Data;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// Several different statements that do not need each other's answers, sent to the database in one round trip (spec 0103,
/// ADR-0263). Created by <see cref="SqlBatchExtensions.CreateBatch"/>; each method adds one statement and answers a
/// <see cref="SqlBatchResult{T}"/>, whose <see cref="SqlBatchResult{T}.Value"/> is there once <see cref="RunAsync"/> has
/// run them all. The methods take and answer what the session's methods of the same name do. <see cref="Add{T}"/>
/// takes a <see cref="SqlQueryAttribute">declared query</see>.
/// </summary>
/// <remarks>
/// <para>
/// The batch runs on the session: in its transaction when one is open, which it neither commits nor rolls back, and
/// under its tenant. Without an open transaction it is one of its own at the database's default isolation level, so when
/// a statement fails in the database nothing any of them wrote stays. A batch runs once and is not safe for use by several
/// threads.
/// </para>
/// <para>
/// It saves waiting for the network, not work in the database. Use the session for a statement that needs an earlier
/// answer, and <see cref="SqlSessionExtensions.CopyInAsync{T}"/> or <c>InsertManyAsync</c> for many rows of one record. On
/// SQLite, which has no batches, the statements run one after another.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var batch = db.CreateBatch();
/// var open = batch.Query&lt;OrderRow&gt;($"{OrderRow.Select} WHERE customer_id = {id} ORDER BY created_at DESC LIMIT 5");
/// var total = batch.QueryValue&lt;long&gt;($"SELECT count(*) FROM {OrderRow.Table} WHERE customer_id = {id}");
/// await batch.RunAsync(ct);
/// return new Response(open.Value, total.Value);
/// </code>
/// </example>
public sealed class SqlBatch {
    private readonly ISqlStatementSession _session;
    private readonly List<SqlBatchResult> _results = [];
    private State _state;
    private Exception? _error;

    internal SqlBatch(ISqlStatementSession session) {
        _session = session;
    }

    private enum State {
        Collecting,
        Running,
        Completed,
        Failed
    }

    /// <summary>
    /// The result of the statement that failed, after <see cref="RunAsync"/> threw; <see langword="null"/> when no single
    /// statement did: the connection was lost or never opened, or a constraint was checked at the commit.
    /// </summary>
    public SqlBatchResult? Failed { get; private set; }

    // ---- Adding statements ------------------------------------------------------------------------

    /// <summary>Adds a query whose every row is read through the row type's generated mapper.</summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    public SqlBatchResult<List<T>> Query<T>(SqlStatement sql) where T : ISqlRecord<T> {
        return AddStatement(sql, static (reader, ct) => new ValueTask<List<T>>(T.SqlMapper.ReadAllAsync(reader, ct)));
    }

    /// <inheritdoc cref="Query{T}(SqlStatement)"/>
    public SqlBatchResult<List<T>> Query<T>(SqlInterpolatedStringHandler sql) where T : ISqlRecord<T> {
        return Query<T>(new SqlStatement(sql));
    }

    /// <summary>Adds a query whose every row is read through <paramref name="mapper"/>.</summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    public SqlBatchResult<List<T>> Query<T>(ISqlRowMapper<T> mapper, SqlStatement sql) {
        ArgumentNullException.ThrowIfNull(mapper);
        return AddStatement(sql, (reader, ct) => new ValueTask<List<T>>(mapper.ReadAllAsync(reader, ct)));
    }

    /// <inheritdoc cref="Query{T}(ISqlRowMapper{T}, SqlStatement)"/>
    public SqlBatchResult<List<T>> Query<T>(ISqlRowMapper<T> mapper, SqlInterpolatedStringHandler sql) {
        return Query(mapper, new SqlStatement(sql));
    }

    /// <summary>Adds a query whose first row is read, or <see langword="default"/> when it returns none.</summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    public SqlBatchResult<T?> QueryFirstOrDefault<T>(SqlStatement sql) where T : ISqlRecord<T> {
        return AddStatement(sql, static (reader, ct) => SqlRowReader.ReadFirstOrDefaultAsync(reader, T.SqlMapper, ct));
    }

    /// <inheritdoc cref="QueryFirstOrDefault{T}(SqlStatement)"/>
    public SqlBatchResult<T?> QueryFirstOrDefault<T>(SqlInterpolatedStringHandler sql) where T : ISqlRecord<T> {
        return QueryFirstOrDefault<T>(new SqlStatement(sql));
    }

    /// <summary>
    /// Adds a query whose first row is read through <paramref name="mapper"/>, or <see langword="default"/> when it
    /// returns none.
    /// </summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    public SqlBatchResult<T?> QueryFirstOrDefault<T>(ISqlRowMapper<T> mapper, SqlStatement sql) {
        ArgumentNullException.ThrowIfNull(mapper);
        return AddStatement(sql, (reader, ct) => SqlRowReader.ReadFirstOrDefaultAsync(reader, mapper, ct));
    }

    /// <inheritdoc cref="QueryFirstOrDefault{T}(ISqlRowMapper{T}, SqlStatement)"/>
    public SqlBatchResult<T?> QueryFirstOrDefault<T>(ISqlRowMapper<T> mapper, SqlInterpolatedStringHandler sql) {
        return QueryFirstOrDefault(mapper, new SqlStatement(sql));
    }

    /// <summary>
    /// Adds a query whose single row is read, or <see langword="default"/> when it returns none; a second row fails the
    /// batch.
    /// </summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    public SqlBatchResult<T?> QuerySingleOrDefault<T>(SqlStatement sql) where T : ISqlRecord<T> {
        return AddStatement(sql, static (reader, ct) => SqlRowReader.ReadSingleOrDefaultAsync(reader, T.SqlMapper, ct));
    }

    /// <inheritdoc cref="QuerySingleOrDefault{T}(SqlStatement)"/>
    public SqlBatchResult<T?> QuerySingleOrDefault<T>(SqlInterpolatedStringHandler sql) where T : ISqlRecord<T> {
        return QuerySingleOrDefault<T>(new SqlStatement(sql));
    }

    /// <summary>
    /// Adds a query whose single value is read: the one column of its one row, as
    /// <see cref="SqlSessionExtensions.QueryValueAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/> reads it.
    /// No row, a second row or column, or a NULL <typeparamref name="T"/> cannot hold fails the batch.
    /// </summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is <see cref="object"/>, or an enum without a storage.</exception>
    public SqlBatchResult<T> QueryValue<T>(SqlStatement sql) {
        SqlValueReader.EnsureReadable<T>();
        return AddStatement(sql,
            static (reader, ct) => new ValueTask<T>(SqlValueReader.ReadOneAsync<T>(reader, orDefault: false, ct)!));
    }

    /// <inheritdoc cref="QueryValue{T}(SqlStatement)"/>
    public SqlBatchResult<T> QueryValue<T>(SqlInterpolatedStringHandler sql) {
        return QueryValue<T>(new SqlStatement(sql));
    }

    /// <summary>
    /// Adds a query whose single value is read, or <see langword="default"/> when it returns no row or NULL; a second row
    /// or column fails the batch.
    /// </summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is <see cref="object"/>, or an enum without a storage.</exception>
    public SqlBatchResult<T?> QueryValueOrDefault<T>(SqlStatement sql) {
        SqlValueReader.EnsureReadable<T>();
        return AddStatement(sql,
            static (reader, ct) => new ValueTask<T?>(SqlValueReader.ReadOneAsync<T>(reader, orDefault: true, ct)));
    }

    /// <inheritdoc cref="QueryValueOrDefault{T}(SqlStatement)"/>
    public SqlBatchResult<T?> QueryValueOrDefault<T>(SqlInterpolatedStringHandler sql) {
        return QueryValueOrDefault<T>(new SqlStatement(sql));
    }

    /// <summary>
    /// Adds a query whose one column is read from every row, in order, each as <see cref="QueryValue{T}(SqlStatement)"/>
    /// reads it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is <see cref="object"/>, or an enum without a storage.</exception>
    public SqlBatchResult<List<T>> QueryValues<T>(SqlStatement sql) {
        SqlValueReader.EnsureReadable<T>();
        return AddStatement(sql,
            static (reader, ct) => new ValueTask<List<T>>(SqlValueReader.ReadAllAsync<T>(reader, nullable: false, ct)));
    }

    /// <inheritdoc cref="QueryValues{T}(SqlStatement)"/>
    public SqlBatchResult<List<T>> QueryValues<T>(SqlInterpolatedStringHandler sql) {
        return QueryValues<T>(new SqlStatement(sql));
    }

    /// <summary>Adds a statement whose answer is the number of rows it changed; rows it returns are ignored.</summary>
    /// <exception cref="InvalidOperationException">The batch has run, or the statement cannot be built.</exception>
    public SqlBatchResult<int> Execute(SqlStatement sql) {
        return AddStatement<int>(sql, read: null);
    }

    /// <inheritdoc cref="Execute(SqlStatement)"/>
    public SqlBatchResult<int> Execute(SqlInterpolatedStringHandler sql) {
        return Execute(new SqlStatement(sql));
    }

    /// <summary>Adds a <see cref="SqlQueryAttribute">declared query</see>, which answers what its declaration says.</summary>
    /// <param name="query">What the declared query's method answered.</param>
    /// <exception cref="InvalidOperationException">The batch has run, or the query is empty.</exception>
    public SqlBatchResult<T> Add<T>(SqlQuery<T> query) {
        return AddBuilt(new SqlDeclaredStatement(query.Definition, query.Values), query.Definition.Read);
    }

    /// <summary>
    /// Adds a <see cref="SqlQueryAttribute">declared query</see> that answers nothing; the result compares with
    /// <see cref="Failed"/>.
    /// </summary>
    /// <param name="query">What the declared query's method answered.</param>
    /// <exception cref="InvalidOperationException">The batch has run, or the query is empty.</exception>
    public SqlBatchResult Add(SqlQuery query) {
        return AddBuilt<int>(new SqlDeclaredStatement(query.Definition, query.Values), read: null);
    }

    private SqlBatchResult<T> AddStatement<T>(SqlStatement sql, Func<DbDataReader, CancellationToken, ValueTask<T>>? read) {
        ArgumentNullException.ThrowIfNull(sql);
        ThrowUnlessCollecting();
        sql.EnsureBuilt();
        return AddBuilt(sql, read);
    }

    /// <summary>Adds a statement that is built; without <paramref name="read"/> its answer is the rows it changed.</summary>
    private SqlBatchResult<T> AddBuilt<T>(
        ISqlBatchStatement statement, Func<DbDataReader, CancellationToken, ValueTask<T>>? read) {
        ThrowUnlessCollecting();
        var result = new SqlBatchResult<T>(this, statement, _results.Count + 1, read);
        _results.Add(result);
        return result;
    }

    private void ThrowUnlessCollecting() {
        if (_state != State.Collecting) throw new InvalidOperationException(RunsOnce);
    }

    // ---- Running ----------------------------------------------------------------------------------

    private const string RunsOnce =
        "The statement batch has run already: a batch runs once. Create another one with CreateBatch().";

    /// <summary>
    /// Runs the statements in the order they were added, each seeing what the ones before it wrote. When it completes,
    /// every result has its value; when it throws, none has, and <see cref="Failed"/> is the statement that failed. A
    /// batch without statements completes without using the connection.
    /// </summary>
    /// <param name="cancellationToken">Cancels the statement that runs, and with it the batch.</param>
    /// <exception cref="InvalidOperationException">
    /// The batch has run already, or a statement's answer is not what its method reads; then the message names it.
    /// </exception>
    /// <exception cref="DbException">
    /// A statement failed in the database: the exception it throws on its own, unchanged.
    /// </exception>
    public async Task RunAsync(CancellationToken cancellationToken = default) {
        ThrowUnlessCollecting();
        _state = State.Running;
        try {
            if (_results.Count > 0) await RunOnSessionAsync(cancellationToken).ConfigureAwait(false);
            _state = State.Completed;
        }
        catch (Exception exception) {
            _error = exception;
            _state = State.Failed;
            throw;
        }
    }

    internal void ThrowUnlessCompleted() {
        if (_state == State.Completed) return;

        throw _state == State.Failed
            ? new InvalidOperationException(
                Failed is { } failed
                    ? $"The batch failed, so none of its results has a value; it failed at {failed}"
                    : "The batch failed, so none of its results has a value; its error does not belong to one statement.",
                _error)
            : new InvalidOperationException(
                "The batch has not run yet: await RunAsync before a result's value is read.");
    }

    private async Task RunOnSessionAsync(CancellationToken cancellationToken) {
        // Always the session's connection: getting it opens the tenant's store and sets the tenant of its rows.
        var connection = await _session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var opened = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            if (IsSentAsOne(connection)) await SendAsync(connection, cancellationToken).ConfigureAwait(false);
            else await RunOneByOneAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (opened) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a batch on <paramref name="connection"/> is one round trip. Matching answers to statements rests on how
    /// PostgreSQL and Npgsql answer, so another provider's batches are not used.
    /// </summary>
    internal static bool IsSentAsOne(DbConnection connection) {
        return connection.CanCreateBatch && SqlProviderDetection.IsNpgsql(connection);
    }

    // ---- One round trip (PostgreSQL) --------------------------------------------------------------

    // The reader passes over statements that return no rows, so the position of a result does not say whose it is, and
    // the provider's exception does not name its statement. Three things tell that a statement is done: its rows were read
    // to their end, a write without RETURNING has its count, or the marker sent after it has arrived.
    private async Task SendAsync(DbConnection connection, CancellationToken cancellationToken) {
        var batch = connection.CreateBatch();
        await using (batch.ConfigureAwait(false)) {
            batch.Transaction = _session.CurrentTransaction;
            var commands = new DbBatchCommand[_results.Count];
            var markers = new string?[_results.Count];
            for (var i = 0; i < commands.Length; i++) {
                commands[i] = _results[i].Statement.AddToRun(batch, connection);
                markers[i] = MarkerAfter(_results[i]);
                if (markers[i] is not { } marker) continue;

                var command = batch.CreateBatchCommand();
                command.CommandText = "SHOW " + marker;
                batch.BatchCommands.Add(command);
            }

            var progress = new Progress();
            try {
                var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                try {
                    await ReadAsync(reader, commands, markers, progress, cancellationToken).ConfigureAwait(false);
                }
                catch {
                    await DisposeAfterFailureAsync(reader).ConfigureAwait(false);
                    throw;
                }

                await reader.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) {
                if (Failed is null && IsAStatementsFailure(exception)) {
                    // A write that followed the last statement read may be done as well: its count tells.
                    var done = progress.Done;
                    while (done < commands.Length && markers[done] is null && commands[done].RecordsAffected >= 0) done++;
                    // All done: the commit failed.
                    if (done < commands.Length) Failed = _results[done];
                }

                throw;
            }
        }
    }

    private async Task ReadAsync(
        DbDataReader reader, DbBatchCommand[] commands, string?[] markers, Progress progress,
        CancellationToken cancellationToken) {
        // Whether the reader stands on a result that is still to be read.
        var onResult = reader.FieldCount > 0;
        for (var i = 0; i < commands.Length; i++) {
            var result = _results[i];
            if (result.ReadsRows) {
                // Without a marker a count says that the statement was a write that returns nothing. With one it says
                // nothing: a write whose RETURNING has no row has its count while the reader stands on its empty result.
                var returnedNone = markers[i] is null ? commands[i].RecordsAffected >= 0 : IsMarker(reader, markers[i]);
                if (!onResult || reader.FieldCount == 0 || returnedNone) throw ReturnedNoRows(result);

                await ReadResultAsync(result, reader, cancellationToken).ConfigureAwait(false);
                // Rows the read left are the statement's too, and so is an error among them. Counted as done before the
                // reader moves on, because moving on throws the next statement's error.
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) { }
                progress.Done = i + 1;
                onResult = await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            }

            if (markers[i] is not null) {
                while (!IsMarker(reader, markers[i]))
                    if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        throw new InvalidOperationException(
                            $"The database did not answer the marker sent after {result}");

                progress.Done = i + 1;
                onResult = await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!result.ReadsRows) SetAffected(result, commands[i].RecordsAffected);
        }
    }

    // The setting whose value the marker after a statement shows, or null when the statement tells by itself that it is
    // done. SHOW and not SELECT, because a SELECT takes a snapshot, which a transaction at repeatable read then keeps. SELECT
    // … INTO returns no rows, and a RETURNING without a row cannot be told from no result by its count; a marker too many is
    // harmless, so the word anywhere in the text is enough.
    private static string? MarkerAfter(SqlBatchResult result) {
        var text = result.Statement.Text;
        var start = text.AsSpan().TrimStart();
        if (!text.Contains("RETURNING", StringComparison.OrdinalIgnoreCase)) {
            if (StartsWithAny(start, "INSERT", "UPDATE", "DELETE", "MERGE")) return null;
            if (result.ReadsRows && StartsWithAny(start, "SELECT", "WITH", "VALUES", "TABLE")
                                 && !text.Contains("INTO", StringComparison.OrdinalIgnoreCase))
                return null;
        }

        // A result of the statement's own must not pass for the marker.
        return text.Contains(FirstMarker, StringComparison.OrdinalIgnoreCase) ? SecondMarker : FirstMarker;
    }

    private const string FirstMarker = "server_version_num";
    private const string SecondMarker = "max_index_keys";

    private static bool StartsWithAny(ReadOnlySpan<char> text, params ReadOnlySpan<string> words) {
        foreach (var word in words)
            if (text.StartsWith(word, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    private static bool IsMarker(DbDataReader reader, string? marker) {
        return marker is not null && reader.FieldCount == 1 && reader.GetName(0) == marker;
    }

    // An error the server gave has a state; a statement that ran out of time has none. A lost connection has neither, and
    // the driver wraps the server's answer to a cancelled statement. Class 57P is the server's farewell to a connection it
    // ends (a shutdown, an administrator's command): it is read or lost with the connection, and is no statement's error.
    private static bool IsAStatementsFailure(Exception exception) {
        return exception switch {
            DbException { SqlState: ['5', '7', 'P', ..] } => false,
            DbException { SqlState: not null } => true,
            DbException { InnerException: TimeoutException } => true,
            OperationCanceledException { InnerException: DbException { SqlState: not null } } => true,
            _ => false
        };
    }

    // Disposing the reader reads the answers that are left, so the connection is usable afterwards. An error among them
    // must not replace the one that ended the batch.
    private static async ValueTask DisposeAfterFailureAsync(DbDataReader reader) {
        try {
            await reader.DisposeAsync().ConfigureAwait(false);
        }
        catch {
            // The first error is thrown.
        }
    }

    // How many statements, from the first, are known to be done.
    private sealed class Progress {
        public int Done { get; set; }
    }

    // ---- One by one (SQLite) ----------------------------------------------------------------------

    private async Task RunOneByOneAsync(DbConnection connection, CancellationToken cancellationToken) {
        var commands = new List<DbCommand>(_results.Count);
        try {
            // All are created first: a listener is told before any runs, and a statement the provider cannot bind fails
            // before any runs.
            foreach (var result in _results)
                try {
                    commands.Add(result.Statement.CreateCommandToRun(connection));
                }
                catch {
                    Failed = result;
                    throw;
                }

            if (_session.CurrentTransaction is { } transaction) {
                await RunInAsync(transaction, commands, cancellationToken).ConfigureAwait(false);
                return;
            }

            // The provider's default takes the write lock at its start: one taken at the first write could fail after a
            // read. Disposed without a commit, the transaction is rolled back.
            var own = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (own.ConfigureAwait(false)) {
                await RunInAsync(own, commands, cancellationToken).ConfigureAwait(false);
                await own.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            foreach (var command in commands) await command.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task RunInAsync(DbTransaction transaction, List<DbCommand> commands, CancellationToken cancellationToken) {
        for (var i = 0; i < commands.Count; i++) {
            var result = _results[i];
            var command = commands[i];
            command.Transaction = transaction;
            try {
                if (!result.ReadsRows) {
                    SetAffected(result, await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false));
                    continue;
                }

                var reader = await command.RunReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    if (reader.FieldCount == 0) throw ReturnedNoRows(result);

                    await ReadResultAsync(result, reader, cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) { }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException) {
                Failed = result;
                throw;
            }
        }
    }

    // ---- Both -------------------------------------------------------------------------------------

    // A statement without a read answers the count.
    private static void SetAffected(SqlBatchResult result, int count) {
        ((SqlBatchResult<int>)result).SetValue(count);
    }

    // An error found while an answer is read is the tier's or the mapper's, not the database's: it names the statement,
    // which the message of a single statement does not have to.
    private async ValueTask ReadResultAsync(
        SqlBatchResult result, DbDataReader reader, CancellationToken cancellationToken) {
        try {
            await result.ReadAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (DbException or OperationCanceledException)) {
            Failed = result;
            var message = $"{exception.Message} It was {result}";
            // Only the two types the tier itself throws, so that a mapper's own exception stays what it is.
            if (exception.GetType() == typeof(InvalidOperationException))
                throw new InvalidOperationException(message, exception);
            if (exception.GetType() == typeof(InvalidCastException)) throw new InvalidCastException(message, exception);

            throw;
        }
    }

    private InvalidOperationException ReturnedNoRows(SqlBatchResult result) {
        Failed = result;
        return new InvalidOperationException(
            $"A statement of the batch was added to read rows and returned none, not even an empty result; add it with "
            + $"Execute, or let it return rows with RETURNING. It was {result}");
    }
}
