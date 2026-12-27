using System.Security.Claims;
using Elarion.AspNetCore.Identity;
using Elarion.Authorization;
using Elarion.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Wires ASP.NET Core Identity for an Elarion host: <c>AddIdentity</c> + EF stores against the application's
/// plain <c>DbContext</c>, the Identity-flavored <c>ICurrentUser</c> claim mapping, and the transport-neutral
/// authorization runtime. What people have open ends when they may sign in no longer. Cookie/authentication policy stays the
/// host's responsibility.
/// </summary>
public static class ElarionIdentityServiceCollectionExtensions {
    /// <summary>
    /// Registers ASP.NET Core Identity (<typeparamref name="TUser"/>/<typeparamref name="TRole"/>) backed by
    /// <typeparamref name="TDbContext"/>, maps <see cref="Elarion.Abstractions.Identity.ICurrentUser"/> to the
    /// Identity claim types, and registers the Elarion authorizer so handler <c>[Require*]</c> attributes are
    /// enforced against the signed-in principal. Registers <see cref="AddElarionIdentitySignInCheck{TUser, TRole}"/> as well.
    /// </summary>
    public static IdentityBuilder AddElarionIdentity<TUser, TRole, TDbContext>(
        this IServiceCollection services,
        Action<IdentityOptions>? configureIdentity = null,
        Action<ElarionIdentityOptions>? configure = null)
        where TUser : class
        where TRole : class
        where TDbContext : DbContext {
        ArgumentNullException.ThrowIfNull(services);

        var options = new ElarionIdentityOptions();
        configure?.Invoke(options);

        var identityBuilder = services
            .AddIdentity<TUser, TRole>(identityOptions => configureIdentity?.Invoke(identityOptions))
            .AddEntityFrameworkStores<TDbContext>();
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

        services.AddElarionIdentitySignInCheck<TUser, TRole>();
        return identityBuilder;
    }

    /// <summary>
    /// Ends the connections and streams of a person who may sign in no longer: who was deleted, is locked out, is refused by
    /// <see cref="SignInManager{TUser}.CanSignInAsync"/> or by <paramref name="canSignIn"/>, lost a role, or whose security stamp
    /// changed, for example with the password. The person's app passwords outlive a changed stamp.
    /// <c>AddElarionIdentity</c> calls it, so a host calls it to add its own rule, or when it sets up Identity itself.
    /// </summary>
    /// <remarks>
    /// It is noticed within a minute. A command that locks somebody out says so with
    /// <see cref="Elarion.Abstractions.Identity.ISignIns.ChangedAsync"/>, and it takes a second. See
    /// <see href="https://elarion.wimmesberger.dev/docs/capabilities/open-sign-ins">Open connections end with the sign-in</see>.
    /// </remarks>
    /// <typeparam name="TUser">The Identity user type.</typeparam>
    /// <typeparam name="TRole">The Identity role type, to tell a role that Identity gave the person from one that a claims
    /// transformation of the application added. Only the first can be lost.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="canSignIn">
    /// The application's own rule beyond Identity's, such as a deactivated flag on the user; false ends what the person has open.
    /// Its second argument is the scope it is asked in. It is asked once per person every 50 seconds, so it must be cheap. Every
    /// rule that is added must hold.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionIdentitySignInCheck&lt;ApplicationUser, ApplicationRole&gt;(
    ///     static (user, _) =&gt; ValueTask.FromResult(user.IsActive));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionIdentitySignInCheck<TUser, TRole>(this IServiceCollection services,
        Func<TUser, IServiceProvider, ValueTask<bool>>? canSignIn = null) where TUser : class where TRole : class {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(new IdentityRoleLookup(static (scope, role) =>
            scope.GetRequiredService<RoleManager<TRole>>().RoleExistsAsync(role)));
        return services.AddIdentitySignInCheck(canSignIn);
    }

    /// <summary>
    /// <see cref="AddElarionIdentitySignInCheck{TUser, TRole}"/> for a host whose Identity has no roles. One that has them does not
    /// start with it, because a lost role would end nothing.
    /// </summary>
    /// <typeparam name="TUser">The Identity user type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="canSignIn">The application's own rule beyond Identity's.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionIdentitySignInCheck<TUser>(this IServiceCollection services,
        Func<TUser, IServiceProvider, ValueTask<bool>>? canSignIn = null) where TUser : class {
        ArgumentNullException.ThrowIfNull(services);
        // Asked at the start and not here: the host may add Identity, or name the roles, after this call.
        services.AddSingleton<IHostedService>(new IdentityRolesAreNamed(services));
        return services.AddIdentitySignInCheck(canSignIn);
    }

    private static IServiceCollection AddIdentitySignInCheck<TUser>(this IServiceCollection services,
        Func<TUser, IServiceProvider, ValueTask<bool>>? canSignIn) where TUser : class {
        if (canSignIn is not null) services.AddSingleton(new IdentitySignInRule<TUser>(canSignIn));
        return services.AddElarionSignInCheck<IdentitySignInCheck<TUser>>();
    }

    private sealed class IdentityRolesAreNamed(IServiceCollection services) : IHostedService {
        public Task StartAsync(CancellationToken cancellationToken) {
            if (services.Any(static service => service.ServiceType == typeof(IdentityRoleLookup))
                || !services.Any(static service => service.ServiceType.IsGenericType
                    && service.ServiceType.GetGenericTypeDefinition() == typeof(RoleManager<>)))
                return Task.CompletedTask;
            throw new InvalidOperationException("ASP.NET Core Identity has roles on this host, and AddElarionIdentitySignInCheck<TUser>() "
                + "cannot tell when a person loses one. Call AddElarionIdentitySignInCheck<TUser, TRole>() instead.");
        }

        public Task StopAsync(CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }
    }
}
