namespace Elarion.Abstractions.MultiTenancy;

/// <summary>
/// Produces the current tenant's id for a scope. The replaceable half of <see cref="ITenantContext"/>: the shipped one takes the tenant the
/// request named, and otherwise a claim of the caller. An application that knows it from elsewhere registers its own before
/// <c>UseTenantStores</c>.
/// </summary>
/// <remarks>
/// It is synchronous, because the SQL session asks for its database synchronously. An application whose lookup needs I/O does it where
/// awaiting is legal, such as a middleware, and then calls <see cref="ITenantContext.Scope"/> with the result.
/// </remarks>
public interface ITenantResolver {
    /// <summary>
    /// Returns the current tenant id, or <see langword="null"/> when the caller belongs to no tenant. A tenant it returns is kept by
    /// <see cref="ITenantContext"/> for the scope (until a different principal is seeded into it); <see langword="null"/> is not, so the
    /// resolver is asked again on the next read, and must answer that cheaply.
    /// </summary>
    string? Resolve();
}
