using System.ComponentModel;
using System.Data.Common;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

/// <summary>
/// The PostgreSQL setting the row-level security policies of tenant rows read (ADR-0190): registered by
/// <c>UsePostgreSql(…).EnforceTenantRows()</c>, it makes the scoped SQL session set <see cref="Name"/> to the current
/// tenant before its statements, <see cref="SystemValue"/> in the system scope and empty with neither, so the policy
/// <c>elarion_tenant_rows</c> lets the statement see the tenant's rows, every row, or none.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlTenantRowsSetting {
    /// <summary>The name of the setting.</summary>
    public const string Name = "elarion.tenant";

    /// <summary>The value of the setting in the system scope: every tenant's rows.</summary>
    public const string SystemValue = "*";

    /// <summary>The one instance.</summary>
    public static readonly SqlTenantRowsSetting Instance = new();

    private SqlTenantRowsSetting() {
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

    /// <summary>The command that sets the setting to <paramref name="value"/> on <paramref name="connection"/>.</summary>
    internal static DbCommand CreateCommand(DbConnection connection, DbTransaction? transaction, string value) {
        // Session-level (is_local false): it lasts past the transaction, which a rollback takes back, and the session sets
        // it again then. A bound parameter: the value is the tenant id, never spliced into the text.
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT set_config('" + Name + "', @elarion_tenant, false)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "elarion_tenant";
        parameter.Value = value;
        command.Parameters.Add(parameter);
        return command;
    }

    /// <summary>Empties the setting before the connection goes back to the pool; a failure leaves it to the pool's reset.</summary>
    internal static async ValueTask ResetBeforeReturnAsync(DbConnection connection) {
        if (connection.State != System.Data.ConnectionState.Open) return;

        try {
            var command = CreateCommand(connection, null, "");
            await using (command.ConfigureAwait(false)) {
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (DbException) {
            // The connection is unusable; the pool discards it or resets it on its next use.
        }
    }
}
