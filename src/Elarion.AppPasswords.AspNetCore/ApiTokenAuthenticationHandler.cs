using System.Text.Encodings.Web;
using Elarion.Abstractions.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// The API token scheme (ADR-0237, ADR-0256): an app password of scope <c>api</c>, or of an application scope the host
/// accepts, over <c>Authorization: Bearer</c> (RFC 6750), in a named header or as the password of HTTP Basic. The principal
/// carries the token's permission ceiling, so its caller holds only what both its owner and the token hold.
/// </summary>
internal sealed class ApiTokenAuthenticationHandler(
    IOptionsMonitor<ApiTokenAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AppPasswordSchemeHandler<ApiTokenAuthenticationOptions>(options, logger, encoder) {
    protected override bool AcceptsUserName(string userName) {
        return Options.BasicUserName is null || string.Equals(userName, Options.BasicUserName, StringComparison.Ordinal);
    }

    // Always at least one name, so the principal always carries a ceiling: without one it would hold all its owner holds.
    protected override async ValueTask<IReadOnlyList<string>?> AdmitAsync(AppPasswordCredentialKind kind, string? userName,
        AppPasswordMatch match) {
        var permissions = match.Scope.Permissions;
        if (Options.CheckOf(match.Scope) is { } check) {
            var result = await check(new AppPasswordScopeContext(Context, Scheme, Options, kind, userName, match))
                .ConfigureAwait(false);
            if (result is not { Accepted: true }) return null;
            permissions = result.Permissions;
        }

        return permissions.Count == 0 ? [PermissionCeiling.Nothing] : permissions;
    }

    protected override IEnumerable<AppPasswordChallenge> CreateChallenges(bool refused) {
        // RFC 6750 §3: a request without a token gets the scheme and realm only; a refused token also says so, so a
        // script tells a revoked or expired token from a missing one.
        var bearer = new AppPasswordChallenge("Bearer") { Parameters = { ["realm"] = Options.Realm } };
        if (refused) bearer.Parameters["error"] = "invalid_token";
        yield return bearer;
        if (Options.AcceptBasic)
            yield return new AppPasswordChallenge("Basic") {
                Parameters = { ["realm"] = Options.Realm, ["charset"] = "UTF-8" },
            };
    }
}
