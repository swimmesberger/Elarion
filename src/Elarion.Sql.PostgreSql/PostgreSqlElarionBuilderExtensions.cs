using Elarion.Sql.PostgreSql;
using Elarion.Abstractions.Hosting;
using Elarion.Migrations;
using Elarion.Sql.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The PostgreSQL database of the composition entry (ADR-0152).</summary>
public static class PostgreSqlElarionBuilderExtensions {
    /// <summary>
    /// Names the host's database: PostgreSQL, at <paramref name="connectionString"/>. Registers the data source and the
    /// scoped SQL session that is the unit of work of every request (ADR-0142), and every referenced package whose
    /// store lives in the database registers it on this one (the jobs, idempotency, the audit trail, the handler
    /// cache). Nothing opens a connection before the first request.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="connectionString">
    /// The connection string. <see langword="null"/> is accepted so a host whose connection string is injected at run
    /// time can be built without it (the schema export builds the host and never connects); such a host refuses to
    /// start.
    /// </param>
    /// <param name="configure">Optional extra configuration of the data source builder.</param>
    /// <param name="schema">Optional schema the application lives in, applied as the connection's search path.</param>
    /// <param name="advisoryLockKey">The advisory lock key serializing concurrent migration runners.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UsePostgreSql(
        this IElarionBuilder elarion,
        string? connectionString,
        Action<NpgsqlSlimDataSourceBuilder>? configure = null,
        string? schema = null,
        long advisoryLockKey = PostgreSqlMigrationRunner.DefaultAdvisoryLockKey) {
        ArgumentNullException.ThrowIfNull(elarion);
        elarion.UseDatabase(new ElarionDatabase {
            Kind = ElarionDatabaseKind.PostgreSql,
            ConnectionString = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString
        });

        if (string.IsNullOrWhiteSpace(connectionString)) {
            // Built, never connected: the start check names the missing connection string before anything resolves this.
            elarion.Services.TryAddSingleton<NpgsqlDataSource>(static _ => throw new InvalidOperationException(
                "The host names a PostgreSQL database without a connection string."));
            elarion.Services.AddProviderOverDataSource(advisoryLockKey, false);
            return elarion;
        }

        elarion.Services.AddElarionPostgreSql(connectionString, configure, schema, advisoryLockKey);
        return elarion;
    }

    /// <summary>
    /// Names the host's database: PostgreSQL with a store per tenant (ADR-0160). <paramref name="catalogConnectionString"/>
    /// is the tenant catalog, the database that belongs to no tenant; each tenant's store is a database of its own on
    /// the same server, <c>{catalog}_{tenantId}</c>. The scope's SQL session is its tenant's store and the unit of work
    /// commits there; <c>ISqlCatalogSession</c> is the catalog. Every referenced package whose store belongs to a tenant
    /// (the jobs, idempotency, the audit trail) registers it on the tenant's store; the stores that
    /// belong to no tenant (role leases, app passwords, device identity) open the catalog. The handler
    /// cache keeps no second level in the catalog. The host also calls <c>AddElarionMigrations</c>: the plan makes and
    /// migrates every tenant's store. Nothing opens a connection before the first request.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="catalogConnectionString">
    /// The tenant catalog's connection string. <see langword="null"/> is accepted so a host whose connection string is
    /// injected at run time can be built without it (the schema export builds the host and never connects); such a host
    /// refuses to start.
    /// </param>
    /// <param name="configure">
    /// Configures the stores: an instance's one tenant (<see cref="TenantStoreOptions.Tenant"/>), the migration
    /// concurrency, the timings.
    /// </param>
    /// <param name="configurePostgreSql">Configures the databases: their names, their pools, the dump tool.</param>
    /// <param name="advisoryLockKey">The migration plan's advisory lock, on the catalog and on every tenant database.</param>
    /// <returns>The composition, for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionMigrations();
    /// builder.AddElarion(elarion =&gt; elarion.UsePostgreSqlTenantStores(builder.Configuration.GetConnectionString("app")));
    /// </code>
    /// </example>
    public static IElarionBuilder UsePostgreSqlTenantStores(
        this IElarionBuilder elarion,
        string? catalogConnectionString,
        Action<TenantStoreOptions>? configure = null,
        Action<PostgreSqlTenantStoreOptions>? configurePostgreSql = null,
        long advisoryLockKey = PostgreSqlMigrationRunner.DefaultAdvisoryLockKey) {
        ArgumentNullException.ThrowIfNull(elarion);
        var named = TenantStoreComposition.UseTenantCatalog(elarion, ElarionDatabaseKind.PostgreSql,
            catalogConnectionString);
        // Built, never connected, without the connection string: the start check names it before anything resolves the
        // catalog.
        elarion.Services.AddTenantStores(named, configure, configurePostgreSql, advisoryLockKey);
        elarion.CheckAtStart(PostgreSqlTenantStoreServiceCollectionExtensions.PoolerGap);
        return elarion;
    }

    /// <summary>
    /// Gives each module a database role (ADR-0172, ADR-0248): every module with a schema gets a database role of its own
    /// that owns its schema's objects and may only use the other modules' schemas and read their read surfaces
    /// (<c>[ReadSurface]</c>), and the application gets a role for its own stream and the framework's stores. <c>db
    /// migrate</c> creates the roles and grants them on every run, runs each module's migrations under its role, and hands
    /// the role what the login created in the module's schema, so a migration script that reads another module's private
    /// table is refused by the database (SQLSTATE 42501). While the host serves it sends no role statement: its
    /// connections run as the login, which inherits every module's role. Call it after <c>UsePostgreSql</c> or
    /// <c>UsePostgreSqlTenantStores</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The login that migrates needs <c>CREATEROLE</c> (or is a superuser); a migrate without it stops with a message
    /// that says so. The login is a member of every role, inherits it and may take it on; <c>db migrate</c> makes a
    /// membership that did not inherit inherit, so run it before a new version serves.
    /// </para>
    /// <para>
    /// A host of several modules is not refused by the database while it serves. A host that runs as one module
    /// (<see cref="PostgreSqlModuleRoleOptions.RunAs"/>) is: its connections start with the module's role, so a statement
    /// on another module's private relation fails with SQLSTATE 42501. Such a host needs <c>db migrate</c> first, which
    /// connects as the login and creates the role.
    /// </para>
    /// <para>
    /// SQLite has no roles: the build-time checks (<c>ELMOD020</c>, <c>ELMOD021</c>, <c>ELMOD025</c>) are the guard there, and
    /// calling this on a host that names another database throws.
    /// </para>
    /// </remarks>
    /// <param name="elarion">The composition, which names PostgreSQL.</param>
    /// <param name="configure">Optional settings: the prefix of the role names, the module the host runs as.</param>
    /// <returns>The composition, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The host names no PostgreSQL database.</exception>
    /// <example>
    /// <code>
    /// builder.AddElarion(elarion =&gt; elarion
    ///     .UsePostgreSql(builder.Configuration.GetConnectionString("app"))
    ///     .UseModuleRoles());
    /// </code>
    /// </example>
    public static IElarionBuilder UseModuleRoles(
        this IElarionBuilder elarion,
        Action<PostgreSqlModuleRoleOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database?.Kind != ElarionDatabaseKind.PostgreSql)
            throw new InvalidOperationException(
                "UseModuleRoles gives each module a PostgreSQL role, and the host names " +
                (elarion.Database is { } database ? $"a {database.Kind} database" : "no database yet") +
                ". Call it after UsePostgreSql or UsePostgreSqlTenantStores. SQLite has no roles: there the build-time " +
                "module checks (ELMOD020, ELMOD021, ELMOD025) are the guard.");

        var options = elarion.Options<PostgreSqlModuleRoleOptions>();
        configure?.Invoke(options);
        elarion.Services.AddPostgreSqlModuleRoles(options);
        // A host that runs as a module stops at start when the module has no role, or the data source is the
        // application's own (spec 0089, FR-015, FR-016).
        elarion.CheckAtStart(RunAsModuleRole.Gap);
        return elarion;
    }

    /// <summary>
    /// Enforces the rows per tenant in the database too (ADR-0190): <c>db migrate</c> gives the table of every
    /// <c>[SqlTenantScoped]</c> record row-level security, forced, with the policy <c>elarion_tenant_rows</c>, and the SQL
    /// session sets <c>elarion.tenant</c> on its connection to the current tenant (<c>*</c> in the system scope, empty
    /// with neither) before its statements, so a statement that leaves out the tenant predicate (a hand-written query, a
    /// raw connection, an EF Core query over the same table) still sees only the tenant's rows, and a connection that
    /// sets no tenant sees none. Call it after <c>UsePostgreSql</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The generated statements scope their rows without it; this is the second guard, for every statement the generator
    /// did not write. It costs one <c>set_config</c> round trip when the session's tenant changes on a connection, not
    /// one per statement. Row-level security does not apply to a superuser or a login with <c>BYPASSRLS</c>; the host
    /// warns at startup (<c>TenantRowsLoginSkipsPolicies</c>) when its login is one.
    /// </para>
    /// <para>
    /// The tenant is a setting of the database session, so the connection string names the PostgreSQL server itself. Behind
    /// a connection pooler such as PgBouncer, or another proxy that answers the login itself, the SQL session and <c>db
    /// migrate</c> throw before they set a tenant, and a host with <c>Multiplexing</c> on does not start (ADR-0321).
    /// </para>
    /// <para>SQLite has no row-level security: calling this on a host that names another database throws.</para>
    /// </remarks>
    /// <param name="elarion">The composition, which names PostgreSQL.</param>
    /// <returns>The composition, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The host names no PostgreSQL database.</exception>
    /// <example>
    /// <code>
    /// builder.AddElarion(elarion =&gt; elarion
    ///     .UsePostgreSql(builder.Configuration.GetConnectionString("app"))
    ///     .EnforceTenantRows());
    /// </code>
    /// </example>
    public static IElarionBuilder EnforceTenantRows(this IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database?.Kind != ElarionDatabaseKind.PostgreSql)
            throw new InvalidOperationException(
                "EnforceTenantRows gives the tenant-scoped tables PostgreSQL row-level security, and the host names " +
                (elarion.Database is { } database ? $"a {database.Kind} database" : "no database yet") +
                ". Call it after UsePostgreSql. SQLite has no row-level security: there the tenant predicate of the " +
                "generated statements and the ELSQL068 check of fixed-text statements are the guard.");

        elarion.Services.AddPostgreSqlTenantRows();
        // Npgsql's own multiplexing does within the driver what a pooler does in front of the server: outside a transaction
        // each statement takes any connection. A host without a connection string is refused for that first.
        elarion.CheckAtStart(services =>
            elarion.Database.ConnectionString is not null
            && new NpgsqlConnectionStringBuilder(services.GetRequiredService<NpgsqlDataSource>().ConnectionString).Multiplexing
                ? "EnforceTenantRows sets the tenant for a database session, and the connection string turns on " +
                  "Multiplexing, which runs each statement in any session: remove Multiplexing from it."
                : null);
        return elarion;
    }
}
