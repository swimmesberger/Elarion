using System.Data.Common;
using Elarion.Migrations;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql.Tenancy;

/// <summary>How a host keeps its tenants' stores (ADR-0160).</summary>
public sealed class TenantStoreOptions {
    /// <summary>
    /// The one tenant of an <b>instance per tenant</b>: when set, the configured database is both the catalog and this
    /// tenant's store, every scope is inside this tenant, and no other tenant can be provisioned. The same application
    /// then runs unchanged as a store per tenant once this is left unset: moving between the two is configuration.
    /// <see langword="null"/>, the default, keeps a store per tenant.
    /// </summary>
    public string? Tenant { get; set; }

    /// <summary>How many tenant stores the migration plan runs on at a time. The default is four.</summary>
    public int MigrationConcurrency { get; set; } = 4;

    /// <summary>
    /// How many tenant stores the framework's background work runs in at a time on a node: the
    /// purges and the sweeps, each of which visits every tenant store the node serves once per cycle (ADR-0164). The
    /// default is four.
    /// </summary>
    public int BackgroundConcurrency { get; set; } = 4;

    /// <summary>
    /// How often every node reads the tenant catalog again, which is how a suspension, an erasure or a tenant provisioned
    /// on another node reaches it. The node that made the change knows it at once. The default is ten seconds.
    /// </summary>
    public TimeSpan CatalogRefreshInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a tenant's connection pool stays open while no scope uses it; it is opened again on first use. The
    /// default is five minutes.
    /// </summary>
    public TimeSpan PoolIdleTimeout { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// The provider half of a store per tenant (ADR-0160): what only the database's own provider can do with a tenant's
/// store. <c>Elarion.Sql.PostgreSql</c> keeps a database per tenant on the catalog's server; <c>Elarion.Sql.Sqlite</c> a
/// file per tenant in a directory. A <see langword="null"/> location is the configured database, which an instance for
/// one tenant uses as its tenant's store.
/// </summary>
public interface ITenantStoreProvider {
    /// <summary>Where a new tenant's store goes: a database name, a file path.</summary>
    /// <exception cref="ArgumentException">The provider cannot place a store for this id (a name too long).</exception>
    string Locate(string tenantId);

    /// <summary>
    /// A data source for serving the tenant of the store at <paramref name="location"/>, with a small pool that opens on
    /// first use and closes its connections when they are idle. It may lead through a pooler that shares sessions. The
    /// caller disposes it.
    /// </summary>
    DbDataSource CreateDataSource(string location);

    /// <summary>
    /// A data source whose connections are sessions on the store at <paramref name="location"/> itself, for the migration
    /// plan and the database tools. The caller disposes it.
    /// </summary>
    DbDataSource CreateDirectDataSource(string location);

    /// <summary>Creates the store at <paramref name="location"/>, empty, unless it exists.</summary>
    Task CreateAsync(string location, CancellationToken cancellationToken);

    /// <summary>Drops the store at <paramref name="location"/> with every connection to it, if it exists.</summary>
    Task DropAsync(string location, CancellationToken cancellationToken);

    /// <summary>Writes the whole store at <paramref name="location"/> to <paramref name="destination"/>.</summary>
    Task ExportAsync(string? location, Stream destination, CancellationToken cancellationToken);

    /// <summary>
    /// The migration plan's database over <paramref name="dataSource"/>, one of <see cref="CreateDirectDataSource"/>, with
    /// the plan's options.
    /// </summary>
    IMigrationDatabase CreateMigrationDatabase(DbDataSource dataSource, MigrationOptions options, ILogger? logger);

    /// <summary>
    /// The database tools on the store at <paramref name="location"/>, over <paramref name="dataSource"/>, one of
    /// <see cref="CreateDirectDataSource"/> (ADR-0166): the database commands check its drift, the test fixture empties its
    /// tables.
    /// </summary>
    IMigrationDatabaseTools CreateTools(string location, DbDataSource dataSource);
}
