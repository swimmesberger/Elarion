using System.Data.Common;
using System.Runtime.CompilerServices;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

// The upsert of many rows (ADR-0289, spec 0140). On PostgreSQL a list is one INSERT … SELECT … FROM unnest(…) with the
// conflict clause, whatever its length: PostgreSQL then finds a key twice by its own equality, locks the rows in the order
// of the key, and stores all or none. A stream, which has no arrays until it was read, and a record with an array column,
// which unnest would take apart, are copied into the staging table and moved with the same clause.
public static partial class SqlManyStatements {
    // PostgreSQL's cardinality_violation: ON CONFLICT DO UPDATE would affect one row a second time.
    private const string CardinalityViolation = "21000";

    /// <summary>
    /// Inserts the rows whose key is new and writes every column that is not part of the key to the rows whose key is
    /// stored, all or none, and answers how many rows it inserted and updated. No row sends no statement.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="rows">The rows.</param>
    /// <param name="orderBy">The order of the key, <c>ORDER BY code</c>, in which every such write locks its rows.</param>
    /// <param name="conflict">The conflict clause of the one-row upsert, <c>ON CONFLICT (code) DO UPDATE SET …</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ArgumentException">
    /// A key is given twice: raised before any statement is sent, or, when only the database takes two keys for equal, by
    /// the statement, which stores nothing.
    /// </exception>
    public static async ValueTask<int> UpsertManyAsync<T, TKey>(
        ISqlStatementSession session, IEnumerable<T> rows, string orderBy, string conflict,
        CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        var set = Distinct<T, TKey>(rows);
        if (set.Length == 0) return 0;

        var tenant = SqlTenantRows.For<T>(session);
        var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            if (CanUpsertInOneStatement<T>(connection)) {
                var clause = SqlStatement.Verbatim(orderBy + " " + conflict);
                // One statement is all or none by itself. A row another tenant holds is found by the count, after the
                // statement: only then is there something to undo.
                if (tenant is null)
                    return await UpsertListAsync(connection, session.CurrentTransaction, set, clause, null, true,
                        cancellationToken).ConfigureAwait(false);

                var scope = await Scope.BeginAsync(connection, session, cancellationToken).ConfigureAwait(false);
                await using (scope.ConfigureAwait(false)) {
                    var stored = await UpsertListAsync(connection, scope.Transaction, set, clause, tenant, true,
                        cancellationToken).ConfigureAwait(false);
                    if (stored < set.Length) throw SqlKeyStatements.OtherTenantsKey<T>();

                    await scope.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    return stored;
                }
            }

            var each = await Scope.BeginAsync(connection, session, cancellationToken).ConfigureAwait(false);
            await using (each.ConfigureAwait(false)) {
                var written = await connection.InsertManyAsync(set, " " + conflict, each.Transaction, cancellationToken, tenant)
                    .ConfigureAwait(false);
                if (tenant is not null && written < set.Length) throw SqlKeyStatements.OtherTenantsKey<T>();

                await each.CompleteAsync(cancellationToken).ConfigureAwait(false);
                return written;
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The <see cref="UpsertManyAsync{T, TKey}(ISqlStatementSession, IEnumerable{T}, string, string, CancellationToken)"/>
    /// of a stream, which it never holds. A stream that yields no row sends nothing.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="rows">The stream.</param>
    /// <param name="orderBy">The order of the key.</param>
    /// <param name="conflict">The conflict clause of the one-row upsert.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ArgumentException">The stream yields a key twice; nothing is stored.</exception>
    public static async ValueTask<int> UpsertManyAsync<T, TKey>(
        ISqlStatementSession session, IAsyncEnumerable<T> rows, string orderBy, string conflict,
        CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(rows);
        var tenant = SqlTenantRows.For<T>(session);
        var stream = rows.GetAsyncEnumerator(cancellationToken);
        await using (stream.ConfigureAwait(false)) {
            if (!await stream.MoveNextAsync().ConfigureAwait(false)) return 0;

            var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
            var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
            try {
                var scope = await Scope.BeginAsync(connection, session, cancellationToken).ConfigureAwait(false);
                await using (scope.ConfigureAwait(false)) {
                    long read;
                    int stored;
                    if (T.CopyIn is { } copy && copy.CanCopy(connection)) {
                        (read, stored) = await UpsertStagedAsync(connection, scope.Transaction, copy,
                            () => copy.CopyStreamAsync(connection, stream, tenant, true, cancellationToken),
                            SqlStatement.Verbatim(orderBy + " " + conflict), true, cancellationToken).ConfigureAwait(false);
                    }
                    else {
                        // The rows are written one by one, so a key twice would update in turn: the keys are compared here.
                        var keys = new HashSet<TKey>();
                        var distinct = DistinctAsync(stream, keys, cancellationToken).GetAsyncEnumerator(cancellationToken);
                        await using (distinct.ConfigureAwait(false)) {
                            await distinct.MoveNextAsync().ConfigureAwait(false);
                            stored = (int)await connection.InsertStreamAsync(distinct, " " + conflict, scope.Transaction, tenant,
                                cancellationToken).ConfigureAwait(false);
                            read = keys.Count;
                        }
                    }

                    if (tenant is not null && stored < read) throw SqlKeyStatements.OtherTenantsKey<T>();

                    await scope.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    return stored;
                }
            }
            finally {
                if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The upsert of a list with the caller's conflict clause (spec 0140, FR-008 to FR-010, FR-013).</summary>
    internal static async ValueTask<int> UpsertManyAsync<T>(
        ISqlStatementSession session, IEnumerable<T> rows, SqlStatement conflict, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(rows);
        EnsureConflictClause<T>(conflict);
        var set = rows as T[] ?? [.. rows];
        if (set.Length == 0) return 0;

        var tenant = SqlTenantRows.For<T>(session);
        var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!CanUpsertInOneStatement<T>(connection)) throw NoSetBasedUpsert<T>(connection);

        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            return await UpsertListAsync(connection, session.CurrentTransaction, set, conflict, tenant, false,
                cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The upsert of a stream with the caller's conflict clause.</summary>
    internal static async ValueTask<int> UpsertManyAsync<T>(
        ISqlStatementSession session, IAsyncEnumerable<T> rows, SqlStatement conflict, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(rows);
        EnsureConflictClause<T>(conflict);
        var tenant = SqlTenantRows.For<T>(session);
        var stream = rows.GetAsyncEnumerator(cancellationToken);
        await using (stream.ConfigureAwait(false)) {
            if (!await stream.MoveNextAsync().ConfigureAwait(false)) return 0;

            var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (T.CopyIn is not { } copy || !copy.CanCopy(connection)) throw NoSetBasedUpsert<T>(connection);

            var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
            try {
                return (await UpsertStagedAsync(connection, session.CurrentTransaction, copy,
                    () => copy.CopyStreamAsync(connection, stream, tenant, true, cancellationToken), conflict, false,
                    cancellationToken).ConfigureAwait(false)).Stored;
            }
            finally {
                if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    // One statement over arrays, or the staged copy for a record unnest cannot carry.
    private static async ValueTask<int> UpsertListAsync<T>(
        DbConnection connection, DbTransaction? transaction, T[] rows, SqlStatement conflict, SqlTenantStamp? tenant,
        bool byKey, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        if (T.InsertMany is not { ArrayCommandText: { } arrayText } arrays) {
            var copy = T.CopyIn!;
            return (await UpsertStagedAsync(connection, transaction, copy,
                () => copy.CopyStagedAsync(connection, rows, tenant, cancellationToken), conflict, byKey, cancellationToken)
                .ConfigureAwait(false)).Stored;
        }

        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            (SqlStatement.Verbatim(arrayText + " ") + conflict).ApplyTo(command);
            var values = command.Parameters.Count;
            arrays.BindArrays(command, rows);
            EnsureOwnNames(command.Parameters, values);
            tenant?.Apply(command);
            SqlCommandListeners.Notify(command);
            try {
                return await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbException exception) when (byKey && exception.SqlState == CardinalityViolation) {
                throw KeyTwice(exception);
            }
        }
    }

    private static async ValueTask<(long Copied, int Stored)> UpsertStagedAsync<T>(
        DbConnection connection, DbTransaction? transaction, SqlCopyIn<T> copy, Func<ValueTask<long>> copyStaged,
        SqlStatement conflict, bool byKey, CancellationToken cancellationToken) {
        var staging = copy.Staging ?? throw new NotSupportedException($"The COPY writer of {typeof(T)} has no staged copy.");
        try {
            return await staging.CopyAndMoveAsync(connection, copyStaged, conflict, transaction, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DbException exception) when (byKey && exception.SqlState == CardinalityViolation) {
            throw KeyTwice(exception);
        }
    }

    // The rows of a stream that stands on its first one.
    private static async IAsyncEnumerable<T> DistinctAsync<T, TKey>(
        IAsyncEnumerator<T> rows, HashSet<TKey> keys, [EnumeratorCancellation] CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        do {
            cancellationToken.ThrowIfCancellationRequested();
            if (!keys.Add(T.KeyOf(rows.Current))) throw KeyTwice(keys.Count);

            yield return rows.Current;
        } while (await rows.MoveNextAsync().ConfigureAwait(false));
    }

    // A record generated under the Npgsql provider has a COPY writer, and an insert over arrays unless it has an array
    // column: with the writer there is always one of the two.
    private static bool CanUpsertInOneStatement<T>(DbConnection connection) where T : ISqlRecord<T> {
        return T.CopyIn is { } copy && copy.CanCopy(connection);
    }

    private static void EnsureConflictClause<T>(SqlStatement conflict) where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(conflict);
        var text = conflict.Text;
        if (!text.Contains("ON CONFLICT", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "An upsert with a clause of its own needs the clause from ON CONFLICT on, such as "
                + "'ON CONFLICT (email) DO UPDATE SET name = EXCLUDED.name'.", nameof(conflict));

        // As ELSQL068 judges a statement over a tenant-scoped table: one that never names the column is not scoped.
        if (T.Tenant is { } tenant && text.Contains("DO UPDATE", StringComparison.OrdinalIgnoreCase)
                                   && !text.Contains(tenant.Column, StringComparison.OrdinalIgnoreCase))
            throw new TenantScopeViolationException(
                $"The conflict clause updates rows of the tenant-scoped record '{typeof(T).Name}' and never names its tenant "
                + $"column '{tenant.Column}': name it in the conflict target, or end the clause with WHERE "
                + $"<table>.{tenant.Column} = EXCLUDED.{tenant.Column} (ADR-0190).");
    }

    // A column named like a value of the clause (p0) would bind one of the two for both.
    private static void EnsureOwnNames(DbParameterCollection parameters, int values) {
        for (var i = 0; i < values; i++)
            for (var j = values; j < parameters.Count; j++)
                if (string.Equals(parameters[i].ParameterName, parameters[j].ParameterName, StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException(
                        $"The column '{parameters[j].ParameterName}' is named like a value of the conflict clause; write the "
                        + "clause without values.");
    }

    private static NotSupportedException NoSetBasedUpsert<T>(DbConnection connection) {
        var reason = SqlProviderDetection.IsNpgsql(connection)
            ? $"'{typeof(T).Name}' was generated without [assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]"
            : $"{(SqlProviderDetection.IsSqlite(connection) ? "SQLite" : connection.GetType().Name)} has no set-based upsert "
              + "of many rows";
        return new NotSupportedException(
            $"UpsertManyAsync with a conflict clause runs on PostgreSQL only: {reason}. InsertManyAsync(rows, \" ON CONFLICT "
            + "…\") applies the clause to each row in turn, and UpsertManyAsync(rows) of a record with a key matches on the key.");
    }

    private static ArgumentException KeyTwice(DbException exception) {
        return new ArgumentException(
            "The database takes the keys of two of the rows for equal, and one write updates a stored row once; keep the row "
            + "that should win. Nothing was stored.", "rows", exception);
    }
}
