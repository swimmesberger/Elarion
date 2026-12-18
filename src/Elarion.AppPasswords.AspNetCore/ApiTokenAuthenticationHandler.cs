using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// The API token scheme (ADR-0237): an app password of scope <c>api</c> as an <c>Authorization: Bearer</c> credential
/// (RFC 6750), then the app-password events in order, without the user-name step. The principal carries the token's
/// permission ceiling, so its caller holds only what both its user and the token hold. Hand-written over
/// <see cref="AuthenticationHandler{TOptions}"/> with no reflection, so it is NativeAOT-safe.
/// </summary>
internal sealed class ApiTokenAuthenticationHandler(
    IOptionsMonitor<AppPasswordAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AppPasswordAuthenticationOptions>(options, logger, encoder) {
    private const string BearerPrefix = "Bearer ";

    // A token longer than this is refused unread: the secret is capped at 512 characters.
    private const int MaxAuthorizationLength = 4096;

    private new AppPasswordAuthenticationEvents Events {
        get => (AppPasswordAuthenticationEvents)base.Events!;
        set => base.Events = value;
    }

    protected override Task<object> CreateEventsAsync() {
        return Task.FromResult<object>(new AppPasswordAuthenticationEvents());
    }

    /// <summary>Whether <paramref name="request"/> carries a Bearer credential, which this scheme reads.</summary>
    internal static bool HasCredential(HttpRequest request) {
        string? authorization = request.Headers.Authorization;
        return authorization is not null && authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase);
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync() {
        string? authorization = Request.Headers.Authorization;
        if (authorization is null || !authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();
        if (authorization.Length > MaxAuthorizationLength) return AuthenticateResult.Fail("The token is too long.");
        var secret = authorization.AsSpan(BearerPrefix.Length).Trim().ToString();
        if (secret.Length == 0) return AuthenticateResult.Fail("The credential is empty.");

        var credential = new AppPasswordCredentialContext(
            Context, Scheme, Options, AppPasswordCredentialKind.Bearer, null, secret);
        var match = await Events.VerifyCredential(credential).ConfigureAwait(false);
        // Checked here whatever the verifier: a calendar app's password or a feed token never works as an API token.
        if (match is null || match.Scope.Kind != AppPasswordScopeKind.Api)
            return AuthenticateResult.Fail("The API token is unknown, revoked, expired or of another scope.");

        var principalContext = new AppPasswordPrincipalContext(
            Context, Scheme, Options, AppPasswordCredentialKind.Bearer, null, match);
        var principal = await Events.CreatePrincipal(principalContext).ConfigureAwait(false);
        if (principal is null) return AuthenticateResult.Fail("The API token's user may not sign in.");

        principal = AppPasswordPrincipals.WithClaims(principal, match, Scheme.Name, ClaimsIssuer);
        await Events.Authenticated(new AppPasswordAuthenticatedContext(
                Context, Scheme, Options, AppPasswordCredentialKind.Bearer, null, match, principal))
            .ConfigureAwait(false);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties) {
        // RFC 6750 §3: a request without a token gets the scheme and realm only; a refused token also says so, so a
        // script tells a revoked or expired token from a missing one.
        var result = await HandleAuthenticateOnceSafeAsync().ConfigureAwait(false);
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.Append(HeaderNames.WWWAuthenticate, result.Failure is null
            ? $"Bearer realm=\"{Options.Realm}\""
            : $"Bearer realm=\"{Options.Realm}\", error=\"invalid_token\"");
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) {
        // No challenge: the token is fine, its caller may not do this, and another token request would not help.
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
