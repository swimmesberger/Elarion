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
/// It is one round trip on PostgreSQL, on a session of a database registered with <c>AddElarionPostgreSql</c> or given a
/// <see cref="ISqlBatchDriver"/>. It saves waiting for the network, not work in the database. Use the session for a statement that needs an earlier
/// answer, and <see cref="SqlSessionExtensions.CopyInAsync{T}(ISqlStatementSession, IEnumerable{T}, CancellationToken)"/> or <c>InsertManyAsync</c> for many rows of one record. On
/// SQLite, which has no batches, and on a session without a batch driver, the statements run one after another.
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
        if (!HoldsAStatement(statement.Text))
            throw new ArgumentException(
                "The text holds no statement, only blanks or comments. The database answers nothing to it, so the answers of a "
                + "batch could not be told apart.");

        var result = new SqlBatchResult<T>(this, statement, _results.Count + 1, read);
        _results.Add(result);
        return result;
    }

    // Whether anything stands beside blanks, semicolons and comments, which PostgreSQL nests.
    private static bool HoldsAStatement(ReadOnlySpan<char> text) {
        while (true) {
            text = text.TrimStart().TrimStart(';');
            if (text.IsEmpty) return false;
            if (char.IsWhiteSpace(text[0])) continue;

            if (text.StartsWith("--")) {
                var end = text.IndexOfAny('\r', '\n');
                if (end < 0) return false;

                text = text[end..];
            }
            else if (text.StartsWith("/*")) {
                var depth = 0;
                do {
                    var mark = text.IndexOfAny('/', '*');
                    if (mark < 0) return false;

                    text = text[mark..];
                    if (text.StartsWith("/*")) depth++;
                    else if (text.StartsWith("*/")) depth--;
                    else {
                        text = text[1..];
                        continue;
                    }

                    text = text[2..];
                } while (depth > 0);
            }
            else {
                return true;
            }
        }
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
        var connection = await _session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var opened = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            if (IsSentAsOne(_session, connection)) {
                await SendAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            else {
                await _session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
                await RunOneByOneAsync(connection, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            if (opened) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a batch of <paramref name="session"/> is one round trip: its provider has batches, and its package tells
    /// which statements are complete.
    /// </summary>
    internal static bool IsSentAsOne(ISqlStatementSession session, DbConnection connection) {
        return session.BatchDriver is not null && connection.CanCreateBatch;
    }

    // ---- One round trip (PostgreSQL) --------------------------------------------------------------

    private async Task SendAsync(DbConnection connection, CancellationToken cancellationToken) {
        var batch = connection.CreateBatch();
        await using (batch.ConfigureAwait(false)) {
            batch.Transaction = _session.CurrentTransaction;
            // The first of a transaction takes its lock timeout along, in front of the statements and none of them.
            var opening = _session as SqlSession;
            opening?.AddLockTimeout(batch);
            var commands = new DbBatchCommand[_results.Count];
            for (var i = 0; i < commands.Length; i++) commands[i] = _results[i].Statement.AddToRun(batch, connection);

            var progress = new Progress(_session.BatchDriver!, commands);
            try {
                var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                opening?.LockTimeoutWasSet();
                try {
                    await ReadAsync(reader, commands, progress, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) {
                    // Before the reader is disposed, which reads on.
                    NameFailed(exception, progress);
                    await DisposeAfterFailureAsync(reader).ConfigureAwait(false);
                    throw;
                }

                await reader.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) {
                if (IsAStatementsFailure(exception)) opening?.LockTimeoutWasSet();
                NameFailed(exception, progress);
                throw;
            }
        }
    }

    // The statement that failed is the first that is not complete. When all are, the commit failed.
    private void NameFailed(Exception exception, Progress progress) {
        if (Failed is not null || !IsAStatementsFailure(exception)) return;

        var completed = progress.Completed();
        if (completed < _results.Count) Failed = _results[completed];
    }

    private async Task ReadAsync(
        DbDataReader reader, DbBatchCommand[] commands, Progress progress, CancellationToken cancellationToken) {
        // The statement whose result the reader stands on; the reader passes over those that return none.
        var current = progress.OnResult(reader) ? progress.Current(reader) : commands.Length;
        for (var i = 0; i < commands.Length; i++) {
            var result = _results[i];
            if (result.ReadsRows) {
                if (current != i || reader.FieldCount == 0) throw ReturnedNoRows(result);

                await ReadResultAsync(result, reader, cancellationToken).ConfigureAwait(false);
            }

            if (current == i) {
                // Rows the read left are the statement's too, and so is an error among them.
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) { }
                current = await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)
                    ? progress.Current(reader)
                    : commands.Length;
            }

            if (result.ReadsRows) continue;

            // Never a guess: the count of a statement that is not complete is not its answer.
            if (progress.Completed() <= i) {
                Failed = result;
                throw new InvalidOperationException(
                    $"The database did not say that a statement of the batch is complete. It was {result}");
            }

            SetAffected(result, commands[i].RecordsAffected);
        }
    }

    // How far the database is with the statements, which it completes in order.
    private sealed class Progress(ISqlBatchDriver driver, DbBatchCommand[] commands) {
        private int _completed;

        /// <summary>How many statements, from the first, are complete.</summary>
        public int Completed() {
            while (_completed < commands.Length && driver.IsComplete(commands[_completed])) _completed++;
            return _completed;
        }

        /// <summary>
        /// Whether a reader that was just opened stands on a result, and not behind the last statement. A result without
        /// columns (<c>SELECT FROM … FOR UPDATE</c>) has no field either; then statements are left, or rows.
        /// </summary>
        public bool OnResult(DbDataReader reader) {
            return reader.FieldCount > 0 || reader.HasRows || Completed() < commands.Length;
        }

        /// <summary>
        /// The statement whose result the reader was just moved to. With rows to come it is the first that is not complete.
        /// That there is no row the reader knows because the statement is complete, so it is the last that is.
        /// </summary>
        public int Current(DbDataReader reader) {
            return reader.HasRows ? Completed() : Completed() - 1;
        }
    }

    // An error the server gave has a state; a statement that ran out of time has none. A lost connection has neither, and
    // the driver wraps the server's answer to a cancelled statement. Class 57P is the server's farewell to a connection it
    // ends (a shutdown, an administrator's command): it is read or lost with the connection, and is no statement's error.
    internal static bool IsAStatementsFailure(Exception exception) {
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

    // ---- One by one (SQLite, or no batch driver) ----------------------------------------------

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
                await RunInAsync(connection, transaction, commands, cancellationToken).ConfigureAwait(false);
                return;
            }

            // The provider's default takes the write lock at its start: one taken at the first write could fail after a
            // read. Disposed without a commit, the transaction is rolled back.
            var own = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (own.ConfigureAwait(false)) {
                await RunInAsync(connection, own, commands, cancellationToken).ConfigureAwait(false);
                await own.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            foreach (var command in commands) await command.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task RunInAsync(DbConnection connection, DbTransaction transaction, List<DbCommand> commands,
        CancellationToken cancellationToken) {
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
            catch (Exception exception) {
                // As in one round trip, neither a lost connection nor a cancellation the database did not see is the
                // statement's. Any other error is, since this statement alone ran.
                var elsewhere = exception is OperationCanceledException or DbException { SqlState: ['5', '7', 'P', ..] }
                                || connection.State != ConnectionState.Open;
                if (IsAStatementsFailure(exception) || !elsewhere) Failed = result;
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
