using System.Data.Common;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// Brings the session connection in line with the code that runs now before each command of a context created on the
/// SQL session: its database role with the module code (ADR-0172) and its <c>elarion.tenant</c> setting with the tenant in
/// scope (ADR-0190). A context runs its commands on the connection itself, past the session's own statements, so it asks
/// the session to prepare the connection first. Attached when the host enforces module boundaries (an
/// <c>ISqlSessionRoles</c> is registered) or tenant rows (a <c>SqlTenantRowsSetting</c> is registered).
/// </summary>
internal sealed class SessionRoleCommandInterceptor(ISqlSessionEnlistment session) : DbCommandInterceptor {
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) {
        session.PrepareStatement();
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) {
        await session.PrepareStatementAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result) {
        session.PrepareStatement();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default) {
        await session.PrepareStatementAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result) {
        session.PrepareStatement();
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default) {
        await session.PrepareStatementAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }
}

/// <summary>
/// Resets a role (ADR-0172) and empties the tenant setting (ADR-0190) the session set on the connection before a context
/// closes a connection it opened itself, so the connection goes back to the pool as the login, with no tenant. Attached
/// with <see cref="SessionRoleCommandInterceptor"/>.
/// </summary>
internal sealed class SessionRoleConnectionInterceptor(ISqlSessionEnlistment session) : DbConnectionInterceptor {
    public override InterceptionResult ConnectionClosing(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result) {
        session.ReleaseConnection();
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionClosingAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result) {
        session.ReleaseConnection();
        return ValueTask.FromResult(result);
    }
}
