using System.ComponentModel;
using System.Data.Common;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

/// <summary>
/// The PostgreSQL setting the row-level security policies of tenant rows read (ADR-0190): registered by
/// <c>UsePostgreSql(…).EnforceTenantRows()</c>, it makes the scoped SQL session set <see cref="Name"/> to the current
/// tenant before its statements, <see cref="SystemValue"/> in the system scope and empty with neither, so the policy
/// <c>elarion_tenant_rows</c> lets the statement see the tenant's rows, every row, or none. A connection that a pooler
/// shares between clients is refused, because the setting belongs to the database session (ADR-0321).
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlTenantRowsSetting {
    /// <summary>The name of the setting.</summary>
    public const string Name = "elarion.tenant";

    /// <summary>The value of the setting in the system scope: every tenant's rows.</summary>
    public const string SystemValue = "*";

    private readonly Func<DbConnection, int> _serverProcess;

    /// <summary>The setting on a database whose driver knows which server process answered a login.</summary>
    /// <param name="serverProcess">
    /// The id of the server process that answered the login of an open connection, which the driver keeps.
    /// </param>
    public SqlTenantRowsSetting(Func<DbConnection, int> serverProcess) {
        _serverProcess = serverProcess;
    }

    /// <summary>
    /// The value of the setting for <paramref name="tenant"/>: <see cref="SystemValue"/> in the system scope, the tenant,
    /// else empty. A tenant whose id is the system value is refused.
    /// </summary>
    /// <param name="tenant">The tenant context, or <see langword="null"/>.</param>
    public static string ValueOf(ITenantContext? tenant) {
        if (tenant is null) return "";

        if (tenant.IsSystemScope) return SystemValue;

        var id = tenant.TenantId;
        if (id == SystemValue)
            throw new TenantScopeViolationException(
                $"The tenant id '{SystemValue}' is the system scope's value of {Name}; it cannot name a tenant.");

        return id ?? "";
    }

    /// <summary>What a connection is told that does not lead to one session of the server.</summary>
    public static InvalidOperationException NotOneSession() {
        return new InvalidOperationException(
            "EnforceTenantRows() refuses this database connection, because a connection pooler or another proxy stands " +
            "between it and PostgreSQL. The tenant is a setting of the database session (" + Name + "). A pooler in " +
            "transaction mode gives each transaction another session, where the tenant of another client, or the system " +
            "scope, may still be set. Use a connection string that names the PostgreSQL server itself. See " +
            "https://elarion.wimmesberger.dev/docs/capabilities/multi-tenancy#behind-a-connection-pooler.");
    }

    /// <summary>Sets the setting to <paramref name="value"/> for the session of <paramref name="connection"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// Something stands between the connection and the server; nothing was set.
    /// </exception>
    internal async ValueTask ApplyAsync(DbConnection connection, SqlSession session, string value,
        CancellationToken cancellationToken) {
        var command = CreateCommand(connection, session.CurrentTransaction, value);
        await using (command.ConfigureAwait(false)) {
            if (await command.RunScalarAsync(session, cancellationToken).ConfigureAwait(false) is null) throw NotOneSession();
        }
    }

    /// <summary>The synchronous <see cref="ApplyAsync"/>.</summary>
    internal void Apply(DbConnection connection, DbTransaction? transaction, string value) {
        using var command = CreateCommand(connection, transaction, value);
        SqlPositionalParameters.Apply(command);
        if (command.ExecuteScalar() is null) throw NotOneSession();
    }

    /// <summary>Empties the setting before the connection goes back to the pool; a failure leaves it to the pool's reset.</summary>
    internal async ValueTask ResetBeforeReturnAsync(DbConnection connection) {
        if (connection.State != System.Data.ConnectionState.Open) return;

        try {
            // Through a pooler it sets nothing, and there is nothing to empty: none was set.
            var command = CreateCommand(connection, null, "");
            await using (command.ConfigureAwait(false)) {
                await command.RunNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (DbException) {
            // The connection is unusable; the pool discards it or resets it on its next use.
        }
    }

    private DbCommand CreateCommand(DbConnection connection, DbTransaction? transaction, string value) {
        // Session-level (is_local false): it lasts past the transaction, which a rollback takes back, and the session sets
        // it again then. That holds only while every statement of the connection reaches one server process, so the
        // statement compares the process it runs in with the one that answered the login. PostgreSQL names its own there; a
        // pooler makes one up. Where they differ it sets nothing and answers no row (ADR-0321). In the same statement, so
        // the check costs no round trip and no value is left behind in a session of somebody else.
        // Bound parameters: the value is the tenant id, never spliced into the text.
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT set_config('" + Name
                              + "', @elarion_tenant, false) WHERE pg_backend_pid() = @elarion_process";
        var tenant = command.CreateParameter();
        tenant.ParameterName = "elarion_tenant";
        tenant.Value = value;
        command.Parameters.Add(tenant);
        var process = command.CreateParameter();
        process.ParameterName = "elarion_process";
        process.Value = _serverProcess(connection);
        command.Parameters.Add(process);
        return command;
    }
}
