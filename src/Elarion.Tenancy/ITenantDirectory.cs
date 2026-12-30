namespace Elarion.Sql.Tenancy;

/// <summary>Whether this node serves a tenant now (<see cref="ITenantDirectory"/>).</summary>
public enum TenantService {
    /// <summary>The catalog knows no such tenant, or it is erased.</summary>
    Unknown,

    /// <summary>The tenant exists and is not served now: it is suspended, being created, or its store waits for a migration.</summary>
    Away,

    /// <summary>The tenant is served.</summary>
    Served
}

/// <summary>
/// What this node knows about the tenants without asking the database: a copy of the catalog, read again every
/// <see cref="TenantStoreOptions.CatalogRefreshInterval"/>. For code that runs on every request; <see cref="ITenantCatalog"/> answers what is
/// stored.
/// </summary>
public interface ITenantDirectory {
    /// <summary>Whether this node serves <paramref name="tenantId"/> now.</summary>
    /// <param name="tenantId">The tenant's id.</param>
    TenantService Find(string tenantId);
}

internal sealed class ServedTenants(TenantDirectory directory, TenantPlan plan) : ITenantDirectory {
    /// <inheritdoc />
    public TenantService Find(string tenantId) {
        return directory.Find(tenantId) switch {
            null or { State: TenantState.Erased } => TenantService.Unknown,
            { State: TenantState.Active } entry when entry.Position.Covers(plan.Required) => TenantService.Served,
            _ => TenantService.Away
        };
    }
}
