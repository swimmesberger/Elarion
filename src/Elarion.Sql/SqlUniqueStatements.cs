using System.Collections.Concurrent;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Elarion.Abstractions;

namespace Elarion.Sql;

/// <summary>
/// The shared implementation of the writes that answer a unique violation as a declared error (ADR-0173). The
/// generator emits, per record with <see cref="SqlUniqueAttribute">[SqlUnique]</see>, typed extension methods that
/// call these with the record's mapped constraint names, and turn the position of the violated one into the error
/// case built from the row. Application code calls those, never these.
/// </summary>
/// <remarks>
/// <para>
/// Each method answers the value of the write and <c>-1</c>, or <see langword="default"/> and the position in the
/// constraint names of the one the statement violated. A violation of a constraint not named, and every other error,
/// is thrown as it was.
/// </para>
/// <para>
/// On PostgreSQL inside a transaction the statement is sent as
/// <c>SAVEPOINT elarion_unique; statement; RELEASE SAVEPOINT elarion_unique</c>, one round trip; after a mapped
/// violation <c>ROLLBACK TO SAVEPOINT</c> leaves the transaction usable, as if the statement had not been sent.
/// Without a transaction the failed statement aborts nothing else. SQLite rolls back only the failed statement, so it
/// needs no savepoint; its error names the index (<c>index 'name'</c>) or the table and columns, which the index's
/// columns are compared with on the failure path.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlUniqueStatements {
    private const string Savepoint = "elarion_unique";
    private const string SqliteMarker = "UNIQUE constraint failed: ";
    private static readonly ConcurrentDictionary<string, string> GuardedTexts = new(StringComparer.Ordinal);

    /// <summary>Inserts <paramref name="row"/> as <c>InsertAsync</c> does, answering a violation of <paramref name="constraints"/>.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<(T Row, int Violated)> InsertAsync<T>(
        ISqlStatementSession session, T row, string[] constraints, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(row);
        return await GuardAsync(session, constraints, T.InsertReturningCommandText ?? T.InsertCommandText, row,
            static (session, row, text, ct) => InsertCoreAsync(session, row, text, T.InsertReturningCommandText is not null, ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The upsert of <see cref="SqlKeyStatements.UpsertAsync{T, TKey}"/>, answering a violation of <paramref name="constraints"/>.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<(T Row, int Violated)> UpsertAsync<T, TKey>(
        ISqlStatementSession session, T row, string commandText, bool returnsRow, string[] constraints,
        CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(row);
        return await GuardAsync(session, constraints, commandText, (row, returnsRow),
            static (session, state, text, ct) => SqlKeyStatements.UpsertAsync<T, TKey>(session, state.row, text, state.returnsRow, ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The overwrite of <see cref="SqlKeyStatements.OverwriteAsync{T, TKey}"/>, answering a violation of <paramref name="constraints"/>.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<(Result<T> Result, int Violated)> OverwriteAsync<T, TKey>(
        ISqlStatementSession session, T row, string commandText, bool returnsRow, string[] constraints,
        CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(row);
        return await GuardAsync(session, constraints, commandText, (row, returnsRow),
            static (session, state, text, ct) => SqlKeyStatements.OverwriteAsync<T, TKey>(session, state.row, text, state.returnsRow, ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The update at the row's version of <see cref="SqlKeyStatements.UpdateAsync{T, TKey, TVersion}(ISqlStatementSession, T, string, string, CancellationToken)"/>,
    /// answering a violation of <paramref name="constraints"/>.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<(Result<T> Result, int Violated)> UpdateAsync<T, TKey, TVersion>(
        ISqlStatementSession session, T row, string commandText, string existsCommandText, string[] constraints,
        CancellationToken cancellationToken)
        where T : ISqlVersionedRecord<T, TKey, TVersion>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(row);
        return await GuardAsync(session, constraints, commandText, (row, existsCommandText),
            static (session, state, text, ct) =>
                SqlKeyStatements.UpdateAsync<T, TKey, TVersion>(session, state.row, text, state.existsCommandText, ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The insert-or-get of <see cref="SqlKeyStatements.InsertOrGetAsync{T, TKey}"/>, answering a violation of <paramref name="constraints"/>.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<(SqlInsertOrGet<T> Value, int Violated)> InsertOrGetAsync<T, TKey>(
        ISqlStatementSession session, T row, string insertText, string findText, string[] constraints,
        CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(row);
        return await GuardAsync(session, constraints, insertText, (row, findText),
            static (session, state, text, ct) => SqlKeyStatements.InsertOrGetAsync<T, TKey>(session, state.row, text, state.findText, ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a write whose text the caller composed, answering a violation of <paramref name="constraints"/>: behind a savepoint
    /// inside a transaction on PostgreSQL. For the framework's stores, whose statements no record's generator writes.
    /// </summary>
    public static async ValueTask<(TValue Value, int Violated)> GuardAsync<TState, TValue>(
        ISqlStatementSession session, string[] constraints, string commandText, TState state,
        Func<ISqlStatementSession, TState, string, CancellationToken, ValueTask<TValue>> run,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(constraints);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var savepoint = session.CurrentTransaction is not null && SqlProviderDetection.IsNpgsql(connection);
        try {
            var text = savepoint ? GuardedTexts.GetOrAdd(commandText, static text => $"SAVEPOINT {Savepoint}; {text}; RELEASE SAVEPOINT {Savepoint}") : commandText;
            return (await run(session, state, text, cancellationToken).ConfigureAwait(false), -1);
        }
        catch (DbException exception) {
            var violated = await ViolatedAsync(exception, connection, session, constraints, cancellationToken)
                .ConfigureAwait(false);
            if (violated < 0) throw;

            if (savepoint) {
                try {
                    var rollback = SqlKeyStatements.CreateCommand(connection, session, $"ROLLBACK TO SAVEPOINT {Savepoint}");
                    await using (rollback.ConfigureAwait(false)) {
                        await rollback.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (DbException) {
                    // The transaction cannot be recovered: the violation is the error the caller needs to see.
                    ExceptionDispatchInfo.Throw(exception);
                }
            }

            return (default!, violated);
        }
    }

    /// <summary>
    /// The position in <paramref name="constraints"/> of the constraint <paramref name="exception"/> reports violated,
    /// or <c>-1</c> when it is no unique violation or one of a constraint not named.
    /// </summary>
    internal static async ValueTask<int> ViolatedAsync(
        DbException exception, DbConnection connection, ISqlStatementSession session, string[] constraints,
        CancellationToken cancellationToken) {
        if (constraints.Length == 0) return -1;

        // PostgreSQL: unique_violation, with the constraint (or unique index) by name.
        if (exception.SqlState == "23505")
            return exception.Data["ConstraintName"] is string name ? Array.IndexOf(constraints, name) : -1;

        // SQLite: "UNIQUE constraint failed: index 'name'" for an index over an expression,
        // "UNIQUE constraint failed: table.a, table.b" otherwise.
        var message = exception.Message;
        var at = message.IndexOf(SqliteMarker, StringComparison.Ordinal);
        if (at < 0) return -1;

        var detail = message[(at + SqliteMarker.Length)..];
        if (detail.StartsWith("index '", StringComparison.Ordinal)) {
            var end = detail.IndexOf('\'', 7);
            return end < 0 ? -1 : Array.IndexOf(constraints, detail[7..end]);
        }

        var close = detail.LastIndexOf('\'');
        if (close >= 0) detail = detail[..close];

        string? table = null;
        var columns = new List<string>();
        foreach (var part in detail.Split(", ")) {
            var dot = part.IndexOf('.');
            if (dot <= 0) return -1;

            table ??= part[..dot];
            columns.Add(part[(dot + 1)..]);
        }

        if (table is null) return -1;

        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            for (var i = 0; i < constraints.Length; i++) {
                var command = SqlKeyStatements.CreateCommand(connection, session,
                    "SELECT m.tbl_name, i.name FROM sqlite_master m, pragma_index_info(m.name) i "
                    + "WHERE m.type = 'index' AND m.name = @name ORDER BY i.seqno");
                await using (command.ConfigureAwait(false)) {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "name";
                    parameter.Value = constraints[i];
                    command.Parameters.Add(parameter);
                    var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                        .ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false)) {
                        var position = 0;
                        var same = true;
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                            same &= string.Equals(reader.GetString(0), table, StringComparison.OrdinalIgnoreCase)
                                    && position < columns.Count
                                    && !reader.IsDBNull(1)
                                    && string.Equals(reader.GetString(1), columns[position], StringComparison.OrdinalIgnoreCase);
                            position++;
                        }

                        if (same && position == columns.Count) return i;
                    }
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }

        return -1;
    }

    private static async ValueTask<T> InsertCoreAsync<T>(
        ISqlStatementSession session, T row, string commandText, bool returnsRow, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var tenant = SqlTenantRows.For<T>(session);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = SqlKeyStatements.CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                T.BindInsertParameters(command, row);
                tenant?.Apply(command);
                if (!returnsRow) {
                    await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
                    return row;
                }

                var (found, stored) = await SqlKeyStatements.ReadSingleAsync<T>(command, session, cancellationToken)
                    .ConfigureAwait(false);
                return found ? stored! : throw new InvalidOperationException("The insert returned no row.");
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }
}
