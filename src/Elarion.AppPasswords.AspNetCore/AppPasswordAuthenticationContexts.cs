using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// What every app-password event sees: the request, its services, the scheme, how the credential was presented, the
/// Basic user name and the request's cancellation token. The events receive a delegate over a context rather than
/// bound parameters, so the scheme needs no reflection under NativeAOT; <see cref="Services"/> gives the same reach.
/// </summary>
public abstract class AppPasswordContext : BaseContext<AppPasswordSchemeOptions> {
    /// <summary>Creates the context.</summary>
    protected AppPasswordContext(
        HttpContext context,
        AuthenticationScheme scheme,
        AppPasswordSchemeOptions options,
        AppPasswordCredentialKind credentialKind,
        string? userName)
        : base(context, scheme, options) {
        CredentialKind = credentialKind;
        UserName = userName;
    }

    /// <summary>The request scope's services.</summary>
    public IServiceProvider Services => HttpContext.RequestServices;

    /// <summary>How the client presented its credential.</summary>
    public AppPasswordCredentialKind CredentialKind { get; }

    /// <summary>The user name the client sent over HTTP Basic; <see langword="null"/> when the credential came another way.</summary>
    public string? UserName { get; }

    /// <summary>The request's cancellation token (<see cref="HttpContext.RequestAborted"/>).</summary>
    public CancellationToken CancellationToken => HttpContext.RequestAborted;
}

/// <summary>The context of <see cref="AppPasswordAuthenticationEvents.OnVerifyCredential"/>.</summary>
public sealed class AppPasswordCredentialContext : AppPasswordContext {
    /// <summary>Creates the context.</summary>
    public AppPasswordCredentialContext(
        HttpContext context,
        AuthenticationScheme scheme,
        AppPasswordSchemeOptions options,
        AppPasswordCredentialKind credentialKind,
        string? userName,
        string secret)
        : base(context, scheme, options, credentialKind, userName) {
        Secret = secret;
    }

    /// <summary>
    /// The secret the client sent: the Basic password, the feed token, the Bearer token or the value of a named header. Never
    /// log it.
    /// </summary>
    public string Secret { get; }

    /// <summary>
    /// Whether the scheme takes an app password of <paramref name="scope"/> for this request. The app-password scheme takes
    /// <see cref="AppPasswordScopeKind.Dav"/> over HTTP Basic and <see cref="AppPasswordScopeKind.CalendarFeed"/> as a feed
    /// token. The API token scheme takes <see cref="AppPasswordScopeKind.Api"/>, unless the host turned it off, and the
    /// application scopes the host named. A match of another scope is refused, whatever the verifier.
    /// </summary>
    /// <param name="scope">The scope of the credential.</param>
    public bool Accepts(AppPasswordScope scope) {
        ArgumentNullException.ThrowIfNull(scope);
        return Options.Accepts(CredentialKind, scope);
    }
}

/// <summary>The context of <see cref="AppPasswordAuthenticationEvents.OnValidateUserName"/>.</summary>
public sealed class AppPasswordUserNameContext : AppPasswordContext {
    /// <summary>Creates the context.</summary>
    public AppPasswordUserNameContext(
        HttpContext context,
        AuthenticationScheme scheme,
        AppPasswordSchemeOptions options,
        string userName,
        AppPasswordMatch match)
        : base(context, scheme, options, AppPasswordCredentialKind.Basic, userName) {
        Match = match;
    }

    /// <summary>The verified credential.</summary>
    public AppPasswordMatch Match { get; }

    /// <summary>The user name the client sent over HTTP Basic.</summary>
    public new string UserName => base.UserName!;
}

/// <summary>
/// The context of an application scope's check, given to <see cref="ApiTokenAuthenticationOptions.AcceptScope"/>. The
/// request is not signed in yet: <see cref="HttpContext.User"/> is not the token's caller.
/// </summary>
public sealed class AppPasswordScopeContext : AppPasswordContext {
    /// <summary>Creates the context.</summary>
    public AppPasswordScopeContext(
        HttpContext context,
        AuthenticationScheme scheme,
        AppPasswordSchemeOptions options,
        AppPasswordCredentialKind credentialKind,
        string? userName,
        AppPasswordMatch match)
        : base(context, scheme, options, credentialKind, userName) {
        Match = match;
    }

    /// <summary>
    /// The verified credential; <see cref="AppPasswordScope.Argument"/> of its scope is what the check reads.
    /// </summary>
    public AppPasswordMatch Match { get; }
}

/// <summary>
/// The context of <see cref="AppPasswordAuthenticationEvents.OnCreatePrincipal"/> and
/// <see cref="AppPasswordAuthenticationEvents.OnCreateServiceAccountPrincipal"/>.
/// </summary>
public sealed class AppPasswordPrincipalContext : AppPasswordContext {
    /// <summary>Creates the context.</summary>
    public AppPasswordPrincipalContext(
        HttpContext context,
        AuthenticationScheme scheme,
        AppPasswordSchemeOptions options,
        AppPasswordCredentialKind credentialKind,
        string? userName,
        AppPasswordMatch match)
        : base(context, scheme, options, credentialKind, userName) {
        Match = match;
    }

    /// <summary>
    /// The verified credential; <see cref="AppPasswordMatch.UserId"/> is the user, or the service account, to sign in.
    /// </summary>
    public AppPasswordMatch Match { get; }
}

/// <summary>The context of <see cref="AppPasswordAuthenticationEvents.OnAuthenticated"/>.</summary>
public sealed class AppPasswordAuthenticatedContext : AppPasswordContext {
    /// <summary>Creates the context.</summary>
    public AppPasswordAuthenticatedContext(
        HttpContext context,
        AuthenticationScheme scheme,
        AppPasswordSchemeOptions options,
        AppPasswordCredentialKind credentialKind,
        string? userName,
        AppPasswordMatch match,
        ClaimsPrincipal principal)
        : base(context, scheme, options, credentialKind, userName) {
        Match = match;
        Principal = principal;
    }

    /// <summary>The verified credential.</summary>
    public AppPasswordMatch Match { get; }

    /// <summary>The principal the request is signed in as, with the app-password claims.</summary>
    public ClaimsPrincipal Principal { get; }
}

/// <summary>
/// The context of <see cref="AppPasswordAuthenticationEvents.OnChallenge"/>: the challenges a <c>401</c> answer is about to
/// send, which the host changes, adds to or removes.
/// </summary>
public sealed class AppPasswordChallengeContext : BaseContext<AppPasswordSchemeOptions> {
    private bool _applied;

    /// <summary>Creates the context.</summary>
    public AppPasswordChallengeContext(
        HttpContext context,
        AuthenticationScheme scheme,
        AppPasswordSchemeOptions options,
        Exception? authenticateFailure,
        IEnumerable<AppPasswordChallenge> challenges)
        : base(context, scheme, options) {
        AuthenticateFailure = authenticateFailure;
        Challenges = [.. challenges];
    }

    /// <summary>The request scope's services.</summary>
    public IServiceProvider Services => HttpContext.RequestServices;

    /// <summary>The request's cancellation token (<see cref="HttpContext.RequestAborted"/>).</summary>
    public CancellationToken CancellationToken => HttpContext.RequestAborted;

    /// <summary>
    /// Why the credential was refused, for a log; <see langword="null"/> when the request carried none. Do not send it to the
    /// client: it tells an unknown secret from a wrong user name.
    /// </summary>
    public Exception? AuthenticateFailure { get; }

    /// <summary>The challenges, each sent as one <c>WWW-Authenticate</c> header in this order; filled with the scheme's own.</summary>
    public IList<AppPasswordChallenge> Challenges { get; }

    /// <summary>Whether the event answered the request itself.</summary>
    public bool Handled { get; private set; }

    /// <summary>
    /// Sets the status <c>401</c> and writes <see cref="Challenges"/> to the response now, so the event can write a body
    /// after them. Without it, this happens when the event returns. A second call changes nothing.
    /// </summary>
    public void Apply() {
        if (_applied) return;
        _applied = true;
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        foreach (var challenge in Challenges) Response.Headers.Append(HeaderNames.WWWAuthenticate, challenge.ToString());
    }

    /// <summary>Leaves the answer to the event: the scheme sets no status and writes no challenge.</summary>
    public void HandleResponse() {
        Handled = true;
    }
}
