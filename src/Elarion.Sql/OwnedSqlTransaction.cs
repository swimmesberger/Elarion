using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The <see cref="ISqlTransaction"/> behind <see cref="SqlDatabaseExtensions.BeginTransactionAsync(ISqlDatabase, System.Data.IsolationLevel?, System.Threading.CancellationToken)"/>: owns both
/// the pooled connection and the transaction begun on it. Every session call enlists the transaction (it is the
/// <see cref="CurrentTransaction"/>); disposal without an explicit commit rolls back via ADO.NET's
/// dispose-uncommitted-transaction contract, then returns the connection. With <see cref="ISqlSessionRoles"/> (a host
/// that enforces module boundaries, ADR-0172) it takes on the role of the code that runs now with <c>SET LOCAL ROLE</c>
/// before each statement it hands the connection out for; the end of the transaction ends it.
/// </summary>
internal sealed class OwnedSqlTransaction(DbConnection connection, DbTransaction transaction, ISqlSessionRoles? roles = null)
    : ISqlTransaction {
    // The role SET LOCAL made the transaction's; null is the login's own, under which it began.
    private string? _role;

    public DbTransaction? CurrentTransaction => transaction;

    public ValueTask<DbConnection> GetConnectionAsync(CancellationToken cancellationToken = default) {
        return roles is null ? new ValueTask<DbConnection>(connection) : SwitchedAsync(cancellationToken);
    }

    private async ValueTask<DbConnection> SwitchedAsync(CancellationToken cancellationToken) {
        var role = roles!.CurrentRole();
        if (SqlSessionRoleStatements.Switch(role, _role, true) is { } statement) {
            await SqlSessionRoleStatements.ExecuteAsync(connection, transaction, statement, cancellationToken)
                .ConfigureAwait(false);
            _role = role;
        }

        return connection;
    }

    public ValueTask CommitAsync(CancellationToken cancellationToken = default) {
        return new ValueTask(transaction.CommitAsync(cancellationToken));
    }

    public ValueTask RollbackAsync(CancellationToken cancellationToken = default) {
        return new ValueTask(transaction.RollbackAsync(cancellationToken));
    }

    public async ValueTask DisposeAsync() {
        // Disposing an uncommitted DbTransaction rolls it back (the dispose == rollback contract, same as the
        // unit-of-work root scope); after a commit it is a no-op. The connection is returned afterwards.
        await transaction.DisposeAsync().ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }
}
