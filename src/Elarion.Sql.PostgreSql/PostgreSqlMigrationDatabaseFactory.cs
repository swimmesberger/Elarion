using Elarion.Migrations;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The PostgreSQL <see cref="IMigrationDatabaseFactory"/> that <c>AddElarionPostgreSql</c> registers: it captures
/// the central <see cref="NpgsqlDataSource"/> and the advisory-lock key chosen at provider registration, and
/// builds a <see cref="PostgreSqlMigrationDatabase"/> over the neutral options the neutral
/// <c>AddElarionMigrations</c> passes in — so migration wiring stays database-neutral and shares the one data
/// source with the access tier. With <paramref name="moduleRoles"/> (a host with module roles, ADR-0172)
/// the database gives each stream its module's role; with <paramref name="tenantRows"/> (a host that enforces tenant rows,
/// ADR-0190) it keeps the row-level security of the tenant-scoped tables.
/// </summary>
internal sealed class PostgreSqlMigrationDatabaseFactory(
    NpgsqlDataSource dataSource,
    long advisoryLockKey,
    PostgreSqlModuleRoleOptions? moduleRoles = null,
    IReadOnlyList<string>? modulesWithoutSchema = null,
    SqlTenantRowsSetting? tenantRows = null)
    : IMigrationDatabaseFactory {
    public IMigrationDatabase Create(MigrationOptions options, ILogger? logger) {
        return new PostgreSqlMigrationDatabase(dataSource, options, advisoryLockKey, logger, moduleRoles,
            modulesWithoutSchema, tenantRows);
    }
}
