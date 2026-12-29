using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

/// <summary>
/// The rows of the current tenant of a <see cref="SqlTenantScopedAttribute">[SqlTenantScoped]</see> record (ADR-0191), the
/// generated <c>Project.TenantRows</c>: <c>FindManyAsync</c> loads them, <c>DeleteManyAsync</c> deletes them, and
/// <see cref="Select"/> is the statement that reads them, to page or to narrow. Each statement ends with the tenant
/// predicate, bound to the session's tenant. The system scope has no current tenant and is refused: there a statement
/// over the tenant's rows would otherwise read or delete every tenant's rows.
/// </summary>
/// <typeparam name="T">The record.</typeparam>
/// <example>
/// <code>
/// var projects = await db.FindManyAsync(Project.TenantRows, SqlOrderBy.Ascending(Project.SqlColumns.Name), ct);
/// var page = await db.QueryOffsetPageAsync(Project.TenantRows.Select(db), query, Sort, ct);
/// // Replace the tenant's rows in the request's unit of work: a failed insert keeps the old ones.
/// await db.DeleteManyAsync(Project.TenantRows, ct);
/// await db.InsertManyAsync(replacements, ct);
/// </code>
/// </example>
public sealed class SqlTenantRows<T> where T : ISqlRecord<T> {
    private const string Placeholder = "@" + SqlTenantColumn.ParameterName;
    private readonly string _selectPrefix;

    /// <summary>
    /// Creates the tenant rows of <typeparamref name="T"/> from the generated texts. Called by the generated record, not
    /// by application code.
    /// </summary>
    /// <param name="selectCommandText">The read of the tenant's rows, ending with <c>tenant_id = @elarion_tenant</c>.</param>
    /// <param name="deleteCommandText">The delete of the tenant's rows, ending with <c>tenant_id = @elarion_tenant</c>.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SqlTenantRows(string selectCommandText, string deleteCommandText) {
        ArgumentException.ThrowIfNullOrEmpty(selectCommandText);
        ArgumentException.ThrowIfNullOrEmpty(deleteCommandText);
        if (!selectCommandText.EndsWith(Placeholder, StringComparison.Ordinal)
            || !deleteCommandText.EndsWith(Placeholder, StringComparison.Ordinal))
            throw new ArgumentException($"The texts of the tenant rows end with the tenant parameter, '{Placeholder}'.");

        SelectCommandText = selectCommandText;
        DeleteCommandText = deleteCommandText;
        _selectPrefix = selectCommandText[..^Placeholder.Length];
    }

    /// <summary>The read of the tenant's rows: <c>SELECT … FROM projects WHERE tenant_id = @elarion_tenant</c>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string SelectCommandText { get; }

    /// <summary>The delete of the tenant's rows: <c>DELETE FROM projects WHERE tenant_id = @elarion_tenant</c>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string DeleteCommandText { get; }

    /// <summary>
    /// The statement that reads the current tenant's rows, <c>SELECT … FROM projects WHERE tenant_id = @p0</c> with the
    /// session's tenant bound: the statement a page reads (<c>QueryOffsetPageAsync</c>, <c>QueryKeysetPageAsync</c>), or
    /// the start of a narrower one (<c>$"{Project.TenantRows.Select(db)} AND name LIKE {pattern}"</c>).
    /// </summary>
    /// <param name="session">The session whose tenant the statement binds; run the statement on it.</param>
    /// <exception cref="TenantScopeViolationException">
    /// The session has no tenant, or runs in the system scope, which has no current tenant.
    /// </exception>
    public SqlStatement Select(ISqlStatementSession session) {
        ArgumentNullException.ThrowIfNull(session);
        var tenant = TenantOf(session, "read");
        return new SqlStatement([SqlSegment.OfLiteral(_selectPrefix), SqlSegment.OfValue(tenant)],
            _selectPrefix.Length + 4, 1);
    }

    /// <summary>The current tenant as the tenant column's value; throws without one and in the system scope.</summary>
    internal object TenantOf(ISqlStatementSession session, string verb) {
        if (T.Tenant is not { } column)
            throw new InvalidOperationException($"'{typeof(T).Name}' is not [SqlTenantScoped]; it has no tenant rows.");

        var context = session.TenantContext;
        if (context is { IsSystemScope: true })
            throw new TenantScopeViolationException(
                $"The current tenant's rows of '{typeof(T).Name}' were {verb} in the system scope, which has no current " +
                "tenant and never stands for every tenant here. Enter one tenant with ITenantContext.Scope(id), or write " +
                "the statement across tenants by hand (ADR-0191).");

        return SqlTenantRows.For(column, context, typeof(T)).Tenant ?? throw SqlTenantRows.NoTenant(typeof(T));
    }
}

/// <summary>
/// The statements of the current tenant's rows of a tenant-scoped record (ADR-0191), on any
/// <see cref="ISqlStatementSession"/>: <c>db.FindManyAsync(Project.TenantRows, ct)</c> and
/// <c>db.DeleteManyAsync(Project.TenantRows, ct)</c>. They run on the session's connection and join its transaction.
/// </summary>
public static class SqlTenantRowsExtensions {
    /// <summary>
    /// Loads every row of the current tenant with one statement that ends with the tenant predicate, in the order the
    /// database returns them: <c>db.FindManyAsync(Project.TenantRows, ct)</c>. A tenant without rows answers an empty
    /// list.
    /// </summary>
    /// <param name="session">The session; its tenant context names the tenant.</param>
    /// <param name="rows">The record's tenant rows, <c>Project.TenantRows</c>.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <exception cref="TenantScopeViolationException">
    /// The session has no tenant, or runs in the system scope, which has no current tenant: enter one tenant with
    /// <c>ITenantContext.Scope(id)</c>.
    /// </exception>
    public static ValueTask<List<T>> FindManyAsync<T>(
        this ISqlStatementSession session, SqlTenantRows<T> rows, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.FindManyAsync(rows, null, cancellationToken);
    }

    /// <summary>
    /// Loads every row of the current tenant in <paramref name="orderBy"/>'s order:
    /// <c>db.FindManyAsync(Project.TenantRows, SqlOrderBy.Ascending(Project.SqlColumns.Name), ct)</c>. A
    /// <see langword="null"/> order leaves it to the database. A list a caller pages through pages
    /// <see cref="SqlTenantRows{T}.Select"/> instead.
    /// </summary>
    /// <param name="session">The session; its tenant context names the tenant.</param>
    /// <param name="rows">The record's tenant rows, <c>Project.TenantRows</c>.</param>
    /// <param name="orderBy">The order of the rows, made of column tokens; <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <exception cref="TenantScopeViolationException">
    /// The session has no tenant, or runs in the system scope, which has no current tenant: enter one tenant with
    /// <c>ITenantContext.Scope(id)</c>.
    /// </exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<List<T>> FindManyAsync<T>(
        this ISqlStatementSession session, SqlTenantRows<T> rows, SqlOrderBy? orderBy,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(rows);
        var tenant = rows.TenantOf(session, "read");
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var commandText = orderBy is null ? rows.SelectCommandText : rows.SelectCommandText + " " + orderBy;
            var command = SqlKeyStatements.CreateCommand(connection, session, commandText);
            await using (command.ConfigureAwait(false)) {
                BindTenant(command, tenant);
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

    /// <summary>
    /// Deletes every row of the current tenant with one statement and answers how many it deleted:
    /// <c>db.DeleteManyAsync(Project.TenantRows, ct)</c>. Another tenant's rows are never touched, and the system scope is
    /// refused rather than read as every tenant. To replace the tenant's rows, delete them and insert the new ones in
    /// one unit of work: <c>DeleteManyAsync(Project.TenantRows, ct)</c>, then <c>InsertManyAsync(rows, ct)</c>.
    /// </summary>
    /// <param name="session">The session; its tenant context names the tenant.</param>
    /// <param name="rows">The record's tenant rows, <c>Project.TenantRows</c>.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <exception cref="TenantScopeViolationException">
    /// The session has no tenant, or runs in the system scope, which has no current tenant: enter one tenant with
    /// <c>ITenantContext.Scope(id)</c>.
    /// </exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<int> DeleteManyAsync<T>(
        this ISqlStatementSession session, SqlTenantRows<T> rows, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(rows);
        var tenant = rows.TenantOf(session, "deleted");
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = SqlKeyStatements.CreateCommand(connection, session, rows.DeleteCommandText);
            await using (command.ConfigureAwait(false)) {
                BindTenant(command, tenant);
                return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static void BindTenant(DbCommand command, object tenant) {
        var parameter = command.CreateParameter();
        parameter.ParameterName = SqlTenantColumn.ParameterName;
        parameter.Value = tenant;
        command.Parameters.Add(parameter);
    }
}
