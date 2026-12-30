using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;

namespace Elarion.MultiTenancy;

/// <summary>
/// The store of a scope in a host with tenants (ADR-0327): the tenant's, the application's own one in a scope that declared it or for a
/// caller who works for the whole application, and none while no tenant is resolved, in which case nothing is shared.
/// </summary>
internal sealed class TenantScopeStore(ITenantContext tenant, WholeApplicationCaller caller) : IScopeStore {
    /// <inheritdoc />
    public StoreScope Current => tenant.IsOwnStore
        ? StoreScope.Own
        : tenant.TenantId is { Length: > 0 } id ? StoreScope.Of(id) : StoreScope.None;

    /// <inheritdoc />
    public bool CallerWorksForAllStores => caller.IsOne || caller.ChoseTheTenant;
}
