using System.Data.Common;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// Sets the tenant for row-level security (<c>elarion.tenant</c>, ADR-0190) on the session connection before each command
/// of a context created on the SQL session: a context runs its commands on the connection itself, past the session's own
/// statements, so it asks the session to prepare the connection first, in a transaction and outside one. Attached when the
/// host enforces tenant rows (a <c>SqlTenantRowsSetting</c> is registered).
/// </summary>
internal sealed class SessionStatementCommandInterceptor(ISqlSessionEnlistment session) : DbCommandInterceptor {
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
/// Sets the tenant for row-level security before EF Core takes the savepoint around <c>SaveChanges</c> in a transaction of
/// the session (ADR-0294). Set after it, by the first command of the save, the setting would be taken back when that save
/// fails, and the session would go on as if it stood: with the system scope around, on every tenant's rows.
/// </summary>
internal sealed class SessionStatementSavepointInterceptor(ISqlSessionEnlistment session) : DbTransactionInterceptor {
    public override InterceptionResult CreatingSavepoint(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) {
        // Suppressed: the replay of a savepoint the session took itself.
        if (!result.IsSuppressed) session.PrepareStatement();
        return result;
    }

    public override async ValueTask<InterceptionResult> CreatingSavepointAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default) {
        if (!result.IsSuppressed) await session.PrepareStatementAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }
}

/// <summary>
/// Empties the tenant setting the session made on the connection before a context closes a connection it opened itself
/// (ADR-0190), so the connection goes back to the pool with no tenant.
/// </summary>
internal sealed class SessionStatementConnectionInterceptor(ISqlSessionEnlistment session) : DbConnectionInterceptor {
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
