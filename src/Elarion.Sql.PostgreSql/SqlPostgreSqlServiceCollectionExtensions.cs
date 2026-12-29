using Elarion;
using Elarion.Coordination;
using Elarion.Abstractions.Modules;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The single PostgreSQL provider registration:
/// <see cref="AddElarionPostgreSql(IServiceCollection, string, System.Action{NpgsqlSlimDataSourceBuilder}, string, long)"/> picks
/// PostgreSQL for <b>every</b> subsystem at once. It registers one central <see cref="NpgsqlDataSource"/> — the
/// shared core, analogous to how a <c>DbContext</c> is central in EF Core — plus the
/// <see cref="ISqlDatabase"/> with the scoped <see cref="ISqlSession"/> that is the unit of work of every request
/// scope (ADR-0142), and the <see cref="IMigrationDatabaseFactory"/> the neutral <c>AddElarionMigrations</c>
/// resolves. An EF Core context joins the same session with <c>AddElarionDbContext</c>, so swapping databases is a
/// one-line change here. Keeps <c>Elarion.Sql</c> and
/// <c>Elarion.Sql</c> free of any Npgsql reference (ADR-0058).
/// </summary>
public static class SqlPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers a container-owned <see cref="NpgsqlDataSource"/> built from <paramref name="connectionString"/>
    /// (command logging wired from the container's logger factory, array type mappings enabled so
    /// <see cref="SqlArray"/> parameters bind as PostgreSQL arrays, and statements a connection runs often prepared on
    /// the server, <c>Max Auto Prepare=64</c>, unless the connection string sets <c>Max Auto Prepare</c>) and, over it, the
    /// <see cref="ISqlDatabase"/> and the scoped session that is the unit of work (for the access tier), and the
    /// <see cref="IMigrationDatabaseFactory"/> (for migrations). Pair with the neutral
    /// <c>AddElarionMigrations(configure)</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The connection string of the database.</param>
    /// <param name="configure">
    /// Optional extra configuration of the <see cref="NpgsqlSlimDataSourceBuilder"/> (the NativeAOT-friendly
    /// builder) — for example <c>db =&gt; db.EnableParameterLogging()</c> in development.
    /// </param>
    /// <param name="schema">
    /// Optional schema the application lives in, applied as the connection's <c>Search Path</c>. It steers
    /// the access tier and migrations alike — one setting, so prefix-free migration scripts and unqualified
    /// application queries can never resolve to different schemas — and the migration runner creates it if it
    /// does not exist yet. Defaults to <see langword="null"/>: the server's own default (<c>public</c>).
    /// Equivalent to putting <c>Search Path=…</c> in <paramref name="connectionString"/>, which wins if both
    /// are given.
    /// </param>
    /// <param name="advisoryLockKey">
    /// The session-level <c>pg_advisory_lock</c> key serializing concurrent migration runners. Defaults to
    /// <see cref="PostgreSqlMigrationRunner.DefaultAdvisoryLockKey"/>; independent schemas in one database can
    /// pick distinct keys to migrate concurrently.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionPostgreSql(connectionString,
    ///     db => { if (builder.Environment.IsDevelopment()) db.EnableParameterLogging(); },
    ///     schema: "app");
    /// builder.Services.AddElarionMigrations(o => o.AddScripts(typeof(Program).Assembly, "MyApp.Migrations."));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionPostgreSql(
        this IServiceCollection services,
        string connectionString,
        Action<NpgsqlSlimDataSourceBuilder>? configure = null,
        string? schema = null,
        long advisoryLockKey = PostgreSqlMigrationRunner.DefaultAdvisoryLockKey) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var resolvedConnectionString = ApplySearchPath(connectionString, schema);
        services.TryAddSingleton<NpgsqlDataSource>(sp => BuildDataSource(sp, resolvedConnectionString, configure, isNode: true));
        // What db migrate connects with on a host that runs as a module: the login, without the start-up role.
        services.TryAddSingleton(new PostgreSqlLoginConnection(resolvedConnectionString, configure));
        // The data source logs through the application's logger factory: a line per statement in Development, Npgsql's
        // warnings elsewhere, unless the application names a level for "Npgsql" (NpgsqlLogLevelDefault).
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<LoggerFilterOptions>, NpgsqlLogLevelDefault>());
        // The database commands and the drift check (ADR-0150); a throwaway database is built the same way.
        services.TryAddSingleton<IMigrationDatabaseTools>(sp => new PostgreSqlMigrationDatabaseTools(
            sp.GetRequiredService<NpgsqlDataSource>(), resolvedConnectionString, configure));

        return services.AddProviderOverDataSource(advisoryLockKey);
    }

    /// <summary>
    /// The central data source over <paramref name="connectionString"/>, as the registration builds it; with
    /// <paramref name="asLogin"/> its connections stay the login's on a host that runs as a module, and with
    /// <paramref name="isNode"/> they carry the mark by which another node finds this one.
    /// </summary>
    internal static NpgsqlDataSource BuildDataSource(IServiceProvider services, string connectionString,
        Action<NpgsqlSlimDataSourceBuilder>? configure, bool asLogin = false, bool isNode = false) {
        var builder = new NpgsqlSlimDataSourceBuilder(connectionString);
        if (!SetsAutoPrepare(connectionString)) builder.ConnectionStringBuilder.MaxAutoPrepare = DefaultMaxAutoPrepare;
        builder.UseLoggerFactory(services.GetService<ILoggerFactory>());
        // The slim builder leaves array, range and network mappings out; SqlArray parameters (= ANY(@p0)) and
        // the array, range and inet columns of a [SqlRecord] need them (spec 0017), and its vector columns the last one
        // (spec 0166).
        builder.EnableArrays();
        builder.EnableRanges();
        builder.EnableNetworkTypes();
        builder.EnableVectors();
        configure?.Invoke(builder);
        if (isNode) NodeMark.Apply(NodeMark.OptionsOf(services), builder.ConnectionStringBuilder);
        // A host that runs as a module (spec 0089, FR-011): after the application's own configuration, so the options it
        // set stay and the role is the last word.
        if (!asLogin) RunAsModuleRole.Apply(services, builder.ConnectionStringBuilder);
        return builder.Build();
    }

    /// <summary>
    /// How many statements each connection prepares on the server, when the connection string does not say
    /// (<c>Max Auto Prepare</c>). Npgsql prepares a statement once it ran <c>Auto Prepare Min Usages</c> times (5) on a
    /// connection; the server then skips parsing and planning it. The tier's statements are fixed texts, so the hot ones
    /// are a small set: 64 holds them without letting a connection keep a plan for every statement it ever ran.
    /// </summary>
    internal const int DefaultMaxAutoPrepare = 64;

    // Whether the connection string sets automatic preparation itself, to any value (0 turns it off, as behind a pooler
    // that cannot keep prepared statements).
    private static bool SetsAutoPrepare(string connectionString) {
        var keys = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
        return keys.ContainsKey("Max Auto Prepare") || keys.ContainsKey("MaxAutoPrepare");
    }

    /// <summary>
    /// Puts <paramref name="schema"/> on the connection string as its search path — the single place the
    /// schema is expressed, so every consumer of the data source (access tier, migrations) inherits it. An
    /// explicit <c>Search Path</c> already in the connection string wins: it is the more specific statement
    /// of intent, and silently overwriting it would be worse than ignoring the argument.
    /// </summary>
    private static string ApplySearchPath(string connectionString, string? schema) {
        if (string.IsNullOrWhiteSpace(schema)) return connectionString;

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!string.IsNullOrWhiteSpace(builder.SearchPath)) return connectionString;

        builder.SearchPath = schema;
        return builder.ConnectionString;
    }

    /// <summary>
    /// The <see cref="NpgsqlDataSource"/> overload of
    /// <see cref="AddElarionPostgreSql(IServiceCollection, string, Action{NpgsqlSlimDataSourceBuilder}, string, long)"/>
    /// for a host that already built its data source; it is registered as the shared core. The caller who built it owns
    /// it: the container never disposes it, under either service type it is resolved as (<see cref="NpgsqlDataSource"/>
    /// and <see cref="System.Data.Common.DbDataSource"/>), so a data source shared by several service providers, as a
    /// test run shares one, outlives each of them; dispose it yourself when you are done. There is no <c>schema</c> argument here — the data source's own
    /// <c>Search Path</c> is the setting, and migrations read it from there. A source built with
    /// <see cref="NpgsqlSlimDataSourceBuilder"/> needs <c>EnableArrays()</c> for <see cref="SqlArray"/>
    /// parameters and array columns, and <c>EnableRanges()</c> and <c>EnableNetworkTypes()</c> for range and network
    /// columns; <see cref="NpgsqlDataSourceBuilder"/> and <c>NpgsqlDataSource.Create</c> include them. Vector columns need
    /// <see cref="NpgsqlVectorExtensions.EnableVectors{TBuilder}"/> on either builder.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="dataSource">The data source to use as the shared core.</param>
    /// <param name="advisoryLockKey">The migration advisory-lock key (see the connection-string overload).</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSql(
        this IServiceCollection services, NpgsqlDataSource dataSource,
        long advisoryLockKey = PostgreSqlMigrationRunner.DefaultAdvisoryLockKey) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSource);

        // Instances, not factories: the container disposes a singleton it created through a factory, even one that only
        // hands out an instance it was given, and this one belongs to the caller.
        services.TryAddSingleton(dataSource);
        services.TryAddSingleton<System.Data.Common.DbDataSource>(dataSource);
        // A host that runs as a module refuses it: the role is set on a data source the framework builds (spec 0089).
        services.TryAddSingleton(new PostgreSqlHandedDataSource(dataSource));
        // The data source's connection string carries no password unless it persists it: a throwaway database
        // for db snapshot and db dump then needs the server to accept the connection without one.
        services.TryAddSingleton<IMigrationDatabaseTools>(sp => new PostgreSqlMigrationDatabaseTools(
            sp.GetRequiredService<NpgsqlDataSource>(), dataSource.ConnectionString, null));
        return services.AddProviderOverDataSource(advisoryLockKey);
    }

    /// <summary>
    /// The registrations behind <c>UseModuleRoles</c> (ADR-0172, ADR-0248): the options the migration databases read when
    /// <c>db migrate</c> creates the roles and runs each stream under its role.
    /// </summary>
    internal static IServiceCollection AddPostgreSqlModuleRoles(this IServiceCollection services,
        PostgreSqlModuleRoleOptions options) {
        services.TryAddSingleton(options);
        return services;
    }

    internal static IServiceCollection AddPostgreSqlTenantRows(this IServiceCollection services) {
        services.TryAddSingleton(new SqlTenantRowsSetting(static connection => ((NpgsqlConnection)connection).ProcessID));
        // A login that skips row-level security (a superuser, BYPASSRLS) is said at startup (ADR-0190), and so is a
        // connection that does not lead to a session of its own (ADR-0321).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TenantRowsLoginCheck>(sp =>
            new TenantRowsLoginCheck(
                sp.GetRequiredService<NpgsqlDataSource>(),
                sp.GetService<ILogger<TenantRowsLoginCheck>>() ?? NullLogger<TenantRowsLoginCheck>.Instance)));
        return services;
    }

    /// <param name="services">The service collection.</param>
    /// <param name="advisoryLockKey">The migration advisory-lock key.</param>
    /// <param name="isNamed">Whether the host named a connection string. Without one it is built and never started.</param>
    internal static IServiceCollection AddProviderOverDataSource(this IServiceCollection services, long advisoryLockKey,
        bool isNamed = true) {
        // The access tier's provider wraps the same NpgsqlDataSource (an upcast to DbDataSource); the migration
        // factory captures it and the advisory-lock key. Both draw from the one core source.
        services.AddElarionSqlDatabase(sp => sp.GetRequiredService<NpgsqlDataSource>());
        // What lets a statement batch on these sessions go out in one round trip (ADR-0263).
        services.TryAddSingleton<ISqlBatchDriver>(PostgreSqlBatchDriver.Instance);
        services.TryAddSingleton<IMigrationDatabaseFactory>(sp => {
            var dataSource = sp.GetRequiredService<NpgsqlDataSource>();
            // A data source the application handed over has no connection string of the framework's to connect as the
            // login by, whatever else was registered beside it.
            var login = PostgreSqlHandedDataSource.IsUsed(sp, dataSource)
                ? null
                : sp.GetService<PostgreSqlLoginConnection>();
            return new PostgreSqlMigrationDatabaseFactory(dataSource, advisoryLockKey,
                sp.GetService<PostgreSqlModuleRoleOptions>(), ModuleRolePlan.ModulesWithoutSchema(sp),
                sp.GetService<SqlTenantRowsSetting>(), RunAsModuleRole.Module(sp), login);
        });
        // The wait at the start asks as the login on a host that runs as a module, for the same reason (ADR-0272).
        services.TryAddSingleton(new SqlPreMigrationDatabase(static sp => RunAsModuleRole.Module(sp) is null
            ? null
            : sp.GetService<PostgreSqlLoginConnection>()?.BuildDataSource(sp)));
        // The fixed-text statements db snapshot describes (ADR-0159): the ones the generator registered for the loaded
        // assemblies.
        services.TryAddSingleton<ISchemaStatementSource>(GeneratedStatementSource.Instance);
        // The hints between the nodes of a host that says it has several, and who else uses the database (ADR-0300).
        services.AddElarionNodeHintsProvider(sp => new PostgreSqlNodeHintsProvider(sp, isNamed));
        return services;
    }
}
