namespace Elarion.Abstractions.MultiTenancy;

/// <summary>
/// The tenant the current unit of work belongs to, and with it the store its SQL session opens (ADR-0327). A scoped service: a handler
/// that works on the data of its tenant needs none of it, because there is only that tenant's data to find.
/// </summary>
/// <remarks>
/// <para>
/// The value comes from the <see cref="ITenantResolver"/>: the tenant the request names, or a claim of the caller. Once found it is kept
/// for the scope, until a different principal is seeded into it; a read that finds none asks again next time, because an HTTP operation
/// shares its request scope with the application's middleware, which may read before the principal is seeded. <see cref="Scope"/> sets it
/// explicitly.
/// </para>
/// <para>
/// <b>Unresolved fails closed.</b> With no tenant and outside the application's own store, the SQL session is refused.
/// </para>
/// <para>
/// <b>The innermost scope wins.</b> <see cref="Scope"/> inside <see cref="OwnStore"/> is work of that one tenant, and
/// <see cref="OwnStore"/> inside <see cref="Scope"/> is work of the whole application. Disposing a handle ends its own scope only, so what
/// was in force around it holds again.
/// </para>
/// </remarks>
public interface ITenantContext {
    /// <summary>The current tenant's id, or <see langword="null"/> when none is resolved.</summary>
    string? TenantId { get; }

    /// <summary>
    /// Whether the scope works in the application's own store, which belongs to no tenant: the scope entered last is an
    /// <see cref="OwnStore"/>, or the caller is in no tenant and holds <see cref="TenancyPermissions.WholeApplication"/>.
    /// </summary>
    bool IsOwnStore { get; }

    /// <summary>
    /// Declares that the work inside is the whole application's and belongs to no tenant: the framework's services, such as the jobs and
    /// the audit trail, then work in the application's own store. A <see cref="Scope"/> entered inside it is work of that tenant until it
    /// is disposed. There is no SQL across tenants: the scope's SQL session is refused, and <c>ISqlOwnStoreSession</c> is the own store's.
    /// </summary>
    /// <returns>A handle that restores the previous state when disposed.</returns>
    /// <example>
    /// <code>
    /// using var _ = tenant.OwnStore();
    /// await jobs.EnqueueAsync(new CloseMonth());     // a job of the whole application, not of the caller's tenant
    /// </code>
    /// </example>
    IDisposable OwnStore();

    /// <summary>
    /// Enters <paramref name="tenantId"/> explicitly, whatever the resolver would produce and whatever is around it. For work that knows its
    /// tenant from elsewhere, such as an asynchronous lookup. Work for every tenant uses <c>ITenantLoop</c>, which creates a scope
    /// for each: a scope whose SQL session was used in one tenant cannot be used in another.
    /// </summary>
    /// <param name="tenantId">The tenant to enter. Must not be empty.</param>
    /// <returns>A handle that restores the previous state when disposed.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="tenantId"/> is empty or whitespace.</exception>
    IDisposable Scope(string tenantId);
}
