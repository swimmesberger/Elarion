using Elarion;
using Elarion.Abstractions.Authorization;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds the app-password authentication scheme (ADR-0111).</summary>
public static class AppPasswordAuthenticationExtensions {
    /// <summary>
    /// Adds the app-password scheme under <see cref="AppPasswordAuthenticationDefaults.AuthenticationScheme"/>. It is not
    /// made the default scheme: name it on the routes calendar apps use (the DAV route group does), so an app password
    /// authenticates nothing else and the browser's credential authenticates nothing there.
    /// </summary>
    /// <remarks>
    /// The host fails to start when the principal cannot be created: set
    /// <see cref="AppPasswordAuthenticationEvents.OnCreatePrincipal"/>, name an
    /// <see cref="AuthenticationSchemeOptions.EventsType"/>, or call
    /// <see cref="AddElarionIdentityAppPasswordPrincipals{TUser}"/>. Credentials are checked through
    /// <see cref="IAppPasswords"/> unless <see cref="AppPasswordAuthenticationEvents.OnVerifyCredential"/> is replaced.
    /// </remarks>
    /// <param name="builder">The authentication builder.</param>
    /// <param name="configure">Configures the options and the events.</param>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionPostgreSqlAppPasswords(
    ///     builder.Configuration.GetSection(AppPasswordOptions.SectionName));
    /// builder.Services.AddElarionIdentityAppPasswordPrincipals&lt;AppUser&gt;();
    /// builder.Services.AddAuthentication().AddElarionAppPasswordAuthentication(o => o.Realm = "Example");
    /// </code>
    /// </example>
    public static AuthenticationBuilder AddElarionAppPasswordAuthentication(
        this AuthenticationBuilder builder,
        Action<AppPasswordAuthenticationOptions>? configure = null) {
        return builder.AddElarionAppPasswordAuthentication(
            AppPasswordAuthenticationDefaults.AuthenticationScheme, configure);
    }

    /// <summary>Adds the app-password scheme under <paramref name="authenticationScheme"/>.</summary>
    /// <param name="builder">The authentication builder.</param>
    /// <param name="authenticationScheme">The scheme name.</param>
    /// <param name="configure">Configures the options and the events.</param>
    public static AuthenticationBuilder AddElarionAppPasswordAuthentication(
        this AuthenticationBuilder builder,
        string authenticationScheme,
        Action<AppPasswordAuthenticationOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(authenticationScheme);
        builder.Services.TryAddEnumerable(ServiceDescriptor
            .Singleton<IValidateOptions<AppPasswordAuthenticationOptions>, AppPasswordAuthenticationOptionsValidator>());
        builder.Services.AddOptions<AppPasswordAuthenticationOptions>(authenticationScheme).ValidateOnStart();
        // How a client sends it, for the OpenAPI document (ADR-0238). The feed token the scheme also reads comes from the
        // path, which OpenAPI cannot describe as a credential.
        builder.Services.AddSingleton(AuthenticationSchemeDescription.Basic(authenticationScheme) with {
            Description = "An app password: the user name and the app password with HTTP Basic."
        });
        return builder.AddScheme<AppPasswordAuthenticationOptions, AppPasswordAuthenticationHandler>(
            authenticationScheme, AppPasswordAuthenticationDefaults.DisplayName, configure);
    }

    /// <summary>
    /// Creates the principal of an app-password request through ASP.NET Core Identity, when
    /// <see cref="AppPasswordAuthenticationEvents.OnCreatePrincipal"/> is not set: the user is found with
    /// <c>UserManager&lt;TUser&gt;.FindByIdAsync</c>; refused when missing, locked out, refused by
    /// <c>SignInManager&lt;TUser&gt;.CanSignInAsync</c> (when a sign-in manager is registered: confirmed e-mail or phone,
    /// <c>IUserConfirmation&lt;TUser&gt;</c>, or the application's override) or by <paramref name="canSignIn"/>; and signed
    /// in with the claims of <c>IUserClaimsPrincipalFactory&lt;TUser&gt;</c>, on every request, so a deleted, locked or
    /// deactivated account stops syncing at once. Requires the Identity services (<c>AddIdentityCore&lt;TUser&gt;()</c> or
    /// <c>AddElarionIdentity</c>).
    /// </summary>
    /// <typeparam name="TUser">The Identity user type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="canSignIn">
    /// The application's own rule whether the account may sign in now (deactivated, past its end date), or
    /// <see langword="null"/>; <see langword="false"/> refuses the request. Its context gives the request's services.
    /// </param>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionIdentityAppPasswordPrincipals&lt;AppUser&gt;(
    ///     (user, context) =&gt; ValueTask.FromResult(user.IsActive));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionIdentityAppPasswordPrincipals<TUser>(this IServiceCollection services,
        Func<TUser, AppPasswordPrincipalContext, ValueTask<bool>>? canSignIn = null)
        where TUser : class {
        ArgumentNullException.ThrowIfNull(services);
        services.RemoveAll<IAppPasswordPrincipalFactory>();
        services.AddSingleton<IAppPasswordPrincipalFactory>(new IdentityAppPasswordPrincipalFactory<TUser>(canSignIn));
        return services;
    }
}
