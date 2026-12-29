using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

/// <summary>
/// The shared implementation of the key statements (ADR-0137). The generator emits, per keyed record, typed
/// extension methods on <see cref="ISqlSession"/> (<c>FindAsync(Order.ByKey(id))</c>, <c>UpdateAsync(order)</c>,
/// …) that call these methods with the record's statement text constants; application code calls those, never
/// these. Every statement runs on the session's connection and joins its transaction.
/// </summary>
/// <remarks>
/// <para>
/// Generic over the record and its key struct, resolved through the static abstract members of
/// <see cref="ISqlKeyedRecord{TSelf, TKey}"/>: no reflection, no boxing of the key, one statement text per record
/// and shape.
/// </para>
/// <para>
/// A statement by row of a versioned record that affects no row tells a changed row from a missing one with a
/// second statement on the same connection and transaction: a row with the key means
/// <see cref="ErrorCodes.ConcurrencyConflict"/>, none means not found. The second round trip is on the failure path
/// only.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlKeyStatements {
    /// <summary>The message of the not-found error a statement by row returns.</summary>
    public const string NotFoundMessage = "The record does not exist.";

    /// <summary>The message of the conflict error a statement by row returns for a row that changed.</summary>
    public const string ConflictMessage = "The record was changed by someone else. Reload it and try again.";

    /// <summary>Loads the row with <paramref name="key"/>, or <see langword="null"/> when no row has it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T?> FindAsync<T, TKey>(
        ISqlStatementSession session, TKey key, string commandText, CancellationToken cancellationToken)
        where T : class, ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        var (found, row) = await FindCoreAsync<T, TKey>(session, key, commandText, cancellationToken)
            .ConfigureAwait(false);
        return found ? row : null;
    }

    /// <summary>The <see cref="FindAsync{T, TKey}"/> of a record that is a struct.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T?> FindValueAsync<T, TKey>(
        ISqlStatementSession session, TKey key, string commandText, CancellationToken cancellationToken)
        where T : struct, ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        var (found, row) = await FindCoreAsync<T, TKey>(session, key, commandText, cancellationToken)
            .ConfigureAwait(false);
        return found ? row : null;
    }

    /// <summary>
    /// Loads the row with <paramref name="key"/> when it is at <paramref name="expectedVersion"/>: the row, a
    /// conflict error when its version differs, a not-found error when no row has the key. One round trip; the
    /// version is compared in code.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<Result<T>> FindAsync<T, TKey, TVersion>(
        ISqlStatementSession session, TKey key, TVersion expectedVersion, string commandText,
        CancellationToken cancellationToken)
        where T : ISqlVersionedRecord<T, TKey, TVersion>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        var (found, row) = await FindCoreAsync<T, TKey>(session, key, commandText, cancellationToken)
            .ConfigureAwait(false);
        if (!found) return NotFound();

        return T.HasVersion(row!, expectedVersion) ? Result<T>.Success(row!) : Conflict();
    }

    /// <summary>
    /// Loads the row with <paramref name="key"/> and holds it with <paramref name="mode"/> until the session's
    /// transaction ends, or answers <see langword="null"/> when no row has it (ADR-0151).
    /// </summary>
    /// <param name="session">The session; it must have a transaction.</param>
    /// <param name="key">The key of the row.</param>
    /// <param name="mode">The row lock strength.</param>
    /// <param name="commandText">The find by key; PostgreSQL gets the mode's clause appended.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T?> FindLockedAsync<T, TKey>(
        ISqlStatementSession session, TKey key, RowLockMode mode, string commandText, CancellationToken cancellationToken)
        where T : class, ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        var lockedText = LockedFind<T>.Text(session, mode, commandText);
        var (found, row) = await FindCoreAsync<T, TKey>(session, key, lockedText, cancellationToken)
            .ConfigureAwait(false);
        return found ? row : null;
    }

    /// <summary>The <see cref="FindLockedAsync{T, TKey}"/> of a record that is a struct.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T?> FindValueLockedAsync<T, TKey>(
        ISqlStatementSession session, TKey key, RowLockMode mode, string commandText, CancellationToken cancellationToken)
        where T : struct, ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        var lockedText = LockedFind<T>.Text(session, mode, commandText);
        var (found, row) = await FindCoreAsync<T, TKey>(session, key, lockedText, cancellationToken)
            .ConfigureAwait(false);
        return found ? row : null;
    }

    /// <summary>
    /// Loads the row with <paramref name="key"/>, holds it with <paramref name="mode"/> until the session's
    /// transaction ends, and compares its version with <paramref name="expectedVersion"/>: the row, a conflict error
    /// when its version differs, a not-found error when no row has the key. A row of another version stays locked
    /// until the transaction ends.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<Result<T>> FindLockedAsync<T, TKey, TVersion>(
        ISqlStatementSession session, TKey key, TVersion expectedVersion, RowLockMode mode, string commandText,
        CancellationToken cancellationToken)
        where T : ISqlVersionedRecord<T, TKey, TVersion>
        where TKey : struct {
        var lockedText = LockedFind<T>.Text(session, mode, commandText);
        var (found, row) = await FindCoreAsync<T, TKey>(session, key, lockedText, cancellationToken)
            .ConfigureAwait(false);
        if (!found) return NotFound();

        return T.HasVersion(row!, expectedVersion) ? Result<T>.Success(row!) : Conflict();
    }

    /// <summary>
    /// Deletes the row with <paramref name="key"/> whatever its version; answers whether a row was deleted. A
    /// missing row is not an error.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<bool> DeleteAsync<T, TKey>(
        ISqlStatementSession session, TKey key, string commandText, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                T.BindKey(command, in key);
                SqlTenantRows.For<T>(session)?.Apply(command);
                return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false) > 0;
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes the stored row when it is at the version of <paramref name="row"/>: success, a conflict error when
    /// the stored row has another version, a not-found error when no row has the key.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<Result> DeleteAsync<T, TKey, TVersion>(
        ISqlStatementSession session, T row, string commandText, string existsCommandText,
        CancellationToken cancellationToken)
        where T : ISqlVersionedRecord<T, TKey, TVersion>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(row);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            int affected;
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                T.BindKeyAndVersion(command, row);
                SqlTenantRows.For<T>(session)?.Apply(command);
                affected = await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
            }

            if (affected > 0) return Result.Success();

            return await ExistsAsync<T, TKey>(connection, session, T.KeyOf(row), existsCommandText, cancellationToken)
                .ConfigureAwait(false)
                ? AppError.Conflict(ConflictMessage, ErrorCodes.ConcurrencyConflict)
                : AppError.NotFound(NotFoundMessage);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes every column of <paramref name="row"/> that is neither part of the key nor generated to the stored row
    /// when it is at the row's version, increments a numeric version, and returns the row as stored: a conflict error
    /// when the stored row has another version, a not-found error when no row has the key.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="row">The row as the handler read and changed it.</param>
    /// <param name="commandText">The update, with the version predicate and <c>RETURNING</c> every column.</param>
    /// <param name="existsCommandText">The statement that tells a changed row from a missing one.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<Result<T>> UpdateAsync<T, TKey, TVersion>(
        ISqlStatementSession session, T row, string commandText, string existsCommandText,
        CancellationToken cancellationToken)
        where T : ISqlVersionedRecord<T, TKey, TVersion>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(row);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                T.BindUpdateParameters(command, row);
                SqlTenantRows.For<T>(session)?.Apply(command);
                var (found, stored) = await ReadSingleAsync<T>(command, session, cancellationToken).ConfigureAwait(false);
                if (found) return stored!;
            }

            return await ExistsAsync<T, TKey>(connection, session, T.KeyOf(row), existsCommandText, cancellationToken)
                .ConfigureAwait(false)
                ? Conflict()
                : NotFound();
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes every column of <paramref name="row"/> that is neither part of the key nor generated to the row with
    /// its key, whatever was written since the row was read, and returns the row as stored; a not-found error when
    /// no row has the key.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="row">The row to write.</param>
    /// <param name="commandText">The update by key.</param>
    /// <param name="returnsRow">Whether <paramref name="commandText"/> ends in <c>RETURNING</c> every column; when it
    /// does not, the row as stored is <paramref name="row"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<Result<T>> OverwriteAsync<T, TKey>(
        ISqlStatementSession session, T row, string commandText, bool returnsRow, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(row);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                T.BindUpdateParameters(command, row);
                SqlTenantRows.For<T>(session)?.Apply(command);
                if (returnsRow) {
                    var (found, stored) = await ReadSingleAsync<T>(command, session, cancellationToken).ConfigureAwait(false);
                    return found ? Result<T>.Success(stored!) : NotFound();
                }

                return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false) > 0
                    ? Result<T>.Success(row)
                    : NotFound();
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Inserts <paramref name="row"/>, or, when a row with its key exists, writes every column that is not part of the
    /// key to it; returns the row as stored.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="row">The row to store.</param>
    /// <param name="commandText">The insert with <c>ON CONFLICT (key) DO UPDATE</c>.</param>
    /// <param name="returnsRow">Whether <paramref name="commandText"/> ends in <c>RETURNING</c> every column.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T> UpsertAsync<T, TKey>(
        ISqlStatementSession session, T row, string commandText, bool returnsRow, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(row);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                T.BindInsertParameters(command, row);
                SqlTenantRows.For<T>(session)?.Apply(command);
                if (!returnsRow) {
                    var affected = await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
                    // A tenant-scoped upsert updates only a row of its own tenant (ADR-0190): none is the key of another's.
                    if (affected == 0 && T.Tenant is not null) throw OtherTenantsKey<T>();

                    return row;
                }

                // A record whose columns are all key columns upserts with DO NOTHING, which returns no row on
                // conflict: the stored row then equals the given one.
                var (found, stored) = await ReadSingleAsync<T>(command, session, cancellationToken).ConfigureAwait(false);
                if (!found && T.Tenant is not null) throw OtherTenantsKey<T>();

                return found ? stored! : row;
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Inserts <paramref name="row"/> unless a row with its key exists, and returns the row as stored with whether
    /// this call inserted it (ADR-0173): <c>INSERT … ON CONFLICT (key) DO NOTHING RETURNING</c>, then, when nothing was
    /// inserted, the find by key. A row that conflicts and is gone before the find is tried once more; a second miss
    /// throws, because only a row deleted twice in between, or a snapshot that cannot see a committed row (repeatable
    /// read), gets there.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="row">The row to insert.</param>
    /// <param name="insertText">The insert with <c>ON CONFLICT (key) DO NOTHING RETURNING</c> every column.</param>
    /// <param name="findText">The find by key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The row conflicted twice and could not be read either time.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<SqlInsertOrGet<T>> InsertOrGetAsync<T, TKey>(
        ISqlStatementSession session, T row, string insertText, string findText, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(row);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var key = T.KeyOf(row);
            for (var attempt = 0; attempt < 2; attempt++) {
                var command = CreateCommand(connection, session, insertText);
                await using (command.ConfigureAwait(false)) {
                    T.BindInsertParameters(command, row);
                    SqlTenantRows.For<T>(session)?.Apply(command);
                    var (inserted, stored) = await ReadSingleAsync<T>(command, session, cancellationToken).ConfigureAwait(false);
                    if (inserted) return new SqlInsertOrGet<T>(stored!, true);
                }

                var (found, existing) = await FindCoreAsync<T, TKey>(session, key, findText, cancellationToken)
                    .ConfigureAwait(false);
                if (found) return new SqlInsertOrGet<T>(existing!, false);
            }

            // A tenant-scoped record: the row with the key belongs to another tenant (ADR-0190).
            if (T.Tenant is not null) throw OtherTenantsKey<T>();

            throw new InvalidOperationException(
                "InsertOrGetAsync found a row with the key when it inserted, and none when it read, twice; the row is "
                + "deleted concurrently, or the transaction's snapshot cannot see it (repeatable read).");
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Assigns the values of <paramref name="assignments"/> to the row with <paramref name="key"/>, increments a
    /// numeric version, and answers whether the row existed. Nothing is compared: the key alone was given.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="key">The key of the row.</param>
    /// <param name="assignments">The columns and their values; at least one, each column once.</param>
    /// <param name="prefix">The statement up to its assignments (<c>UPDATE orders SET </c>).</param>
    /// <param name="suffix">The statement after its assignments: a version increment and the key predicate.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ArgumentException">No assignment is given, one is a default value, or a column is assigned
    /// twice; raised before any statement is sent.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<bool> UpdateAsync<T, TKey>(
        ISqlStatementSession session, TKey key, IReadOnlyList<SqlAssignment<T>> assignments, string prefix, string suffix,
        CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        var commandText = ComposeAssignments<T, TKey>(assignments, prefix, suffix);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                BindAssignments<T, TKey>(command, assignments);
                T.BindKey(command, in key);
                SqlTenantRows.For<T>(session)?.Apply(command);
                return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false) > 0;
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Assigns the values of <paramref name="assignments"/> to the stored row when it is at the version of
    /// <paramref name="row"/>, increments a numeric version, and returns the row as stored: a conflict error when the
    /// stored row has another version, a not-found error when no row has the key.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="row">The row as the handler read it; its key and version are used, nothing else.</param>
    /// <param name="assignments">The columns and their values; at least one, each column once.</param>
    /// <param name="prefix">The statement up to its assignments (<c>UPDATE orders SET </c>).</param>
    /// <param name="suffix">The statement after its assignments: a version increment, the key and version predicate,
    /// and <c>RETURNING</c> every column.</param>
    /// <param name="existsCommandText">The statement that tells a changed row from a missing one.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ArgumentException">No assignment is given, one is a default value, or a column is assigned
    /// twice; raised before any statement is sent.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<Result<T>> UpdateAsync<T, TKey, TVersion>(
        ISqlStatementSession session, T row, IReadOnlyList<SqlAssignment<T>> assignments, string prefix, string suffix,
        string existsCommandText, CancellationToken cancellationToken)
        where T : ISqlVersionedRecord<T, TKey, TVersion>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(row);
        var commandText = ComposeAssignments<T, TKey>(assignments, prefix, suffix);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                BindAssignments<T, TKey>(command, assignments);
                T.BindKeyAndVersion(command, row);
                SqlTenantRows.For<T>(session)?.Apply(command);
                var (found, stored) = await ReadSingleAsync<T>(command, session, cancellationToken).ConfigureAwait(false);
                if (found) return stored!;
            }

            return await ExistsAsync<T, TKey>(connection, session, T.KeyOf(row), existsCommandText, cancellationToken)
                .ConfigureAwait(false)
                ? Conflict()
                : NotFound();
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Loads the rows whose key columns hold one of <paramref name="keys"/>, ordered by the statement's <c>ORDER BY</c>
    /// list; a key no row has is left out, a key given twice yields its row once. No key, no statement (ADR-0157).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="keys">The keys.</param>
    /// <param name="statement">The record's rows-by-keys statement, or a foreign key's children-by-keys statement.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<List<T>> FindManyAsync<T, TKey>(
        ISqlStatementSession session, IEnumerable<TKey> keys, SqlKeysStatement<TKey> statement,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(statement);
        var set = SqlKeys<TKey>.From(keys);
        if (set.Count == 0) return [];

        return await FindManyCoreAsync<T, TKey>(session, set, statement, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the rows whose key columns hold one of <paramref name="keys"/> and holds them with <paramref name="mode"/>
    /// until the session's transaction ends, taking them in ascending key order, so that two commands that lock
    /// overlapping sets never wait for each other (ADR-0157, closing ADR-0151's several rows). Refused outside a
    /// transaction, also for no key; on SQLite the transaction's write lock holds the rows.
    /// </summary>
    /// <param name="session">The session; it must have a transaction.</param>
    /// <param name="keys">The keys.</param>
    /// <param name="mode">The row lock strength.</param>
    /// <param name="statement">The record's rows-by-keys statement.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<List<T>> FindManyLockedAsync<T, TKey>(
        ISqlStatementSession session, IEnumerable<TKey> keys, RowLockMode mode, SqlKeysStatement<TKey> statement,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(statement);
        // Checked up front, so that an empty set outside a transaction fails like a full one instead of passing.
        SqlSessionLocking.Clause(mode);
        SqlSessionLocking.EnsureLockable(session);
        var set = SqlKeys<TKey>.From(keys);
        if (set.Count == 0) return [];

        return await FindManyCoreAsync<T, TKey>(session, set, statement, mode, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<List<T>> FindManyCoreAsync<T, TKey>(
        ISqlStatementSession session, SqlKeys<TKey> keys, SqlKeysStatement<TKey> statement, RowLockMode? mode,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T>
        where TKey : struct {
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            // PostgreSQL takes one array per key column, so the text is one and its plan is cached; elsewhere the keys
            // expand into an IN list. A row lock appends the mode's clause on PostgreSQL only; on SQLite the
            // transaction's write lock holds every row (ADR-0151). The text is chosen before the command is created, so
            // the command listeners see it.
            var arrays = SqlProviderDetection.IsNpgsql(connection);
            var commandText = arrays
                ? mode is { } lockMode ? statement.LockedArrayCommandText(lockMode) : statement.ArrayCommandText
                : statement.ListCommandText(keys.Count);
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                if (arrays) statement.BindArrays(command, keys);
                else keys.BindList(command, statement);
                SqlTenantRows.For<T>(session)?.Apply(command);

                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await T.SqlMapper.ReadAllAsync(reader, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    internal static TenantScopeViolationException OtherTenantsKey<T>() {
        return new TenantScopeViolationException(
            $"A row of '{typeof(T).Name}' with the key belongs to another tenant: a statement of a tenant-scoped record " +
            "neither reads nor replaces it (ADR-0190).");
    }

    internal static AppError NotFound() {
        return AppError.NotFound(NotFoundMessage);
    }

    internal static AppError Conflict() {
        return AppError.Conflict(ConflictMessage, ErrorCodes.ConcurrencyConflict);
    }

    private static async ValueTask<(bool Found, T? Row)> FindCoreAsync<T, TKey>(
        ISqlStatementSession session, TKey key, string commandText, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                T.BindKey(command, in key);
                SqlTenantRows.For<T>(session)?.Apply(command);
                return await ReadSingleAsync<T>(command, session, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    internal static async ValueTask<(bool Found, T? Row)> ReadSingleAsync<T>(
        DbCommand command, ISqlStatementSession? session, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
            .ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return (false, default);

            // Every caller runs a statement the record's generated code wrote: its columns come in declaration order.
            return (true, T.SqlMapper.ReadInColumnOrder(reader));
        }
    }

    internal static async ValueTask<bool> ExistsAsync<T, TKey>(
        DbConnection connection, ISqlStatementSession session, TKey key, string commandText,
        CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        var command = CreateCommand(connection, session, commandText);
        await using (command.ConfigureAwait(false)) {
            T.BindKey(command, in key);
            SqlTenantRows.For<T>(session)?.Apply(command);
            var value = await command.RunScalarAsync(session, cancellationToken).ConfigureAwait(false);
            return value is not null and not DBNull;
        }
    }

    internal static async ValueTask<bool> OpenAsync(DbConnection connection, CancellationToken cancellationToken) {
        // A caller-owned connection bridged with AsSqlSession may be closed: open it for the call and close it
        // afterwards, as the rest of the session surface does. The scoped session's connection is already open.
        if (connection.State != ConnectionState.Closed) return false;

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>A command with <paramref name="commandText"/> in the transaction of <paramref name="session"/>, if one is open.</summary>
    public static DbCommand CreateCommand(DbConnection connection, ISqlStatementSession session, string commandText) {
        var command = connection.CreateCommand();
        command.CommandText = commandText;
        if (session.CurrentTransaction is { } transaction) command.Transaction = transaction;

        SqlCommandListeners.Notify(command);
        return command;
    }

    internal static string ComposeAssignments<T, TKey>(
        IReadOnlyList<SqlAssignment<T>> assignments, string prefix, string suffix)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(assignments);
        if (assignments.Count == 0)
            throw new ArgumentException("A partial update assigns at least one column.", nameof(assignments));

        var builder = new StringBuilder(prefix, prefix.Length + suffix.Length + assignments.Count * 32);
        var first = true;
        for (var i = 0; i < assignments.Count; i++) {
            var column = assignments[i].Column;
            if (column < 0)
                throw new ArgumentException(
                    "A partial update was given a default SqlAssignment; create assignments with the record's Set class.",
                    nameof(assignments));

            // A flattened value object assigns a run of columns; two assignments overlap when their runs do.
            var end = column + assignments[i].Width;
            for (var j = 0; j < i; j++) {
                var other = assignments[j];
                if (other.Column < end && column < other.Column + other.Width) {
                    var twice = T.AssignableColumn(Math.Max(column, other.Column));
                    throw new ArgumentException(
                        $"A partial update assigns the column '{twice}' twice.", nameof(assignments));
                }
            }

            for (var offset = column; offset < end; offset++) {
                var name = T.AssignableColumn(offset);
                if (!first) builder.Append(", ");
                first = false;
                builder.Append(name).Append(" = @").Append(SqlParameterNames.Of(name));
            }
        }

        return builder.Append(suffix).ToString();
    }

    /// <summary>
    /// The find by key of one record with a row lock clause, composed once per record and mode: the record's find by key
    /// is one constant, so the cache needs no key but the record type.
    /// </summary>
    private static class LockedFind<T> {
        private static readonly string?[] Texts = new string?[4];

        public static string Text(ISqlStatementSession session, RowLockMode mode, string commandText) {
            var clause = SqlSessionLocking.Clause(mode);
            if (SqlSessionLocking.EnsureLockable(session) == SqlLockDialect.Sqlite) return commandText;

            // Two threads composing the same text at once store equal strings; the race is harmless.
            return Texts[(int)mode] ??= commandText + clause;
        }
    }

    internal static void BindAssignments<T, TKey>(DbCommand command, IReadOnlyList<SqlAssignment<T>> assignments)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        for (var i = 0; i < assignments.Count; i++) {
            var assignment = assignments[i];
            if (assignment.Values is { } values) {
                for (var offset = 0; offset < values.Length; offset++) {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = SqlParameterNames.Of(T.AssignableColumn(assignment.Column + offset));
                    parameter.Value = values[offset] ?? DBNull.Value;
                    assignment.ConfigureColumn?.Invoke(parameter, offset);
                    command.Parameters.Add(parameter);
                }

                continue;
            }

            var single = command.CreateParameter();
            single.ParameterName = SqlParameterNames.Of(T.AssignableColumn(assignment.Column));
            single.Value = assignment.Value ?? DBNull.Value;
            assignment.Configure?.Invoke(single);
            command.Parameters.Add(single);
        }
    }
}
