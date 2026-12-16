using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Diagnostics;
using Elarion.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the transport-neutral, claims-based <see cref="ICurrentUser"/> implementation
/// (<see cref="ClaimsPrincipalCurrentUser"/>) and its dispatch-scope initializer. No ASP.NET dependency, so a
/// gRPC, console, or any custom transport gets <c>ICurrentUser</c> + authorization by referencing only
/// <c>Elarion</c>. The composition entry registers it (ADR-0152); an HTTP host adds <c>app.UseElarion()</c>, which copies the
/// request's principal into it.
/// </summary>
public static class ClaimsCurrentUserServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="ClaimsPrincipalCurrentUser"/> as the scoped <see cref="ICurrentUser"/> and the
    /// initializer that seeds it per dispatch call from the <c>ClaimsPrincipal</c> captured in the
    /// <see cref="DispatchScopeContext"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional claim-type mapping configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddElarionClaimsCurrentUser(
        this IServiceCollection services,
        Action<ClaimsCurrentUserOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var options = new ClaimsCurrentUserOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);

        // The grants are optional: a host without authorization has none, and its callers hold what their claims name.
        services.TryAddScoped<ClaimsPrincipalCurrentUser>(static sp => new ClaimsPrincipalCurrentUser(
            sp.GetRequiredService<ClaimsCurrentUserOptions>(), sp.GetService<IPermissionGrants>()));
        services.TryAddScoped<ICurrentUser>(sp => sp.GetRequiredService<ClaimsPrincipalCurrentUser>());

        // Seed the snapshot into the per-call dispatch scopes (and, on an HTTP host, the request scope via the
        // middleware) from the captured principal. TryAddEnumerable so a host's own initializers compose.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDispatchScopeInitializer, CurrentUserScopeInitializer>());

        // On-by-default user-context trace/log enrichment (ADR-0033): registering current-user support also
        // registers the built-in UserContextEnricher. AddElarionUserContextEnrichment(o => o.Enabled = false) opts out.
        services.AddElarionUserContextEnricherDefault();

        return services;
    }
}
