using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// The app-password scheme (ADR-0111): a feed token from the path
/// (<see cref="AppPasswordAuthenticationOptions.FeedTokenReader"/>) or an HTTP Basic credential.
/// </summary>
internal sealed class AppPasswordAuthenticationHandler(
    IOptionsMonitor<AppPasswordAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AppPasswordSchemeHandler<AppPasswordAuthenticationOptions>(options, logger, encoder) {
    // A calendar app acts as its owner on the DAV routes, so its caller has no ceiling.
    protected override ValueTask<IReadOnlyList<string>?> AdmitAsync(AppPasswordCredentialKind kind, string? userName,
        AppPasswordMatch match) {
        return ValueTask.FromResult<IReadOnlyList<string>?>([]);
    }

    protected override IEnumerable<AppPasswordChallenge> CreateChallenges(bool refused) {
        return [new AppPasswordChallenge("Basic") { Parameters = { ["realm"] = Options.Realm, ["charset"] = "UTF-8" } }];
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) {
        // A feed URL is the credential: a refused or missing token is a feed that does not exist (spec 0006, FR-026),
        // and a Basic challenge would make a browser ask for a password the feed never takes.
        if (Options.FeedTokenReader?.Invoke(Request) is null) return base.HandleChallengeAsync(properties);
        Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }
}
