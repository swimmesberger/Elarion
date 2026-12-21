using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// What both schemes do with a credential their options found: verify it, check its scope, create the principal, add the
/// claims and run the events in order, and answer a refusal with the challenges of the scheme. Hand-written over
/// <see cref="AuthenticationHandler{TOptions}"/> with no reflection, so it is NativeAOT-safe.
/// </summary>
/// <typeparam name="TOptions">The options of the scheme.</typeparam>
internal abstract class AppPasswordSchemeHandler<TOptions>(
    IOptionsMonitor<TOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<TOptions>(options, logger, encoder) where TOptions : AppPasswordSchemeOptions, new() {
    // A credential longer than this is refused unread: the secret is capped at 512 characters, and a user name is an e-mail
    // address or an id.
    private const int MaxCredentialLength = 4096;

    private new AppPasswordAuthenticationEvents Events {
        get => (AppPasswordAuthenticationEvents)base.Events!;
        set => base.Events = value;
    }

    protected override Task<object> CreateEventsAsync() {
        return Task.FromResult<object>(new AppPasswordAuthenticationEvents());
    }

    /// <summary>
    /// The scheme's own rules for a verified credential of a scope it accepts. Null refuses; otherwise the names of the
    /// caller's permission ceiling, and an empty list for a caller without one.
    /// </summary>
    protected abstract ValueTask<IReadOnlyList<string>?> AdmitAsync(AppPasswordCredentialKind kind, string? userName,
        AppPasswordMatch match);

    /// <summary>Whether <paramref name="userName"/>, sent over HTTP Basic, is one the scheme takes at all.</summary>
    protected virtual bool AcceptsUserName(string userName) {
        return true;
    }

    /// <summary>The challenges the scheme answers a refused (<paramref name="refused"/>) or missing credential with.</summary>
    protected abstract IEnumerable<AppPasswordChallenge> CreateChallenges(bool refused);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync() {
        if (Options.Locate(Request, out var secret) is not { } kind) return AuthenticateResult.NoResult();
        if (secret.Length > MaxCredentialLength) return AuthenticateResult.Fail("The credential is too long.");

        string? userName = null;
        if (kind == AppPasswordCredentialKind.Basic) {
            if (!BasicCredentials.TryDecode(secret, out var decodedUser, out var decodedSecret))
                return AuthenticateResult.Fail("The Basic credential is malformed.");
            if (!AcceptsUserName(decodedUser))
                return AuthenticateResult.Fail("The scheme does not take this user name.");
            userName = decodedUser;
            secret = decodedSecret;
        }

        if (secret.Length == 0) return AuthenticateResult.Fail("The credential is empty.");

        var match = await Events
            .VerifyCredential(new AppPasswordCredentialContext(Context, Scheme, Options, kind, userName, secret))
            .ConfigureAwait(false);
        // Checked here whatever the verifier: which scopes a scheme takes is not up to it.
        if (match is null || !Options.Accepts(kind, match.Scope))
            return AuthenticateResult.Fail("The app password is unknown, revoked, expired or of another scope.");

        if (kind == AppPasswordCredentialKind.Basic
            && !await Events.ValidateUserName(new AppPasswordUserNameContext(Context, Scheme, Options, userName!, match))
                .ConfigureAwait(false))
            return AuthenticateResult.Fail("The user name does not belong to the app password.");

        if (await AdmitAsync(kind, userName, match).ConfigureAwait(false) is not { } ceiling)
            return AuthenticateResult.Fail("The app password's scope does not cover the request.");

        var principalContext = new AppPasswordPrincipalContext(Context, Scheme, Options, kind, userName, match);
        var principal = await (match.PrincipalKind == AppPasswordPrincipalKind.ServiceAccount
            ? Events.CreateServiceAccountPrincipal(principalContext)
            : Events.CreatePrincipal(principalContext)).ConfigureAwait(false);
        if (principal is null) return AuthenticateResult.Fail("The app password's owner may not sign in.");

        principal = AppPasswordPrincipals.WithClaims(principal, match, ceiling, Scheme.Name, ClaimsIssuer);
        await Events
            .Authenticated(new AppPasswordAuthenticatedContext(Context, Scheme, Options, kind, userName, match, principal))
            .ConfigureAwait(false);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties) {
        var failure = (await HandleAuthenticateOnceSafeAsync().ConfigureAwait(false)).Failure;
        var context = new AppPasswordChallengeContext(Context, Scheme, Options, failure,
            CreateChallenges(failure is not null));
        await Events.Challenge(context).ConfigureAwait(false);
        if (!context.Handled) context.Apply();
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) {
        // No challenge: the credential is fine, its caller may not do this, and asking for it again would not help.
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
