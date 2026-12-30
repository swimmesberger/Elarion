using System.Data.Common;
using Elarion.Abstractions.Hosting;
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
        return tenantId + ".db";
    }

    public DbDataSource CreateDataSource(string location) {
        return new SqliteDataSource(ConnectionString(location));
    }

    public DbDataSource CreateDirectDataSource(string location) {
        return CreateDataSource(location);
    }

    public async Task CreateAsync(string location, CancellationToken cancellationToken) {
        Directory.CreateDirectory(directory);
        var builder = new SqliteConnectionStringBuilder(ConnectionString(location)) {
            Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        };
        await using var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task DropAsync(string location, CancellationToken cancellationToken) {
        // A pooled connection keeps the file open; the pool of this file is cleared before it is deleted.
        using (var connection = new SqliteConnection(ConnectionString(location))) SqliteConnection.ClearPool(connection);
        var path = PathOf(location);
        foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            if (File.Exists(file))
                File.Delete(file);
        return Task.CompletedTask;
    }

    public async Task ExportAsync(string location, Stream destination, CancellationToken cancellationToken) {
        var copy = Path.Combine(Path.GetTempPath(), "elarion-export-" + Guid.NewGuid().ToString("N") + ".db");
        try {
            var builder = new SqliteConnectionStringBuilder(
                ConnectionString(location)) { Pooling = false };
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
        return new SqliteConnectionStringBuilder(catalogConnectionString) { DataSource = PathOf(location) }.ConnectionString;
    }

    // The catalog keeps the file's name, so the directory can move, with a restore or by hand. A catalog from before has a whole
    // path, of which the name counts.
    private string PathOf(string location) {
        return Path.Combine(Path.GetFullPath(directory), Path.GetFileName(location));
    }
}

/// <summary>A store per tenant on SQLite (ADR-0160), for <c>UseTenantStores</c> of <c>Elarion.Tenancy</c>.</summary>
public static class SqliteTenantStores {
    /// <summary>
    /// A file per tenant: <paramref name="catalogConnectionString"/> is the tenant catalog's file (and, as for
    /// <c>AddElarionSqlite</c>, the one the migration plan runs on first); each tenant's store is a file of its own,
    /// <c>{directory}/{tenantId}.db</c>, made at provisioning and deleted at erasure.
    /// </summary>
    /// <param name="catalogConnectionString">
    /// The catalog's file. <see langword="null"/> or blank is for <c>UseTenantStores</c> only: the host is built without it and
    /// refuses to start.
    /// </param>
    /// <param name="directory">
    /// The directory the tenants' files are kept in. Without it no store is opened, and a composed host refuses to start.
    /// </param>
    /// <returns>What <c>UseTenantStores</c> and <c>AddElarionTenantStores</c> take.</returns>
    public static TenantStoreSource In(string? catalogConnectionString, string? directory) {
        return new Source(string.IsNullOrWhiteSpace(catalogConnectionString) ? null : catalogConnectionString,
            string.IsNullOrWhiteSpace(directory) ? null : directory);
    }

    private sealed class Source(string? catalogConnectionString, string? directory) : TenantStoreSource {
        private const string MissingCatalog =
            "The host keeps a store per tenant on SQLite without the tenant catalog's connection string.";

        private const string MissingDirectory =
            "The host keeps a store per tenant on SQLite without the directory its tenants' files are kept in.";

        public override ElarionDatabaseKind Kind => ElarionDatabaseKind.Sqlite;

        public override string? CatalogConnectionString => catalogConnectionString;

        public override void AddCatalog(IServiceCollection services) {
            if (catalogConnectionString is null) {
                services.TryAddSingleton<DbDataSource>(static _ => throw new InvalidOperationException(MissingCatalog));
                services.AddElarionSqlDatabase(static sp => sp.GetRequiredService<DbDataSource>());
                return;
            }

            services.TryAddSqliteBackup(new SqliteBackup(catalogConnectionString,
                () => directory ?? throw new InvalidOperationException(MissingDirectory)));
            services.AddElarionSqlite(catalogConnectionString);
        }

        public override ITenantStoreProvider CreateProvider(IServiceProvider services) {
            return new SqliteTenantStoreProvider(
                catalogConnectionString ?? throw new InvalidOperationException(MissingCatalog),
                directory ?? throw new InvalidOperationException(MissingDirectory));
        }

        public override string? StartGap(IServiceProvider services) {
            return directory is null ? MissingDirectory : null;
        }
    }
}
