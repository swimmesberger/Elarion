using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.AspNetCore.Identity;
using Elarion.Authorization;
using Elarion.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Wires ASP.NET Core Identity for an Elarion host, whatever keeps its accounts: <c>AddIdentity</c>, the claim mapping of
/// <c>ICurrentUser</c>, and the transport-neutral authorization runtime (ADR-0288). What people have open ends when they may sign
/// in no longer. Cookie and authentication policy stays the host's.
/// </summary>
public static class ElarionAspNetIdentityServiceCollectionExtensions {
    /// <summary>
    /// Registers ASP.NET Core Identity for <typeparamref name="TUser"/> and <typeparamref name="TRole"/> without stores, maps
    /// <see cref="Elarion.Abstractions.Identity.ICurrentUser"/> to the Identity claim types, and registers the Elarion
    /// authorizer, so that a handler's <c>[Require*]</c> attributes are enforced against the signed-in principal. Registers
    /// <see cref="AddElarionIdentitySignInCheck{TUser, TRole}"/> and <see cref="AddElarionIdentityMails"/> as well.
    /// </summary>
    /// <remarks>
    /// The stores are added to the builder it returns: <c>AddElarionPostgreSqlStores</c> of <c>Elarion.Identity</c>
    /// keeps the accounts on the SQL session. An application whose accounts stay on EF Core adds Microsoft's stores,
    /// <c>AddEntityFrameworkStores&lt;TContext&gt;()</c>, and maps their tables itself.
    /// <para>
    /// ASP.NET Core marks <c>AddIdentity</c>, which this calls, as unsupported when trimmed, so a host published with Native AOT
    /// registers the parts instead: <c>AddIdentityCore</c> with <c>AddRoles</c>, <c>AddSignInManager</c> and
    /// <c>AddDefaultTokenProviders</c>, <c>AddIdentityCookies</c>, <c>AddElarionClaimsCurrentUser</c>,
    /// <c>AddElarionAuthorization</c>, <c>AddElarionIdentitySignInCheck</c> and <c>AddElarionIdentityMails</c>.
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

        services.AddElarionIdentitySignInCheck<TUser, TRole>();
        services.AddElarionIdentityMails();
        return identityBuilder;
    }

    /// <summary>
    /// Sends the mails of ASP.NET Core Identity, such as the link that confirms an address or resets a password, through
    /// <see cref="Elarion.Abstractions.Mail.IMailer"/> as confidential mails. <c>AddElarionIdentity</c> calls it, so a host calls it when it
    /// sets up Identity itself.
    /// </summary>
    /// <remarks>
    /// The words are Identity's until the application registers an <see cref="IEmailSender{TUser}"/>, which can use <c>IMailer</c> itself. An
    /// <see cref="IEmailSender"/> of the application is left as it is. In a host without <c>Elarion.Mail</c> no mail is sent, as without this
    /// call, and the log says so. Call it before <c>AddElarion</c>, which registers the mailer for what sends mails.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionIdentityMails(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHttpContextAccessor();
        // AddApiEndpoints registers the sender that does nothing, and the host may have called it before.
        foreach (var nothing in services.Where(static service => service.ServiceType == typeof(IEmailSender)
                     && service is { IsKeyedService: false } && service.ImplementationType == typeof(NoOpEmailSender)).ToList())
            services.Remove(nothing);
        services.TryAddSingleton(MailerEmailSender.Create);
        // Optional: a host without a mailer starts and says in the log that these mails are not sent.
        if (services.All(static service => service.IsKeyedService
                || service.ImplementationInstance is not ElarionCapabilityUse { Handler: nameof(MailerEmailSender) }))
            services.AddSingleton(new ElarionCapabilityUse {
                Capability = ElarionCapability.Mail, Module = ElarionCapabilityUse.Host, Handler = nameof(MailerEmailSender),
                Contract = typeof(IMailer), IsOptional = true
            });
        return services;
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
