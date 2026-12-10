using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The statements that bring a connection's role in line with the code that runs now (ADR-0172), shared by the scoped
/// session and the one-shot sessions: inside a transaction <c>SET LOCAL ROLE</c>, which the end of the transaction takes
/// back; outside one <c>SET ROLE</c>, which stays on the connection until <c>RESET ROLE</c>.
/// </summary>
internal static class SqlSessionRoleStatements {
    /// <summary>The statement that switches from <paramref name="current"/> to <paramref name="role"/>, or null when equal.</summary>
    /// <param name="role">The quoted role to take on; <see langword="null"/> is the login's own.</param>
    /// <param name="current">The role in force; <see langword="null"/> is the login's own.</param>
    /// <param name="inTransaction">Whether a transaction is open on the connection.</param>
    public static string? Switch(string? role, string? current, bool inTransaction) {
        if (string.Equals(role, current, StringComparison.Ordinal)) return null;

        if (inTransaction) return role is null ? "SET LOCAL ROLE NONE" : "SET LOCAL ROLE " + role;

        return role is null ? "RESET ROLE" : "SET ROLE " + role;
    }

    public static async ValueTask ExecuteAsync(DbConnection connection, DbTransaction? transaction, string statement,
        CancellationToken cancellationToken) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resets a role set outside a transaction before the connection goes back to the pool, so the next borrower starts
    /// as the login; a connection that fails here is unusable and the pool discards it.
    /// </summary>
    public static async ValueTask ResetBeforeReturnAsync(DbConnection connection) {
        if (connection.State != System.Data.ConnectionState.Open) return;

        try {
            await ExecuteAsync(connection, null, "RESET ROLE", CancellationToken.None).ConfigureAwait(false);
        }
        catch (DbException) {
            // The connection is unusable; the pool's own reset on its next use ends the role as well.
        }
    }
}

/// <summary>
/// A database handle that knows the roles its sessions take on (ADR-0172): the framework's own handles over a data source
/// carry the host's <see cref="ISqlSessionRoles"/>, so a one-shot session opened from them
/// (<see cref="SqlDatabaseExtensions.OpenSessionAsync"/>, <see cref="SqlDatabaseExtensions.BeginTransactionAsync(ISqlDatabase, System.Data.IsolationLevel?, CancellationToken)"/>)
/// switches roles as the scoped session does.
/// </summary>
internal interface ISqlDatabaseRoles {
    /// <summary>The roles, or <see langword="null"/> on a host that does not enforce module boundaries.</summary>
    ISqlSessionRoles? Roles { get; }
}

internal static class SqlDatabaseRoles {
    public static ISqlSessionRoles? Of(object database) {
        return (database as ISqlDatabaseRoles)?.Roles;
    }
}
