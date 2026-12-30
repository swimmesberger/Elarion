using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Sql.Tenancy.Migrations;

/// <summary>
/// The tenant catalog's migration stream (ADR-0143, ADR-0160): the steps that create and change the catalog's tables,
/// in the catalog's set of steps, with a history of their own, <c>elarion_tenancy_schema_history</c>.
/// </summary>
internal static class TenantCatalogMigrations {
    /// <summary>The store, as messages name it.</summary>
    public const string StoreName = "The Elarion tenant catalog";

    /// <summary>The stream, registered once by <c>AddElarionTenantStores</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Tenancy",
        HistoryTableName = "elarion_tenancy_schema_history",
        Store = MigrationStore.Own,
        Scopes = [new MigrationStreamScope(typeof(TenantCatalogMigrations).Assembly, typeof(TenantCatalogMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the tenant catalog: <c>elarion_tenants</c>, one row per tenant that ever existed, and
/// <c>elarion_tenant_logins</c>, which tenants a login may enter; on PostgreSQL or SQLite.
/// </summary>
internal sealed class TenantCatalogTablesMigration : ICodeMigration {
    /// <summary>The version of the step that creates the catalog's tables.</summary>
    public const string TablesVersion = "1";

    /// <inheritdoc />
    public string Version => TablesVersion;

    /// <inheritdoc />
    public string Description => "Create the tenant catalog";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var sql = StoreDatabase.PostgreSqlOrSqlite(context.Connection, TenantCatalogMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE IF NOT EXISTS elarion_tenants (
                    tenant_id character varying(40) NOT NULL,
                    state character varying(16) NOT NULL,
                    location character varying(1024),
                    display_name character varying(256),
                    plan_position text,
                    created_at timestamp with time zone NOT NULL,
                    changed_at timestamp with time zone NOT NULL,
                    CONSTRAINT pk_elarion_tenants PRIMARY KEY (tenant_id),
                    CONSTRAINT ck_elarion_tenants_state CHECK (state IN ('Provisioning', 'Active', 'Suspended', 'Erased'))
                );
                CREATE TABLE IF NOT EXISTS elarion_tenant_logins (
                    login_id character varying(256) NOT NULL,
                    tenant_id character varying(40) NOT NULL,
                    CONSTRAINT pk_elarion_tenant_logins PRIMARY KEY (login_id, tenant_id),
                    CONSTRAINT fk_elarion_tenant_logins_tenant FOREIGN KEY (tenant_id) REFERENCES elarion_tenants (tenant_id)
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_tenant_logins_tenant ON elarion_tenant_logins (tenant_id);
                """,
            _ =>
                """
                CREATE TABLE IF NOT EXISTS elarion_tenants (
                    tenant_id TEXT NOT NULL,
                    state TEXT NOT NULL,
                    location TEXT NULL,
                    display_name TEXT NULL,
                    plan_position TEXT NULL,
                    created_at TEXT NOT NULL,
                    changed_at TEXT NOT NULL,
                    CONSTRAINT pk_elarion_tenants PRIMARY KEY (tenant_id),
                    CONSTRAINT ck_elarion_tenants_state CHECK (state IN ('Provisioning', 'Active', 'Suspended', 'Erased'))
                );
                CREATE TABLE IF NOT EXISTS elarion_tenant_logins (
                    login_id TEXT NOT NULL,
                    tenant_id TEXT NOT NULL,
                    CONSTRAINT pk_elarion_tenant_logins PRIMARY KEY (login_id, tenant_id),
                    CONSTRAINT fk_elarion_tenant_logins_tenant FOREIGN KEY (tenant_id) REFERENCES elarion_tenants (tenant_id)
                );
                CREATE INDEX IF NOT EXISTS ix_elarion_tenant_logins_tenant ON elarion_tenant_logins (tenant_id);
                """
        };
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}

/// <summary>Version 2 of the tenant catalog: <c>elarion_store_names</c>, which store has a name (<see cref="TenantStoreIndex"/>).</summary>
internal sealed class StoreNamesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Create the names of the stores";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var time = StoreDatabase.PostgreSqlOrSqlite(context.Connection, TenantCatalogMigrations.StoreName) == StoreProvider.PostgreSql
            ? "timestamp with time zone"
            : "TEXT";
        return context.ExecuteSqlAsync(
            $"""
             CREATE TABLE elarion_store_names (
                 name character varying(256) NOT NULL,
                 tenant_id character varying(40) NOT NULL,
                 expires_at {time},
                 CONSTRAINT pk_elarion_store_names PRIMARY KEY (name),
                 CONSTRAINT fk_elarion_store_names_tenant FOREIGN KEY (tenant_id) REFERENCES elarion_tenants (tenant_id)
             );
             CREATE INDEX ix_elarion_store_names_tenant ON elarion_store_names (tenant_id);
             CREATE INDEX ix_elarion_store_names_expires_at ON elarion_store_names (expires_at) WHERE expires_at IS NOT NULL;
             """,
            cancellationToken);
    }
}
