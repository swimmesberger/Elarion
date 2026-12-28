using Elarion.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Wires ASP.NET Core Identity for an Elarion host with its accounts in EF Core: what
/// <see cref="ElarionAspNetIdentityServiceCollectionExtensions.AddElarionIdentity{TUser, TRole}"/> registers, and the EF
/// Core stores against the application's plain <c>DbContext</c>.
/// </summary>
public static class ElarionIdentityServiceCollectionExtensions {
    /// <summary>
    /// Registers ASP.NET Core Identity (<typeparamref name="TUser"/>/<typeparamref name="TRole"/>) backed by
    /// <typeparamref name="TDbContext"/>, maps <see cref="Elarion.Abstractions.Identity.ICurrentUser"/> to the
    /// Identity claim types, and registers the Elarion authorizer so handler <c>[Require*]</c> attributes are
    /// enforced against the signed-in principal.
    /// </summary>
    public static IdentityBuilder AddElarionIdentity<TUser, TRole, TDbContext>(
        this IServiceCollection services,
        Action<IdentityOptions>? configureIdentity = null,
        Action<ElarionIdentityOptions>? configure = null)
        where TUser : class
        where TRole : class
        where TDbContext : DbContext {
        return services
            .AddElarionIdentity<TUser, TRole>(configureIdentity, configure)
            .AddEntityFrameworkStores<TDbContext>();
    }
}
