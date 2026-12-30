using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// What happens between the credential and the principal, in order: <see cref="OnVerifyCredential"/>,
/// <see cref="OnValidateUserName"/> (HTTP Basic only), <see cref="OnCreatePrincipal"/> for a person or
/// <see cref="OnCreateServiceAccountPrincipal"/> for a service account, and <see cref="OnAuthenticated"/> (ADR-0111).
/// <see cref="OnChallenge"/> shapes the <c>401</c> of a refused or missing credential (ADR-0256). Set the delegates where the scheme is added, or subclass this type,
/// override the virtual methods, register the subclass and name it in
/// <see cref="Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions.EventsType"/>, as with <c>JwtBearerEvents</c>.
/// </summary>
/// <example>
/// <code>
/// builder.Services.AddAuthentication().AddElarionAppPasswordAuthentication(o => {
///     o.Events.OnCreatePrincipal = async ctx => {
///         var accounts = ctx.Services.GetRequiredService&lt;AccountService&gt;();
///         return await accounts.CreatePrincipalAsync(ctx.Match.UserId, ctx.CancellationToken);   // null refuses
///     };
/// });
/// </code>
/// </example>
public class AppPasswordAuthenticationEvents {
    /// <summary>
    /// Checks the secret and returns its match, or <see langword="null"/> to refuse. The default checks Elarion's
    /// store through <see cref="IAppPasswords"/> for a scope the scheme accepts. An application with credentials of its own
    /// sets this and needs no store: <see cref="IAppPasswords"/> and <see cref="IAppPasswordStore"/> are then never
    /// resolved. Whatever it returns, the scheme refuses a match whose scope
    /// <see cref="AppPasswordCredentialContext.Accepts"/> does not take.
    /// </summary>
    public Func<AppPasswordCredentialContext, ValueTask<AppPasswordMatch?>> OnVerifyCredential { get; set; } =
        VerifyWithAppPasswordsAsync;

    /// <summary>
    /// Checks the HTTP Basic user name against the match; <see langword="false"/> refuses. Default: not checked, since
    /// the secret identifies the credential. Not run for a credential that came another way, without a user name.
    /// </summary>
    public Func<AppPasswordUserNameContext, ValueTask<bool>> OnValidateUserName { get; set; } =
        static _ => ValueTask.FromResult(true);

    /// <summary>
    /// Creates the principal of the person <see cref="AppPasswordMatch.UserId"/> on every request; <see langword="null"/> refuses
    /// (a deactivated or deleted account). No default: when it is not set, the registered
    /// <see cref="IAppPasswordPrincipalFactory"/> is used, which
    /// <c>AddElarionIdentityAppPasswordPrincipals&lt;TUser&gt;()</c> registers for ASP.NET Core Identity; with neither,
    /// the host fails to start.
    /// </summary>
    public Func<AppPasswordPrincipalContext, ValueTask<ClaimsPrincipal?>>? OnCreatePrincipal { get; set; }

    /// <summary>
    /// Creates the principal of a service account on every request; <see langword="null"/> refuses. Default: what
    /// <see cref="IServiceAccountPrincipals"/> makes of <see cref="AppPasswordMatch.ServiceAccount"/>, with its id, name, roles
    /// and permissions. Claims of the application come from an <see cref="IServiceAccountClaims"/>. Set this for what
    /// depends on the request or the app password, and call the default first: a principal made from nothing lacks the
    /// account's permissions.
    /// </summary>
    /// <example>
    /// <code>
    /// var create = o.Events.OnCreateServiceAccountPrincipal;
    /// o.Events.OnCreateServiceAccountPrincipal = ctx =&gt; IsFromTheBuildNetwork(ctx.Request)
    ///     ? create(ctx)
    ///     : ValueTask.FromResult&lt;ClaimsPrincipal?&gt;(null);   // refuses
    /// </code>
    /// </example>
    public Func<AppPasswordPrincipalContext, ValueTask<ClaimsPrincipal?>> OnCreateServiceAccountPrincipal { get; set; } =
        CreateWithServiceAccountPrincipalsAsync;

    /// <summary>Observes a successful authentication, for audit and metrics. Default: nothing.</summary>
    public Func<AppPasswordAuthenticatedContext, ValueTask> OnAuthenticated { get; set; } =
        static _ => ValueTask.CompletedTask;

    /// <summary>
    /// Shapes the answer to a refused or missing credential, before it is sent: changes, adds or removes a challenge, or
    /// answers the request itself. Default: nothing, so the scheme's own challenges are sent. Not run for a refused feed
    /// token, which is answered <c>404</c>, nor for a request
    /// <see cref="AppPasswordSchemeOptions.ForwardWithoutCredentialTo"/> forwards, which the other scheme challenges.
    /// </summary>
    /// <example>
    /// <code>
    /// o.Events.OnChallenge = ctx =&gt; {
    ///     // A client of this protocol asks the token endpoint the challenge names.
    ///     ctx.Challenges.Clear();
    ///     ctx.Challenges.Add(new AppPasswordChallenge("Bearer") {
    ///         Parameters = {
    ///             ["realm"] = "https://example.com/token",
    ///             ["service"] = "example.com",
    ///             ["scope"] = ScopeOf(ctx.Request),
    ///         },
    ///     });
    ///     return ValueTask.CompletedTask;
    /// };
    /// </code>
    /// </example>
    public Func<AppPasswordChallengeContext, ValueTask> OnChallenge { get; set; } =
        static _ => ValueTask.CompletedTask;

    /// <summary>Runs <see cref="OnVerifyCredential"/>.</summary>
    public virtual ValueTask<AppPasswordMatch?> VerifyCredential(AppPasswordCredentialContext context) {
        return OnVerifyCredential(context);
    }

    /// <summary>Runs <see cref="OnValidateUserName"/>.</summary>
    public virtual ValueTask<bool> ValidateUserName(AppPasswordUserNameContext context) {
        return OnValidateUserName(context);
    }

    /// <summary>Runs <see cref="OnCreatePrincipal"/>, or the registered <see cref="IAppPasswordPrincipalFactory"/>.</summary>
    /// <exception cref="InvalidOperationException">Neither is there.</exception>
    public virtual ValueTask<ClaimsPrincipal?> CreatePrincipal(AppPasswordPrincipalContext context) {
        ArgumentNullException.ThrowIfNull(context);
        if (OnCreatePrincipal is not null) return OnCreatePrincipal(context);
        var factory = context.Services.GetService<IAppPasswordPrincipalFactory>()
                      ?? throw new InvalidOperationException(MissingPrincipalMessage(context.Scheme.Name));
        return factory.CreatePrincipalAsync(context);
    }

    /// <summary>Runs <see cref="OnCreateServiceAccountPrincipal"/>.</summary>
    public virtual ValueTask<ClaimsPrincipal?> CreateServiceAccountPrincipal(AppPasswordPrincipalContext context) {
        return OnCreateServiceAccountPrincipal(context);
    }

    /// <summary>Runs <see cref="OnAuthenticated"/>.</summary>
    public virtual ValueTask Authenticated(AppPasswordAuthenticatedContext context) {
        return OnAuthenticated(context);
    }

    /// <summary>Runs <see cref="OnChallenge"/>.</summary>
    public virtual ValueTask Challenge(AppPasswordChallengeContext context) {
        return OnChallenge(context);
    }

    internal static string MissingPrincipalMessage(string scheme) {
        return $"The app-password scheme '{scheme}' cannot create a principal: set Events.OnCreatePrincipal in "
               + "AddElarionAppPasswordAuthentication(o => ...) or AddElarionApiTokenAuthentication(o => ...), or call "
               + "services.AddElarionIdentityAppPasswordPrincipals<TUser>() to create it through ASP.NET Core Identity.";
    }

    // A verifier of the application's own may name no account: there is nothing to sign in then.
    private static ValueTask<ClaimsPrincipal?> CreateWithServiceAccountPrincipalsAsync(AppPasswordPrincipalContext context) {
        return context.Match.ServiceAccount is { } account
            ? context.Services.GetRequiredService<IServiceAccountPrincipals>()
                .CreateAsync(account, context.Scheme.Name, context.CancellationToken)
            : ValueTask.FromResult<ClaimsPrincipal?>(null);
    }

    private static ValueTask<AppPasswordMatch?> VerifyWithAppPasswordsAsync(AppPasswordCredentialContext context) {
        var appPasswords = context.Services.GetService<IAppPasswords>()
                           ?? throw new InvalidOperationException(
                               "The app-password scheme checks credentials through IAppPasswords, which is not "
                               + "registered. A host composed with AddElarion that injects it nowhere calls "
                               + "elarion.DeclareUse(ElarionCapability.AppPasswords); another one calls "
                               + "AddElarionPostgreSqlAppPasswords(), or sets Events.OnVerifyCredential to a check of its own.");
        return appPasswords.VerifyAsync(context.Secret, context.Accepts, context.CancellationToken);
    }
}

/// <summary>
/// Creates the principal of a person's app-password request when
/// <see cref="AppPasswordAuthenticationEvents.OnCreatePrincipal"/> is not set. <c>AddElarionIdentityAppPasswordPrincipals&lt;TUser&gt;()</c> registers the ASP.NET Core Identity one.
/// </summary>
public interface IAppPasswordPrincipalFactory {
    /// <summary>The principal of <see cref="AppPasswordPrincipalContext.Match"/>'s user, or <see langword="null"/> to refuse.</summary>
    ValueTask<ClaimsPrincipal?> CreatePrincipalAsync(AppPasswordPrincipalContext context);
}
