using System.Data;
using System.Data.Common;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

/// <summary>
/// The insert from a query (ADR-0250), on any <see cref="ISqlStatementSession"/>: the rows of the caller's query are
/// inserted into the record's table in one statement, without leaving the database. The query is the caller's SQL, its
/// interpolated values bound as parameters; the tier writes the column lists, the conflict clause and the tenant around
/// it.
/// </summary>
/// <remarks>
/// <para>
/// Columns match by name: every column an insert of one row writes takes the query's output column of the same name,
/// whatever the order. An output column the record does not write is ignored; one the query lacks fails the statement
/// with the database's error. A value is assigned as it is, without a conversion of the tier's.
/// </para>
/// <para>
/// The rows of a <see cref="SqlTenantScopedAttribute">[SqlTenantScoped]</see> record are written in the session's
/// current tenant, whatever the query answers for the tenant column. The system scope has no current tenant and is
/// refused.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Publish an import table in one short transaction: every new sku is inserted, an existing one keeps its row.
/// var added = await db.InsertMissingFromAsync&lt;StockLevel&gt;(
///     $"SELECT sku, quantity, price_cents FROM {ImportLine.Table} WHERE import_id = {importId}", ct);
/// </code>
/// </example>
public static class SqlInsertFromExtensions {
    /// <summary>
    /// Inserts the rows <paramref name="query"/> answers into the table of <typeparamref name="T"/> and answers how many.
    /// A row that violates a constraint fails the statement, and no row is stored.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="query">The query whose output columns are named like the record's columns.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <exception cref="ArgumentException">The query is empty; before anything is sent.</exception>
    /// <exception cref="TenantScopeViolationException">
    /// The record is tenant-scoped, and the session has no tenant or runs in the system scope; before anything is sent.
    /// </exception>
    public static Task<long> InsertFromAsync<T>(
        this ISqlStatementSession session, SqlStatement query, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return ExecuteAsync<T>(session, query, SqlInsertFromTexts.Suffix, cancellationToken);
    }

    /// <inheritdoc cref="InsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<long> InsertFromAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler query,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.InsertFromAsync<T>(new SqlStatement(query), cancellationToken);
    }

    /// <summary>
    /// Inserts the rows <paramref name="query"/> answers whose key the table of <typeparamref name="T"/> does not hold,
    /// and answers how many. A row with a stored key leaves the stored row as it is; a key the query answers more than
    /// once is inserted once. A violation of another constraint fails the statement.
    /// </summary>
    /// <inheritdoc cref="InsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<long> InsertMissingFromAsync<T>(
        this ISqlStatementSession session, SqlStatement query, CancellationToken cancellationToken = default)
        where T : ISqlKeyConflictRecord<T> {
        return ExecuteAsync<T>(session, query, T.InsertMissingFromSuffix, cancellationToken);
    }

    /// <inheritdoc cref="InsertMissingFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<long> InsertMissingFromAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler query,
        CancellationToken cancellationToken = default)
        where T : ISqlKeyConflictRecord<T> {
        return session.InsertMissingFromAsync<T>(new SqlStatement(query), cancellationToken);
    }

    /// <summary>
    /// Inserts the rows <paramref name="query"/> answers whose key is new, writes the columns <c>UpsertAsync</c> writes to
    /// the rows whose key exists, and answers how many rows it inserted or updated. A key the query answers more than once
    /// fails the statement on PostgreSQL ("cannot affect row a second time"). A key another tenant's row holds is skipped
    /// and not counted.
    /// </summary>
    /// <inheritdoc cref="InsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<long> UpsertFromAsync<T>(
        this ISqlStatementSession session, SqlStatement query, CancellationToken cancellationToken = default)
        where T : ISqlUpsertableRecord<T> {
        return ExecuteAsync<T>(session, query, T.UpsertFromSuffix, cancellationToken);
    }

    /// <inheritdoc cref="UpsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<long> UpsertFromAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler query,
        CancellationToken cancellationToken = default)
        where T : ISqlUpsertableRecord<T> {
        return session.UpsertFromAsync<T>(new SqlStatement(query), cancellationToken);
    }

    /// <summary>
    /// Inserts the rows <paramref name="query"/> answers, as
    /// <see cref="InsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/> does, and answers the
    /// inserted rows as stored, with the values the database assigned; in the order the database returns them.
    /// </summary>
    /// <inheritdoc cref="InsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static async Task<List<T>> InsertFromReturningAsync<T>(
        this ISqlStatementSession session, SqlStatement query, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        var statement = Compose<T>(session, query, SqlInsertFromTexts.Suffix + T.InsertFromTexts.Returning);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, statement);
            await using (command.ConfigureAwait(false)) {
                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    var mapper = T.SqlMapper;
                    var rows = new List<T>();
                    // The generated RETURNING lists the record's columns in declaration order.
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        rows.Add(mapper.ReadInColumnOrder(reader));

                    return rows;
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc cref="InsertFromReturningAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<List<T>> InsertFromReturningAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler query,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.InsertFromReturningAsync<T>(new SqlStatement(query), cancellationToken);
    }

    private static async Task<long> ExecuteAsync<T>(
        ISqlStatementSession session, SqlStatement query, string suffix, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var statement = Compose<T>(session, query, suffix);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = CreateCommand(connection, session, statement);
            await using (command.ConfigureAwait(false)) {
                return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // Everything that refuses the call is here, before the connection is asked for.
    private static SqlStatement Compose<T>(ISqlStatementSession session, SqlStatement query, string suffix)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.Text))
            throw new ArgumentException("An insert from a query needs a query; this one is empty.", nameof(query));

        return T.InsertFromTexts.Compose(query, CurrentTenant<T>(session), suffix);
    }

    private static object? CurrentTenant<T>(ISqlStatementSession session) where T : ISqlRecord<T> {
        if (SqlTenantRows.For<T>(session) is not { } tenant) return null;

        return tenant.Tenant ?? throw new TenantScopeViolationException(
            $"An insert from a query into the tenant-scoped record '{typeof(T).Name}' ran in the system scope, which has no " +
            "current tenant to write the rows in. Enter one tenant with ITenantContext.Scope(id) per tenant, or write the " +
            "statement across tenants by hand (ADR-0250).");
    }

    private static DbCommand CreateCommand(
        DbConnection connection, ISqlStatementSession session, SqlStatement statement) {
        var command = statement.CreateCommandToRun(connection);
        if (session.CurrentTransaction is { } transaction) command.Transaction = transaction;

        return command;
    }
}
