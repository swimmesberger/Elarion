using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// Keeps the row-level security of tenant rows (ADR-0190) when <c>db migrate</c> ends: every table of a
/// <c>[SqlTenantScoped]</c> record the loaded assemblies registered (<see cref="SqlTenantTables"/>) gets row-level
/// security, forced so the table's owner is held to it too, and the policy <c>elarion_tenant_rows</c>, which lets a
/// statement see the rows of the tenant the setting <c>elarion.tenant</c> names, every row under <c>*</c> (the system
/// scope) and none without it. A table that no longer belongs to a scoped record loses the policy and its row-level
/// security. The migration session itself works in the system scope.
/// </summary>
/// <remarks>
/// A policy is created or replaced only when it is missing or its comment, which records the column and type it was
/// made for, differs: a migrate that changes nothing takes no lock on the tables. Each statement runs as the table's
/// owner, which the migrating login may take on (a module's role, ADR-0172), since only the owner may change its row
/// security.
/// </remarks>
internal sealed class TenantRowPolicyProvisioner(
    NpgsqlConnection connection,
    int commandTimeoutSeconds,
    ILogger logger) {
    /// <summary>The name of the policy on every tenant-scoped table.</summary>
    internal const string PolicyName = "elarion_tenant_rows";

    /// <summary>Sets the migration session's connection to the system scope: a migration sees every tenant's rows.</summary>
    public async Task EnterSystemScopeAsync(CancellationToken cancellationToken) {
        await ExecuteAsync(
            $"SELECT set_config('{SqlTenantRowsSetting.Name}', '{SqlTenantRowsSetting.SystemValue}', false)",
            cancellationToken);
    }

    /// <summary>Gives every registered table its policy and takes it off every other table that has one.</summary>
    public async Task ProvisionAsync(CancellationToken cancellationToken) {
        var wanted = new Dictionary<uint, (string Table, SqlTenantColumn Column)>();
        foreach (var (table, column) in SqlTenantTables.All) {
            var oid = await ScalarAsync<uint?>("SELECT to_regclass($1)::oid", cancellationToken, table);
            if (oid is null) {
                logger.LogWarning(
                    "The tenant-scoped table {Table} does not exist after the migration; it gets its row-level security " +
                    "on the first migrate that finds it.", table);
                continue;
            }

            wanted[oid.Value] = (table, column);
        }

        foreach (var (oid, (table, column)) in wanted) {
            var state = await StateAsync(oid, cancellationToken);
            var signature = Signature(column);
            if (state.RowSecurity && state.Forced && state.Comment == signature) continue;

            var policy = Policy(column);
            await AsOwnerAsync(state.Owner, [
                $"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY",
                $"ALTER TABLE {table} FORCE ROW LEVEL SECURITY",
                $"DROP POLICY IF EXISTS {PolicyName} ON {table}",
                $"CREATE POLICY {PolicyName} ON {table} USING ({policy}) WITH CHECK ({policy})",
                $"COMMENT ON POLICY {PolicyName} ON {table} IS '{signature}'"
            ], cancellationToken);
            logger.LogInformation("Row-level security per tenant on {Table}, by its column {Column}.", table, column.Column);
        }

        foreach (var (oid, table, owner) in await OthersAsync(wanted.Keys, cancellationToken)) {
            await AsOwnerAsync(owner, [
                $"DROP POLICY IF EXISTS {PolicyName} ON {table}",
                $"ALTER TABLE {table} NO FORCE ROW LEVEL SECURITY",
                $"ALTER TABLE {table} DISABLE ROW LEVEL SECURITY"
            ], cancellationToken);
            logger.LogInformation(
                "Took the row-level security per tenant off {Table} (oid {Oid}): no tenant-scoped record maps it.", table,
                oid);
        }
    }

    /// <summary>
    /// The policy's expression: every row in the system scope, else the rows whose tenant column is the setting's tenant,
    /// and none without a tenant (the comparison with null is never true).
    /// </summary>
    internal static string Policy(SqlTenantColumn column) {
        const string setting = "current_setting('" + SqlTenantRowsSetting.Name + "', true)";
        var cast = column.Kind switch {
            SqlTenantKind.Guid => "::uuid",
            SqlTenantKind.Int32 => "::integer",
            SqlTenantKind.Int64 => "::bigint",
            _ => ""
        };
        return $"{setting} = '{SqlTenantRowsSetting.SystemValue}' OR {column.Column} = "
               + $"(NULLIF(NULLIF({setting}, ''), '{SqlTenantRowsSetting.SystemValue}')){cast}";
    }

    private static string Signature(SqlTenantColumn column) {
        return ("elarion tenant rows v1: " + column.Column + " " + column.Kind).Replace("'", "''", StringComparison.Ordinal);
    }

    private async Task<(bool RowSecurity, bool Forced, string Owner, string? Comment)> StateAsync(uint oid,
        CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(
            $"""
             SELECT c.relrowsecurity, c.relforcerowsecurity, pg_get_userbyid(c.relowner)::text,
                    (SELECT obj_description(p.oid, 'pg_policy') FROM pg_policy p
                     WHERE p.polrelid = c.oid AND p.polname = '{PolicyName}')
             FROM pg_class c WHERE c.oid = @oid
             """, connection) { CommandTimeout = commandTimeoutSeconds };
        command.Parameters.Add(new NpgsqlParameter<uint> { ParameterName = "oid", TypedValue = oid, DataTypeName = "oid" });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    // The tables of the database that carry the policy and are no registered table's.
    private async Task<List<(uint Oid, string Table, string Owner)>> OthersAsync(IEnumerable<uint> wanted,
        CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(
            $"""
             SELECT c.oid, c.oid::regclass::text, pg_get_userbyid(c.relowner)::text
             FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
             WHERE p.polname = '{PolicyName}' AND NOT (c.oid = ANY(@wanted))
             """, connection) { CommandTimeout = commandTimeoutSeconds };
        command.Parameters.Add(new NpgsqlParameter<uint[]> {
            ParameterName = "wanted", TypedValue = [.. wanted], DataTypeName = "oid[]"
        });
        var others = new List<(uint, string, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            others.Add((reader.GetFieldValue<uint>(0), reader.GetString(1), reader.GetString(2)));
        return others;
    }

    // The statements in one transaction, as the table's owner unless the login is the owner or a superuser.
    private async Task AsOwnerAsync(string owner, IReadOnlyList<string> statements, CancellationToken cancellationToken) {
        var switchRole = !await ScalarAsync<bool>(
            "SELECT current_user = $1 OR (SELECT rolsuper FROM pg_roles WHERE rolname = current_user)",
            cancellationToken, owner);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (switchRole) await ExecuteAsync("SET LOCAL ROLE " + ModuleRoleNames.Quote(owner), cancellationToken);
        foreach (var statement in statements) await ExecuteAsync(statement, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task ExecuteAsync(string statement, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(statement, connection) { CommandTimeout = commandTimeoutSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<T> ScalarAsync<T>(string sql, CancellationToken cancellationToken, string parameter) {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = commandTimeoutSeconds };
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = parameter });
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is DBNull or null ? default! : (T)value;
    }
}
