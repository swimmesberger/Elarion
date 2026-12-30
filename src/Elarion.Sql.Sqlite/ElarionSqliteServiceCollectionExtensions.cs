using System.Data.Common;
using Elarion;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Pipeline;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The single SQLite provider registration: <see cref="AddElarionSqlite"/> picks SQLite for
/// <b>every</b> subsystem at once, mirroring <c>AddElarionPostgreSql</c>. It registers a
/// <see cref="DbDataSource"/> over <c>Microsoft.Data.Sqlite</c>, the <see cref="ISqlDatabase"/> with the scoped
/// <see cref="ISqlSession"/> that is the unit of work of every request scope (ADR-0142), the
/// <see cref="IMigrationDatabaseFactory"/> the neutral <c>AddElarionMigrations</c> resolves, and the classifier that
/// answers a busy database as <c>concurrency.locked</c> (ADR-0138). An application on EF Core and SQLite calls it too
/// and joins its context to the same session with <c>AddElarionDbContext</c>.
/// </summary>
public static class ElarionSqliteServiceCollectionExtensions {
    /// <summary>
    /// Registers SQLite as the provider over <paramref name="connectionString"/> (e.g.
    /// <c>Data Source=app.db</c>): a <see cref="DbDataSource"/>, the <see cref="ISqlDatabase"/> and the scoped
    /// session that is the unit of work, and the <see cref="IMigrationDatabaseFactory"/> for migrations. Pair with the
    /// neutral <c>AddElarionMigrations(configure)</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The SQLite connection string (e.g. <c>Data Source=app.db</c>).</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionSqlite(builder.Configuration.GetConnectionString("Default")!);
    /// // On EF Core as well: builder.Services.AddElarionDbContext&lt;AppDbContext&gt;((o, connection) =&gt; o.UseSqlite(connection));
    /// builder.Services.AddElarionMigrations(o => o.AddScripts(typeof(Program).Assembly, "MyApp.Migrations."));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionSqlite(this IServiceCollection services, string connectionString) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // The access tier opens pooled connections from this DbDataSource; migrations open their own dedicated
        // pooling-disabled connection (the in-process per-file lock needs it) — both target the same file.
        services.TryAddSingleton<DbDataSource>(_ => new SqliteDataSource(connectionString));
        services.AddElarionSqlDatabase(sp => sp.GetRequiredService<DbDataSource>());
        services.TryAddSingleton<IMigrationDatabaseFactory>(new SqliteMigrationDatabaseFactory(connectionString));
        // The database commands and the drift check (ADR-0150).
        services.TryAddSingleton<IMigrationDatabaseTools>(new SqliteMigrationDatabaseTools(connectionString));
        services.TryAddSqliteBackup(new SqliteBackup(connectionString));
        // A busy or locked database ends a command's unit of work as concurrency.locked, not an unexpected error.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConcurrencyFailureClassifier, SqliteConcurrencyFailureClassifier>());

        return services;
    }

    /// <summary>Registers the backup of the host's files, once: tenant stores name their directory before the catalog is registered.</summary>
    internal static void TryAddSqliteBackup(this IServiceCollection services, SqliteBackup backup) {
        services.TryAddSingleton<ISqliteBackup>(backup);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IElarionCommand>(new SqliteBackupCommands(backup)));
    }
}
