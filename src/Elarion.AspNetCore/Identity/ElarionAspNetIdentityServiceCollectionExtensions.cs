using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Elarion.AspNetCore.Identity;
using Elarion.Authorization;
using Elarion.Identity;
using Microsoft.AspNetCore.Identity;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Wires ASP.NET Core Identity for an Elarion host, whatever keeps its accounts: <c>AddIdentity</c>, the claim mapping of
/// <c>ICurrentUser</c>, and the transport-neutral authorization runtime (ADR-0288). Cookie and authentication policy stays
/// the host's.
/// </summary>
public static class ElarionAspNetIdentityServiceCollectionExtensions {
    /// <summary>
    /// Registers ASP.NET Core Identity for <typeparamref name="TUser"/> and <typeparamref name="TRole"/> without stores, maps
    /// <see cref="Elarion.Abstractions.Identity.ICurrentUser"/> to the Identity claim types, and registers the Elarion
    /// authorizer, so that a handler's <c>[Require*]</c> attributes are enforced against the signed-in principal.
    /// </summary>
    /// <remarks>
    /// The stores are added to the builder it returns: <c>AddElarionPostgreSqlStores</c> of <c>Elarion.Identity.PostgreSql</c>
    /// keeps the accounts on the SQL session. On EF Core, <c>Elarion.AspNetCore.Identity</c> has an overload that takes the
    /// <c>DbContext</c> and adds its stores.
    /// <para>
    /// ASP.NET Core marks <c>AddIdentity</c>, which this calls, as unsupported when trimmed, so a host published with Native AOT
    /// registers the parts instead: <c>AddIdentityCore</c> with <c>AddRoles</c>, <c>AddSignInManager</c> and
    /// <c>AddDefaultTokenProviders</c>, <c>AddIdentityCookies</c>, <c>AddElarionClaimsCurrentUser</c> and
    /// <c>AddElarionAuthorization</c>.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configureIdentity">Configures Identity itself: the password, lockout and sign-in rules.</param>
    /// <param name="configure">Configures what Elarion adds.</param>
    /// <typeparam name="TUser">The application's user type.</typeparam>
    /// <typeparam name="TRole">The application's role type.</typeparam>
    /// <example>
    /// <code>
    /// builder.Services
    ///     .AddElarionIdentity&lt;ApplicationUser, ApplicationRole&gt;()
    ///     .AddElarionPostgreSqlStores&lt;ApplicationUser, ApplicationRole, Guid&gt;();
    /// </code>
    /// </example>
    [RequiresUnreferencedCode(
        "ASP.NET Core's AddIdentity does not support trimming or Native AOT. Register AddIdentityCore and its parts instead: "
        + "https://elarion.wimmesberger.dev/docs/capabilities/identity#native-aot")]
    public static IdentityBuilder AddElarionIdentity<
        TUser, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRole>(
        this IServiceCollection services,
        Action<IdentityOptions>? configureIdentity = null,
        Action<ElarionIdentityOptions>? configure = null)
        where TUser : class
        where TRole : class {
        ArgumentNullException.ThrowIfNull(services);

        var options = new ElarionIdentityOptions();
        configure?.Invoke(options);

        var identityBuilder = services
            .AddIdentity<TUser, TRole>(identityOptions => configureIdentity?.Invoke(identityOptions));
        if (options.AddDefaultTokenProviders) identityBuilder.AddDefaultTokenProviders();

        // Identity issues the standard ClaimTypes; map the current-user snapshot to them (overridable).
        services.AddElarionClaimsCurrentUser(currentUser => {
            currentUser.UserIdClaimType = ClaimTypes.NameIdentifier;
            currentUser.EmailClaimType = ClaimTypes.Email;
            currentUser.RoleClaimType = ClaimTypes.Role;
            options.ConfigureCurrentUser?.Invoke(currentUser);
        });

        // The transport-neutral ClaimsAuthorizer enforces [Require*] against ICurrentUser.
        services.AddElarionAuthorization(authorization => {
            authorization.PermissionClaimType = options.Authorization.PermissionClaimType;
            authorization.ForbiddenMessageFormat = options.Authorization.ForbiddenMessageFormat;
            authorization.UnauthorizedMessage = options.Authorization.UnauthorizedMessage;
        });

        return identityBuilder;
    }
}
