namespace Elarion.Abstractions.ClientEvents;

/// <summary>
/// The audience of a single client-event publish: everyone on the topic (<see cref="Global"/>), one user
/// (<see cref="User"/>), the subscribers of an application-defined resource key (<see cref="Resource"/>), or, on a
/// <see cref="PerTenantAttribute">per-tenant</see> topic, the subscribers in one tenant (<see cref="Tenant"/>) or
/// in none (<see cref="NoTenant"/>).
/// </summary>
/// <remarks>
/// Scope is data computed at publish time (e.g. <c>ClientEventScope.Resource($"customer:{evt.CustomerId}")</c>)
/// — which is why audience routing is an argument and not an attribute. The <see langword="default"/> value is
/// <see cref="Global"/>.
/// </remarks>
public readonly record struct ClientEventScope {
    private ClientEventScope(ClientEventScopeKind kind, string? value) {
        Kind = kind;
        Value = value;
    }

    /// <summary>The audience kind.</summary>
    public ClientEventScopeKind Kind { get; }

    /// <summary>The user id (<see cref="ClientEventScopeKind.User"/>), resource key
    /// (<see cref="ClientEventScopeKind.Resource"/>) or tenant id (<see cref="ClientEventScopeKind.Tenant"/>);
    /// <see langword="null"/> for <see cref="Global"/> and <see cref="NoTenant"/>.</summary>
    public string? Value { get; }

    /// <summary>Every subscriber of the topic. Refused on a <see cref="PerTenantAttribute">per-tenant</see>
    /// topic: publish for <see cref="Tenant"/> or <see cref="NoTenant"/> there.</summary>
    public static ClientEventScope Global { get; } = new(ClientEventScopeKind.Global, null);

    /// <summary>
    /// The subscribers of a <see cref="PerTenantAttribute">per-tenant</see> topic who are in no tenant: those who
    /// opened their stream outside every tenant or in the system scope, and every subscriber of a host without
    /// multi-tenancy. A publish for a tenant does not reach them; publish for this scope as well when they should
    /// be told. Refused on a topic that is not per tenant.
    /// </summary>
    public static ClientEventScope NoTenant { get; } = new(ClientEventScopeKind.NoTenant, null);

    /// <summary>The subscribers authenticated as <paramref name="userId"/>.</summary>
    public static ClientEventScope User(string userId) {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        return new ClientEventScope(ClientEventScopeKind.User, userId);
    }

    /// <summary>The subscribers of the application-defined resource <paramref name="key"/>.</summary>
    public static ClientEventScope Resource(string key) {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return new ClientEventScope(ClientEventScopeKind.Resource, key);
    }

    /// <summary>
    /// The subscribers of a <see cref="PerTenantAttribute">per-tenant</see> topic who opened their stream in the
    /// tenant <paramref name="tenantId"/>. Refused on a topic that is not per tenant.
    /// </summary>
    /// <param name="tenantId">The tenant's id as the tenant context reports it (<c>ITenantContext.TenantId</c>);
    /// compared ordinally.</param>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see langword="null"/> or empty.</exception>
    public static ClientEventScope Tenant(string tenantId) {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        return new ClientEventScope(ClientEventScopeKind.Tenant, tenantId);
    }
}
