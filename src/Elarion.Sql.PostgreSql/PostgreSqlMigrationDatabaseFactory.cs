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
/// ADR-0190) it keeps the row-level security of the tenant-scoped tables. On a host that runs as a module
/// (<see cref="PostgreSqlModuleRoleOptions.RunAs"/>, spec 0089, FR-014) the data source's connections start with the
/// module's role, which <c>db migrate</c> creates and which <c>RESET ROLE</c> does not leave: the database then connects
/// by <paramref name="login"/>, the connection string without the start-up role, on a connection of its own.
/// <paramref name="runAs"/> is that module, or <see langword="null"/> where the services run as none, a database
/// command's among them, whose data source carries no start-up role.
/// </summary>
internal sealed class PostgreSqlMigrationDatabaseFactory(
    NpgsqlDataSource dataSource,
    long advisoryLockKey,
    PostgreSqlModuleRoleOptions? moduleRoles = null,
    IReadOnlyList<string>? modulesWithoutSchema = null,
    SqlTenantRowsSetting? tenantRows = null,
    string? runAs = null,
    PostgreSqlLoginConnection? login = null)
    : IMigrationDatabaseFactory {
    public IMigrationDatabase Create(MigrationOptions options, ILogger? logger) {
        if (runAs is { } module)
            return new PostgreSqlMigrationDatabase(
                login?.ConnectionString
                ?? throw new InvalidOperationException(RunAsModuleRole.HandedDataSource(module)),
                options, advisoryLockKey, logger, moduleRoles, modulesWithoutSchema, tenantRows, dataSource);

        return new PostgreSqlMigrationDatabase(dataSource, options, advisoryLockKey, logger, moduleRoles,
            modulesWithoutSchema, tenantRows);
    }
}
