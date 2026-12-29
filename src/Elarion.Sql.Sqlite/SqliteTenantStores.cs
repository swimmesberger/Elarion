using System.Data.Common;
using Elarion.Migrations;
using Elarion.Sql.Tenancy;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql.Sqlite;

/// <summary>
/// The SQLite half of a store per tenant (ADR-0160): a file per tenant, <c>{directory}/{tenantId}.db</c>, made by opening
/// it, deleted with its journal files, exported with <c>VACUUM INTO</c> as a database file.
/// </summary>
internal sealed class SqliteTenantStoreProvider(string catalogConnectionString, string directory) : ITenantStoreProvider {
    public string Locate(string tenantId) {
        TenantIds.Validate(tenantId);
        return Path.Combine(Path.GetFullPath(directory), tenantId + ".db");
    }

    public DbDataSource CreateDataSource(string location) {
        return new SqliteDataSource(ConnectionString(location));
    }

    public DbDataSource CreateDirectDataSource(string location) {
        return CreateDataSource(location);
    }

    public async Task CreateAsync(string location, CancellationToken cancellationToken) {
        Directory.CreateDirectory(Path.GetDirectoryName(location)!);
        var builder = new SqliteConnectionStringBuilder(ConnectionString(location)) {
            Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        };
        await using var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task DropAsync(string location, CancellationToken cancellationToken) {
        // A pooled connection keeps the file open; the pool of this file is cleared before it is deleted.
        using (var connection = new SqliteConnection(ConnectionString(location))) SqliteConnection.ClearPool(connection);
        foreach (var file in new[] { location, location + "-wal", location + "-shm", location + "-journal" })
            if (File.Exists(file))
                File.Delete(file);
        return Task.CompletedTask;
    }

    public async Task ExportAsync(string? location, Stream destination, CancellationToken cancellationToken) {
        var copy = Path.Combine(Path.GetTempPath(), "elarion-export-" + Guid.NewGuid().ToString("N") + ".db");
        try {
            var builder = new SqliteConnectionStringBuilder(
                location is null ? catalogConnectionString : ConnectionString(location)) { Pooling = false };
            await using (var connection = new SqliteConnection(builder.ConnectionString)) {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                // A consistent copy of the whole file, taken while the store stays in use.
                command.CommandText = "VACUUM INTO $path";
                command.Parameters.AddWithValue("$path", copy);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var source = File.OpenRead(copy);
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }
        finally {
            File.Delete(copy);
        }
    }

    public IMigrationDatabase CreateMigrationDatabase(DbDataSource dataSource, MigrationOptions options, ILogger? logger) {
        return new SqliteMigrationDatabase(dataSource.ConnectionString, options);
    }

    public IMigrationDatabaseTools CreateTools(string location, DbDataSource dataSource) {
        return new SqliteMigrationDatabaseTools(ConnectionString(location));
    }

    // The catalog's settings (a password, a cache mode) with the tenant's file.
    private string ConnectionString(string location) {
        return new SqliteConnectionStringBuilder(catalogConnectionString) { DataSource = location }.ConnectionString;
    }
}

/// <summary>Registers a store per tenant on SQLite (ADR-0160).</summary>
public static class SqliteTenantStoreServiceCollectionExtensions {
    /// <summary>
    /// Picks SQLite with a file per tenant: <paramref name="catalogConnectionString"/> is the tenant catalog's file (and,
    /// as for <c>AddElarionSqlite</c>, the one the migration plan runs on first); each tenant's store is a file of its
    /// own, <c>{directory}/{tenantId}.db</c>, made at provisioning and deleted at erasure. Use it instead of
    /// <c>AddElarionSqlite</c>. With <see cref="TenantStoreOptions.Tenant"/> set, the catalog's file is that one tenant's
    /// store, an instance per tenant.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="catalogConnectionString">The catalog's file.</param>
    /// <param name="directory">The directory the tenants' files are kept in.</param>
    /// <param name="configure">Configures the stores: an instance's one tenant, the migration concurrency, the timings.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddElarionSqliteTenantStores(
        this IServiceCollection services,
        string catalogConnectionString,
        string directory,
        Action<TenantStoreOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        return services.AddTenantStores(catalogConnectionString, directory, configure);
    }

    /// <summary>
    /// The registration behind <see cref="AddElarionSqliteTenantStores"/> and the composition entry's
    /// <c>UseSqliteTenantStores</c>, which accepts a missing catalog or directory: the host is then built and never
    /// opens a file (the schema export), and the composition's start check refuses to start it.
    /// </summary>
    internal static IServiceCollection AddTenantStores(
        this IServiceCollection services,
        string? catalogConnectionString,
        string? directory,
        Action<TenantStoreOptions>? configure) {
        services.AddElarionTenantScoping();
        if (catalogConnectionString is null) {
            services.TryAddSingleton<DbDataSource>(static _ => throw new InvalidOperationException(
                "The host keeps a store per tenant on SQLite without the tenant catalog's connection string."));
            services.AddElarionSqlDatabase(static sp => sp.GetRequiredService<DbDataSource>());
        }
        else {
            services.AddElarionSqlite(catalogConnectionString);
        }

        return services.AddElarionTenantStores(
            _ => catalogConnectionString is null
                ? throw new InvalidOperationException(
                    "The host keeps a store per tenant on SQLite without the tenant catalog's connection string.")
                : directory is null
                    ? throw new InvalidOperationException(MissingDirectory)
                    : new SqliteTenantStoreProvider(catalogConnectionString, directory),
            configure);
    }

    /// <summary>What the start check says when the directory of the tenants' files is missing.</summary>
    internal const string MissingDirectory =
        "The host keeps a store per tenant on SQLite without the directory its tenants' files are kept in.";
}
