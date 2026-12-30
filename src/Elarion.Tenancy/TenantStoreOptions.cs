namespace Elarion.Sql.Tenancy;

/// <summary>How a host keeps its tenants' stores (ADR-0160).</summary>
public sealed class TenantStoreOptions {
    /// <summary>
    /// The claim of a signed-in caller that names their tenant. The default is <c>tenant</c>, which is also the one
    /// <c>[ResourceFilter(TenantClaimType = …)]</c> reads. An application that finds the tenant elsewhere registers its own
    /// <c>ITenantResolver</c>.
    /// </summary>
    public string TenantClaim { get; set; } = "tenant";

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
