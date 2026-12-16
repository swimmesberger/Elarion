using Elarion.Abstractions.Authorization;
using Elarion.EntityFrameworkCore.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Identity-backed <see cref="IPrincipalDirectory{TKey}"/>.</summary>
public static class IdentityPrincipalDirectoryServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IdentityPrincipalDirectory{TDbContext,TRole,TKey}"/> as the scoped
    /// <see cref="IPrincipalDirectory{TKey}"/>, so a resource rule can list the principals a row is visible to
    /// (<c>WhereAuthorizedFor</c>). A directory the application registered itself is kept (<c>TryAdd</c>).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <typeparam name="TDbContext">The context that maps the Identity model.</typeparam>
    /// <typeparam name="TRole">The role entity.</typeparam>
    /// <typeparam name="TKey">The Identity key type.</typeparam>
    /// <example>
    /// <code>
    /// services.AddElarionIdentityPrincipalDirectory&lt;AppDbContext, ApplicationRole, Guid&gt;();
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionIdentityPrincipalDirectory<TDbContext, TRole, TKey>(
        this IServiceCollection services)
        where TDbContext : DbContext
        where TRole : IdentityRole<TKey>
        where TKey : notnull, IEquatable<TKey> {
        ArgumentNullException.ThrowIfNull(services);

        // The grants are optional: a host without authorization has none.
        services.TryAddScoped<IPrincipalDirectory<TKey>>(static sp => new IdentityPrincipalDirectory<TDbContext, TRole, TKey>(
            sp.GetRequiredService<TDbContext>(), sp.GetService<IPermissionGrants>()));
        return services;
    }
}
