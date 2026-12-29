using System.ComponentModel;
using System.Data.Common;
using Elarion.Abstractions;

namespace Elarion.Sql;

/// <summary>
/// The shared bodies of the generated writes of many rows by key (ADR-0175): <c>DeleteManyAsync(keys)</c>,
/// <c>UpdateManyAsync(keys, assignments)</c>, <c>OverwriteManyAsync(rows)</c>, the versioned
/// <c>UpdateManyAsync(rows)</c> and <c>UpsertManyAsync(rows)</c> (ADR-0289). Called by the generated extension methods
/// with the record's texts; application code calls those.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static partial class SqlManyStatements {
    private const string Savepoint = "elarion_many";

    /// <summary>
    /// Sends <paramref name="statement"/> over <paramref name="keys"/> and answers the number of rows it affected. No key
    /// sends no statement.
    /// </summary>
    public static async ValueTask<int> ExecuteByKeysAsync<TKey>(
        ISqlStatementSession session, IEnumerable<TKey> keys, SqlKeysStatement<TKey> statement,
        CancellationToken cancellationToken)
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(statement);
        var set = SqlKeys<TKey>.From(keys);
        if (set.Count == 0) return 0;

        return await ExecuteCoreAsync<object?, TKey>(session, set, statement, "", null, null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The <see cref="ExecuteByKeysAsync{TKey}"/> of the record <typeparamref name="T"/>: scoped to the session's tenant
    /// when the record is tenant-scoped (ADR-0190).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="keys">The keys.</param>
    /// <param name="statement">The statement by a set of keys.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async ValueTask<int> ExecuteByKeysAsync<T, TKey>(
        ISqlStatementSession session, IEnumerable<TKey> keys, SqlKeysStatement<TKey> statement,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(statement);
        var set = SqlKeys<TKey>.From(keys);
        if (set.Count == 0) return 0;

        return await ExecuteCoreAsync<object?, TKey>(session, set, statement, "", null, null, cancellationToken,
                SqlTenantRows.For<T>(session))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Assigns the values of <paramref name="assignments"/> to every row with one of <paramref name="keys"/> in one
    /// statement, increments a numeric version, and answers the number of rows changed. The assignments are checked
    /// before any statement is sent; no key sends none.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="keys">The keys of the rows.</param>
    /// <param name="assignments">The columns and their values; at least one, each column once.</param>
    /// <param name="prefix">The statement up to its assignments (<c>UPDATE orders SET </c>).</param>
    /// <param name="increment">The version increment after the assignments, or empty.</param>
    /// <param name="where">The key predicate over a set of keys, appended after the assignments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async ValueTask<int> UpdateByKeysAsync<T, TKey>(
        ISqlStatementSession session, IEnumerable<TKey> keys, IReadOnlyList<SqlAssignment<T>> assignments,
        string prefix, string increment, SqlKeysStatement<TKey> where, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(where);
        var head = SqlKeyStatements.ComposeAssignments<T, TKey>(assignments, prefix, increment);
        var set = SqlKeys<TKey>.From(keys);
        if (set.Count == 0) return 0;

        // A static binder and its state, so that the call allocates no closure.
        return await ExecuteCoreAsync(session, set, where, head, assignments,
                static (command, assignments) => SqlKeyStatements.BindAssignments<T, TKey>(command, assignments),
                cancellationToken, SqlTenantRows.For<T>(session))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes every column of each row that is neither part of the key nor generated to the row with its key, all or
    /// none, and answers the number of rows written; a key no row has writes nothing and is not an error.
    /// </summary>
    /// <exception cref="ArgumentException">A key is given twice; raised before any statement is sent.</exception>
    public static async ValueTask<int> OverwriteManyAsync<T, TKey>(
        ISqlStatementSession session, IEnumerable<T> rows, SqlManyRows<T> statement, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(statement);
        var set = Distinct<T, TKey>(rows);
        if (set.Length == 0) return 0;

        var tenant = SqlTenantRows.For<T>(session);
        var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            if (SqlProviderDetection.IsNpgsql(connection) && statement.ArrayCommandText is { } arrayText) {
                // One statement is atomic on its own: no transaction of its own is needed.
                var command = SqlKeyStatements.CreateCommand(connection, session, arrayText);
                await using (command.ConfigureAwait(false)) {
                    statement.BindArrays(command, set);
                    tenant?.Apply(command);
                    return await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            var scope = await Scope.BeginAsync(connection, session, cancellationToken).ConfigureAwait(false);
            await using (scope.ConfigureAwait(false)) {
                var written = 0;
                foreach (var row in set) {
                    var command = scope.CreateCommand(statement.RowCommandText);
                    await using (command.ConfigureAwait(false)) {
                        T.BindUpdateParameters(command, row);
                        tenant?.Apply(command);
                        written += await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                await scope.CompleteAsync(cancellationToken).ConfigureAwait(false);
                return written;
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes every row at the version it was read at, all or none (ADR-0175): the rows as stored, in the order given;
    /// when one row has another version or is gone, no row is written and the answer is the conflict error, whose data
    /// is <see cref="StaleRowsData"/> with the positions of the changed and of the missing rows.
    /// </summary>
    /// <exception cref="ArgumentException">A key is given twice; raised before any statement is sent.</exception>
    public static async ValueTask<Result<List<T>>> UpdateManyAsync<T, TKey, TVersion>(
        ISqlStatementSession session, IEnumerable<T> rows, SqlManyRows<T> statement, SqlKeysStatement<TKey> keys,
        CancellationToken cancellationToken)
        where T : ISqlVersionedRecord<T, TKey, TVersion>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(keys);
        var set = Distinct<T, TKey>(rows);
        if (set.Length == 0) return new List<T>();

        var tenant = SqlTenantRows.For<T>(session);
        var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var stored = new Dictionary<TKey, T>(set.Length);
            var scope = await Scope.BeginAsync(connection, session, cancellationToken).ConfigureAwait(false);
            await using (scope.ConfigureAwait(false)) {
                if (SqlProviderDetection.IsNpgsql(connection) && statement.ArrayCommandText is { } arrayText) {
                    var command = scope.CreateCommand(arrayText);
                    await using (command.ConfigureAwait(false)) {
                        statement.BindArrays(command, set);
                        tenant?.Apply(command);
                        var reader = await command.RunReaderAsync(cancellationToken).ConfigureAwait(false);
                        await using (reader.ConfigureAwait(false)) {
                            foreach (var row in await T.SqlMapper.ReadAllAsync(reader, cancellationToken).ConfigureAwait(false))
                                stored[T.KeyOf(row)] = row;
                        }
                    }
                }
                else {
                    foreach (var row in set) {
                        var command = scope.CreateCommand(statement.RowCommandText);
                        await using (command.ConfigureAwait(false)) {
                            T.BindUpdateParameters(command, row);
                            tenant?.Apply(command);
                            var (found, written) = await SqlKeyStatements.ReadSingleAsync<T>(command, session, cancellationToken)
                                .ConfigureAwait(false);
                            if (found) stored[T.KeyOf(row)] = written!;
                        }
                    }
                }

                if (stored.Count == set.Length) {
                    await scope.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    var answer = new List<T>(set.Length);
                    foreach (var row in set) answer.Add(stored[T.KeyOf(row)]);
                    return answer;
                }

                await scope.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            return await StaleAsync<T, TKey>(session, set, stored, keys, cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The conflict of a write that wrote no row: which of the rows not written still exist.</summary>
    private static async ValueTask<Result<List<T>>> StaleAsync<T, TKey>(
        ISqlStatementSession session, T[] rows, Dictionary<TKey, T> written, SqlKeysStatement<TKey> keys,
        CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        var stale = new List<int>();
        for (var i = 0; i < rows.Length; i++)
            if (!written.ContainsKey(T.KeyOf(rows[i]))) stale.Add(i);

        var staleKeys = new TKey[stale.Count];
        for (var i = 0; i < stale.Count; i++) staleKeys[i] = T.KeyOf(rows[stale[i]]);
        var existing = new HashSet<TKey>();
        foreach (var row in await SqlKeyStatements.FindManyCoreAsync<T, TKey>(session, SqlKeys<TKey>.From(staleKeys), keys, null, cancellationToken)
                     .ConfigureAwait(false))
            existing.Add(T.KeyOf(row));

        var data = new StaleRowsData {
            Changed = [.. stale.Where(i => existing.Contains(T.KeyOf(rows[i])))],
            Missing = [.. stale.Where(i => !existing.Contains(T.KeyOf(rows[i])))]
        };
        return SqlKeyStatements.Conflict() with { Data = data };
    }

    private static T[] Distinct<T, TKey>(IEnumerable<T> rows)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(rows);
        var set = rows as T[] ?? [.. rows];
        var seen = new HashSet<TKey>();
        for (var i = 0; i < set.Length; i++) {
            if (set[i] is null) throw new ArgumentException($"The row at position {i} is null.", nameof(rows));
            if (!seen.Add(T.KeyOf(set[i]))) throw KeyTwice(i);
        }

        return set;
    }

    private static ArgumentException KeyTwice(long position) {
        return new ArgumentException(
            $"The key of the row at position {position} is given twice; each row of one write must have its own key.",
            "rows");
    }

    private static async ValueTask<int> ExecuteCoreAsync<TState, TKey>(
        ISqlStatementSession session, SqlKeys<TKey> keys, SqlKeysStatement<TKey> statement, string head,
        TState state, Action<DbCommand, TState>? bind, CancellationToken cancellationToken,
        SqlTenantStamp? tenant = null)
        where TKey : struct {
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            // As the rows by keys (ADR-0157): one array per key column on PostgreSQL, an expanded list elsewhere.
            var arrays = SqlProviderDetection.IsNpgsql(connection);
            var commandText = head + (arrays ? statement.ArrayCommandText : statement.ListCommandText(keys.Count));
            var command = SqlKeyStatements.CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                bind?.Invoke(command, state);
                if (arrays) statement.BindArrays(command, keys);
                else keys.BindList(command, statement);
                tenant?.Apply(command);
                return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What makes a write of many rows all or none: a savepoint inside the session's transaction, else a transaction of
    /// its own on the connection.
    /// </summary>
    private sealed class Scope : IAsyncDisposable {
        private readonly DbConnection _connection;
        private readonly ISqlStatementSession _session;
        private readonly DbTransaction? _own;
        private bool _done;

        private Scope(DbConnection connection, ISqlStatementSession session, DbTransaction? own) {
            _connection = connection;
            _session = session;
            _own = own;
        }

        public static async ValueTask<Scope> BeginAsync(
            DbConnection connection, ISqlStatementSession session, CancellationToken cancellationToken) {
            if (session.CurrentTransaction is null)
                return new Scope(connection, session,
                    await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));

            var scope = new Scope(connection, session, null);
            await scope.SendAsync("SAVEPOINT " + Savepoint, cancellationToken).ConfigureAwait(false);
            return scope;
        }

        /// <summary>The transaction the statements of the scope run in.</summary>
        public DbTransaction Transaction => _own ?? _session.CurrentTransaction!;

        public DbCommand CreateCommand(string commandText) {
            var command = SqlKeyStatements.CreateCommand(_connection, _session, commandText);
            if (_own is not null) command.Transaction = _own;
            return command;
        }

        public async ValueTask CompleteAsync(CancellationToken cancellationToken) {
            _done = true;
            if (_own is not null) await _own.CommitAsync(cancellationToken).ConfigureAwait(false);
            else await SendAsync("RELEASE SAVEPOINT " + Savepoint, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask RollbackAsync(CancellationToken cancellationToken) {
            _done = true;
            if (_own is not null) {
                await _own.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            await SendAsync("ROLLBACK TO SAVEPOINT " + Savepoint, cancellationToken).ConfigureAwait(false);
            await SendAsync("RELEASE SAVEPOINT " + Savepoint, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync() {
            try {
                // A failure part way leaves the caller's transaction as it was before the write, so it can go on.
                if (!_done) await RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (DbException) {
                // The transaction is already failed or gone; the original exception is the one that matters.
            }
            finally {
                if (_own is not null) await _own.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async ValueTask SendAsync(string commandText, CancellationToken cancellationToken) {
            var command = CreateCommand(commandText);
            await using (command.ConfigureAwait(false)) {
                await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
