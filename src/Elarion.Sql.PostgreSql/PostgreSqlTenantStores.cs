using System.ComponentModel;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Elarion.Migrations;
using Elarion.Sql.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>How a store per tenant keeps its databases on PostgreSQL (ADR-0160).</summary>
public sealed class PostgreSqlTenantStoreOptions {
    /// <summary>
    /// What every tenant's database name starts with; the tenant's id follows. <see langword="null"/>, the default, takes
    /// the catalog's database name and an underscore (<c>app_</c> for a catalog <c>app</c>: tenant <c>acme</c> lives in
    /// <c>app_acme</c>). A name is at most 63 bytes.
    /// </summary>
    public string? DatabaseNamePrefix { get; set; }

    /// <summary>
    /// How many connections one tenant's pool opens at most, on each node. Small on purpose: a node serves many tenants,
    /// and the server's <c>max_connections</c> is shared by them all. The default is four.
    /// </summary>
    public int MaxPoolSize { get; set; } = 4;

    /// <summary>How long an idle connection of a tenant's pool stays open. The default is one minute.</summary>
    public TimeSpan ConnectionIdleLifetime { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The command line of the dump tool an export runs, with the words before its arguments:
    /// <c>["pg_dump"]</c> by default, <c>["/usr/lib/postgresql/17/bin/pg_dump"]</c> for one of a matching version. The
    /// connection goes to it in the <c>PG*</c> environment variables.
    /// </summary>
    public IReadOnlyList<string> DumpTool { get; set; } = ["pg_dump"];

    /// <summary>Configures every tenant's data source, as <c>AddElarionPostgreSql</c>'s <c>configure</c> the catalog's.</summary>
    public Action<NpgsqlSlimDataSourceBuilder>? ConfigureDataSource { get; set; }
}

/// <summary>
/// The PostgreSQL half of a store per tenant (ADR-0160): a database per tenant on the catalog's server, created with
/// <c>CREATE DATABASE</c>, dropped with <c>DROP DATABASE … WITH (FORCE)</c>, exported with <c>pg_dump</c>, each served
/// through a small pool of its own.
/// </summary>
internal sealed class PostgreSqlTenantStoreProvider(
    IServiceProvider services,
    string catalogConnectionString,
    PostgreSqlTenantStoreOptions options,
    long advisoryLockKey) : ITenantStoreProvider {
    /// <summary>The longest database name PostgreSQL keeps (NAMEDATALEN - 1 bytes).</summary>
    private const int MaxNameBytes = 63;

    private const string MaintenanceDatabase = "postgres";

    private string Prefix => options.DatabaseNamePrefix
                             ?? (new NpgsqlConnectionStringBuilder(catalogConnectionString).Database
                                 ?? throw new InvalidOperationException(
                                     "The catalog's connection string names no database; set DatabaseNamePrefix.")) + "_";

    public string Locate(string tenantId) {
        TenantIds.Validate(tenantId);
        var name = Prefix + tenantId;
        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
            throw new ArgumentException(
                $"The database name '{name}' is longer than PostgreSQL's {MaxNameBytes} bytes; use a shorter tenant id or " +
                "a shorter DatabaseNamePrefix.", nameof(tenantId));
        return name;
    }

    public DbDataSource CreateDataSource(string location) {
        var builder = new NpgsqlConnectionStringBuilder(catalogConnectionString) {
            Database = location,
            MinPoolSize = 0,
            MaxPoolSize = options.MaxPoolSize,
            ConnectionIdleLifetime = (int)Math.Max(1, options.ConnectionIdleLifetime.TotalSeconds)
        };
        return SqlPostgreSqlServiceCollectionExtensions.BuildDataSource(services, builder.ConnectionString,
            options.ConfigureDataSource);
    }

    public async Task CreateAsync(string location, CancellationToken cancellationToken) {
        await using var connection = await OpenMaintenanceAsync(cancellationToken).ConfigureAwait(false);
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name", connection)) {
            exists.Parameters.AddWithValue("name", location);
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null) return;
        }

        try {
            await using var create = new NpgsqlCommand(
                $"CREATE DATABASE {PostgreSqlMigrationDatabaseTools.Quote(location)}", connection);
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase) {
            // Another node created it between the check and the statement.
        }
    }

    public async Task DropAsync(string location, CancellationToken cancellationToken) {
        await using (var connection = await OpenMaintenanceAsync(cancellationToken).ConfigureAwait(false))
        await using (var drop = new NpgsqlCommand(
                         $"DROP DATABASE IF EXISTS {PostgreSqlMigrationDatabaseTools.Quote(location)} WITH (FORCE)",
                         connection)) {
            await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ExportAsync(string? location, Stream destination, CancellationToken cancellationToken) {
        var tool = options.DumpTool is { Count: > 0 } configured ? configured : ["pg_dump"];
        var start = new ProcessStartInfo(tool[0]) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var word in tool.Skip(1)) start.ArgumentList.Add(word);
        start.ArgumentList.Add("--format=plain");
        start.ArgumentList.Add("--no-owner");
        start.ArgumentList.Add("--no-privileges");

        // The connection in the environment, so that the password is on no command line.
        var connection = new NpgsqlConnectionStringBuilder(catalogConnectionString);
        if (connection.Host is { } host) start.Environment["PGHOST"] = host;
        start.Environment["PGPORT"] = connection.Port.ToString(CultureInfo.InvariantCulture);
        if (connection.Username is { } user) start.Environment["PGUSER"] = user;
        if (connection.Password is { } password) start.Environment["PGPASSWORD"] = password;
        if ((location ?? connection.Database) is { } database) start.Environment["PGDATABASE"] = database;

        Process process;
        try {
            process = Process.Start(start) ?? throw new InvalidOperationException($"'{tool[0]}' did not start.");
        }
        catch (Win32Exception ex) {
            throw new InvalidOperationException(
                $"'{tool[0]}' could not be started ({ex.Message}). Install the PostgreSQL client tools, or set " +
                "PostgreSqlTenantStoreOptions.DumpTool.", ex);
        }

        using (process) {
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.StandardOutput.BaseStream.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"{tool[0]} failed with exit code {process.ExitCode}: {(await error.ConfigureAwait(false)).Trim()}");
        }
    }

    public IMigrationDatabase CreateMigrationDatabase(DbDataSource dataSource, MigrationOptions migrationOptions,
        ILogger? logger) {
        // Every tenant store gives each stream its module's role, as the catalog does (ADR-0172); the roles belong to the
        // cluster, so the stores of one server share them.
        var moduleRoles = services.GetService<PostgreSqlModuleRoleOptions>();
        var modulesWithoutSchema = ModuleRolePlan.ModulesWithoutSchema(services);
        var tenantRows = services.GetService<SqlTenantRowsSetting>();
        // On a host that runs as a module the store's connections start with the module's role: its migration connects
        // as the login, by the store's connection string without that option (spec 0089, FR-014).
        if (RunAsModuleRole.Module(services) is not null)
            return new PostgreSqlMigrationDatabase(StoreConnectionString((NpgsqlDataSource)dataSource), migrationOptions,
                advisoryLockKey, logger, moduleRoles, modulesWithoutSchema, tenantRows);

        return new PostgreSqlMigrationDatabase((NpgsqlDataSource)dataSource, migrationOptions, advisoryLockKey, logger,
            moduleRoles, modulesWithoutSchema, tenantRows);
    }

    private string StoreConnectionString(NpgsqlDataSource dataSource) {
        return StoreConnectionString(catalogConnectionString, dataSource);
    }

    /// <summary>
    /// The database of <paramref name="dataSource"/>, a tenant's store, reached by
    /// <paramref name="catalogConnectionString"/>, which keeps the password a data source's own string drops, and carries
    /// no start-up role: what the store's migration connects with on a host that runs as a module.
    /// </summary>
    internal static string StoreConnectionString(string catalogConnectionString, NpgsqlDataSource dataSource) {
        var database = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database;
        return new NpgsqlConnectionStringBuilder(catalogConnectionString) { Database = database }.ConnectionString;
    }

    public IMigrationDatabaseTools CreateTools(string location, DbDataSource dataSource) {
        // The connection string keeps the password, which a data source's own string drops, for the tools that start
        // a client program.
        var connectionString = new NpgsqlConnectionStringBuilder(catalogConnectionString) { Database = location }
            .ConnectionString;
        return new PostgreSqlMigrationDatabaseTools((NpgsqlDataSource)dataSource, connectionString,
            options.ConfigureDataSource);
    }

    // CREATE DATABASE and DROP DATABASE run outside a transaction, on a database other than the one they act on. They have
    // no command timeout: both can wait for a checkpoint of a busy server, and a drop cancelled halfway leaves a database
    // that takes no connections. The caller's token still cancels them.
    private async Task<NpgsqlConnection> OpenMaintenanceAsync(CancellationToken cancellationToken) {
        var builder = new NpgsqlConnectionStringBuilder(catalogConnectionString) {
            Database = MaintenanceDatabase, Pooling = false, SearchPath = null, CommandTimeout = 0
        };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        try {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>Registers a store per tenant on PostgreSQL (ADR-0160).</summary>
public static class PostgreSqlTenantStoreServiceCollectionExtensions {
    /// <summary>
    /// Picks PostgreSQL with a database per tenant: <paramref name="catalogConnectionString"/> is the tenant catalog's
    /// database (and, as for <c>AddElarionPostgreSql</c>, the one the migration plan connects to first); each tenant's
    /// store is a database of its own on the same server, named <c>{catalog}_{tenantId}</c>, made at provisioning,
    /// opened through a small pool on first use, dropped at erasure. Use it instead of <c>AddElarionPostgreSql</c>. With
    /// <see cref="TenantStoreOptions.Tenant"/> set, the catalog's database is that one tenant's store, an instance per
    /// tenant.
    /// </summary>
    /// <remarks>
    /// The login of the connection string needs the <c>CREATEDB</c> privilege to provision and erase. Each tenant a node
    /// serves holds up to <see cref="PostgreSqlTenantStoreOptions.MaxPoolSize"/> connections on it while in use; once a
    /// node serves hundreds of tenants at a time, put a pooler (PgBouncer in transaction mode) between the nodes and the
    /// server.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="catalogConnectionString">The catalog's database.</param>
    /// <param name="configure">Configures the stores: an instance's one tenant, the migration concurrency, the timings.</param>
    /// <param name="configurePostgreSql">Configures the databases: their names, their pools, the dump tool.</param>
    /// <param name="advisoryLockKey">The migration plan's advisory lock, on the catalog and on every tenant database.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddElarionPostgreSqlTenantStores(
        this IServiceCollection services,
        string catalogConnectionString,
        Action<TenantStoreOptions>? configure = null,
        Action<PostgreSqlTenantStoreOptions>? configurePostgreSql = null,
        long advisoryLockKey = PostgreSqlMigrationRunner.DefaultAdvisoryLockKey) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogConnectionString);
        return services.AddTenantStores(catalogConnectionString, configure, configurePostgreSql, advisoryLockKey);
    }

    /// <summary>
    /// The registration behind <see cref="AddElarionPostgreSqlTenantStores"/> and the composition entry's
    /// <c>UsePostgreSqlTenantStores</c>, which accepts a missing connection string: the host is then built and never
    /// connected (the schema export), and the composition's start check refuses to start it.
    /// </summary>
    internal static IServiceCollection AddTenantStores(
        this IServiceCollection services,
        string? catalogConnectionString,
        Action<TenantStoreOptions>? configure,
        Action<PostgreSqlTenantStoreOptions>? configurePostgreSql,
        long advisoryLockKey) {
        var options = new PostgreSqlTenantStoreOptions();
        configurePostgreSql?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPoolSize, 1, nameof(options.MaxPoolSize));

        if (catalogConnectionString is null) {
            services.TryAddSingleton<NpgsqlDataSource>(static _ => throw MissingCatalog());
            services.AddProviderOverDataSource(advisoryLockKey);
            return services.AddElarionTenantStores(static _ => throw MissingCatalog(), configure);
        }

        services.AddElarionPostgreSql(catalogConnectionString, options.ConfigureDataSource,
            advisoryLockKey: advisoryLockKey);
        return services.AddElarionTenantStores(
            sp => new PostgreSqlTenantStoreProvider(sp, catalogConnectionString, options, advisoryLockKey), configure);
    }

    private static InvalidOperationException MissingCatalog() {
        return new InvalidOperationException(
            "The host keeps a store per tenant on PostgreSQL without the tenant catalog's connection string.");
    }
}
