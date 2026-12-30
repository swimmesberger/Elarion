using System.Security.Claims;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.MultiTenancy;

/// <summary>
/// The scoped <see cref="ITenantContext"/>: resolves the tenant through <see cref="ITenantResolver"/> and caches it
/// for the scope once it is found, and carries the explicit <see cref="Scope"/> and <see cref="OwnStore"/>
/// overrides on top of it, of which the innermost one is in force (ADR-0294).
/// </summary>
/// <remarks>
/// <para>
/// State lives on the scoped instance rather than in an <c>AsyncLocal</c>, matching how the framework carries
/// every other per-call value (<c>ICurrentUser</c>, the dispatch scope). A scope is a unit of work, so a scope
/// is the right lifetime for "which tenant is this work for"; a background worker that iterates tenants either
/// creates a scope per tenant or brackets each one with <see cref="Scope"/>.
/// </para>
/// <para>
/// <b>Only a found tenant is cached.</b> An HTTP operation runs in the request scope, which the application's own
/// middleware shares: a read before the principal is seeded (by <c>app.UseElarion()</c>), or before routing produced a
/// route value, finds no tenant yet, and caching that answer would leave the whole request without one. A read that
/// finds none asks the resolver again next time; it costs the resolver's work, which for the claim resolver is a
/// look at <c>ICurrentUser.IsAuthenticated</c>. A found tenant is stable for the scope, until the dispatch-scope rail
/// seeds a different principal into it (a route group that authenticates with its own scheme, a connection whose
/// identity was promoted): the tenant belongs to the principal it was resolved for, so it is resolved again for the
/// new one.
/// </para>
/// <para>
/// The instance belongs to its scope and is not thread-safe: concurrent work inside one scope that enters different
/// tenants is a bug in the caller, as sharing one SQL session across concurrent operations is.
/// </para>
/// </remarks>
/// <param name="resolver">Produces the tenant id when no explicit scope is entered.</param>
/// <param name="caller">Tells whether a caller in no tenant works for the whole application.</param>
internal sealed class TenantContext(ITenantResolver resolver, WholeApplicationCaller? caller = null) : ITenantContext {
    // The scope entered last and not left yet, which is the one in force.
    private EnteredScope? _innermost;
    private string? _resolved;
    private ClaimsPrincipal? _principal;

    /// <inheritdoc />
    public string? TenantId {
        get {
            // The own store keeps answering the tenant it was declared in; IsOwnStore says that it does not count.
            for (var entered = _innermost; entered is not null; entered = entered.Enclosing)
                if (entered is { Left: false, TenantId: { } tenantId })
                    return tenantId;

            // Null is not cached: a tenant that is not there yet (the principal not seeded, no route value) may be
            // there on the next read.
            return _resolved ??= resolver.Resolve();
        }
    }

    /// <inheritdoc />
    public bool IsOwnStore => _innermost is { } entered
        ? entered.TenantId is null
        : caller is not null && TenantId is null && caller.IsOne;

    /// <inheritdoc />
    public IDisposable OwnStore() {
        return _innermost = new EnteredScope(this, _innermost, null);
    }

    /// <inheritdoc />
    public IDisposable Scope(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return _innermost = new EnteredScope(this, _innermost, tenantId);
    }

    /// <summary>
    /// Called when the dispatch-scope rail seeds <paramref name="principal"/> into the scope: a principal other than
    /// the one seeded before drops the tenant resolved so far, so the next read resolves it for the new caller. Seeding
    /// the same principal again (the operation endpoint seeds the request's principal a second time with its
    /// idempotency key) keeps it. An explicit <see cref="Scope"/> and an <see cref="OwnStore"/> are not touched.
    /// </summary>
    internal void PrincipalSeeded(ClaimsPrincipal? principal) {
        if (ReferenceEquals(_principal, principal)) return;

        _principal = principal;
        _resolved = null;
    }

    /// <summary>
    /// One entered scope: a tenant, or the application's own store when <paramref name="tenantId"/> is <see langword="null"/>. Leaving it
    /// ends this scope alone. One left before those inside it stays in the chain, passed over, until they are left too:
    /// restoring a remembered state instead would bring back an own store that has ended.
    /// </summary>
    private sealed class EnteredScope(TenantContext owner, EnteredScope? enclosing, string? tenantId) : IDisposable {
        public EnteredScope? Enclosing => enclosing;

        public string? TenantId => tenantId;

        public bool Left { get; private set; }

        public void Dispose() {
            Left = true;
            while (owner._innermost is { Left: true } left) owner._innermost = left.Enclosing;
        }
    }
}
