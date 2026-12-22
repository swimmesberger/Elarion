using Microsoft.AspNetCore.Http;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// The options of the app-password authentication scheme (ADR-0111): HTTP Basic for calendar apps, and a feed token in the
/// path of a feed URL. It accepts the scopes <c>dav</c> and <c>calendar-feed</c>, each only the way it is sent.
/// </summary>
public sealed class AppPasswordAuthenticationOptions : AppPasswordSchemeOptions {
    /// <summary>Creates the options with the default events and the default feed-token reader.</summary>
    public AppPasswordAuthenticationOptions() : base(AppPasswordAuthenticationDefaults.Realm) {
    }

    /// <summary>
    /// Reads a feed token from a request, or returns <see langword="null"/> when the request is not for a feed. A
    /// request it returns a token for is authenticated by that token alone, and a refused one is answered
    /// <c>404</c> instead of a challenge. Default: <c>{/dav}/feeds/{token}.ics</c> through
    /// <see cref="AppPasswordFeedPaths.CreateReader"/>; set it to the reader of the DAV host's prefix, or to
    /// <see langword="null"/> to accept no feed tokens.
    /// </summary>
    public Func<HttpRequest, string?>? FeedTokenReader { get; set; } =
        AppPasswordFeedPaths.CreateReader(AppPasswordFeedPaths.DefaultPrefix);

    internal override AppPasswordCredentialKind? Locate(HttpRequest request, out string value) {
        if (FeedTokenReader?.Invoke(request) is { } token) {
            value = token;
            return AppPasswordCredentialKind.Feed;
        }

        return TryGetAuthorization(request, "Basic ", out value) ? AppPasswordCredentialKind.Basic : null;
    }

    // A feed token never works as a Basic password, nor the reverse.
    internal override bool Accepts(AppPasswordCredentialKind kind, AppPasswordScope scope) {
        return scope.Kind == (kind == AppPasswordCredentialKind.Feed
            ? AppPasswordScopeKind.CalendarFeed
            : AppPasswordScopeKind.Dav);
    }
}
