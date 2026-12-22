using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// What the two app-password schemes share: the events, the realm and the forwarding of requests without a credential. The
/// schemes are <see cref="AppPasswordAuthenticationOptions"/>, for calendar apps and feeds, and
/// <see cref="ApiTokenAuthenticationOptions"/>, for scripts, machines and command-line tools. Not meant to be derived from
/// elsewhere.
/// </summary>
public abstract class AppPasswordSchemeOptions : AuthenticationSchemeOptions {
    private protected AppPasswordSchemeOptions(string realm) {
        Realm = realm;
        Events = new AppPasswordAuthenticationEvents();
    }

    /// <summary>The events of the scheme; see <see cref="AppPasswordAuthenticationEvents"/>.</summary>
    public new AppPasswordAuthenticationEvents Events {
        get => (AppPasswordAuthenticationEvents)base.Events!;
        set => base.Events = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// The realm of the <c>WWW-Authenticate</c> challenge, printable ASCII without <c>"</c> or <c>\</c>. Default
    /// <see cref="AppPasswordAuthenticationDefaults.Realm"/> for the app-password scheme and
    /// <see cref="ApiTokenAuthenticationDefaults.Realm"/> for the API token scheme. A challenge that depends on the request
    /// is set in <see cref="AppPasswordAuthenticationEvents.OnChallenge"/>.
    /// </summary>
    public string Realm { get; set; }

    /// <summary>
    /// The scheme that gets every request carrying no credential this scheme reads, or <see langword="null"/> (the
    /// default) to answer such a request itself. For the API token scheme, the browser's scheme: a request with a token is
    /// the token's, any other request is signed in, challenged and forbidden by the browser's scheme, so both serve the same
    /// routes. For the app-password scheme, a request without HTTP Basic or a feed token.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.Services.AddAuthentication(ApiTokenAuthenticationDefaults.AuthenticationScheme)
    ///     .AddCookie()
    ///     .AddElarionApiTokenAuthentication(o =&gt; o.ForwardWithoutCredentialTo = CookieAuthenticationDefaults.AuthenticationScheme);
    /// </code>
    /// </example>
    public string? ForwardWithoutCredentialTo { get; set; }

    /// <summary>
    /// Finds the credential this scheme reads in <paramref name="request"/>: how it was sent, and the raw value, which is
    /// still encoded for HTTP Basic. Null when the request carries none. The one place that says what a scheme reads, so
    /// signing in and forwarding cannot disagree.
    /// </summary>
    internal abstract AppPasswordCredentialKind? Locate(HttpRequest request, out string value);

    /// <summary>Whether this scheme takes an app password of <paramref name="scope"/> sent as <paramref name="kind"/>.</summary>
    internal abstract bool Accepts(AppPasswordCredentialKind kind, AppPasswordScope scope);

    /// <inheritdoc />
    public override void Validate() {
        base.Validate();
        if (string.IsNullOrEmpty(Realm) || Realm.AsSpan().ContainsAnyExceptInRange(' ', '~') || Realm.AsSpan().ContainsAny('"', '\\'))
            throw new InvalidOperationException(
                $"{GetType().Name}.Realm must be printable ASCII without '\"' or '\\'.");
    }

    /// <summary>Reads the value of <c>Authorization</c> when it has the scheme <paramref name="prefix"/>, a space included.</summary>
    private protected static bool TryGetAuthorization(HttpRequest request, string prefix, out string value) {
        string? authorization = request.Headers.Authorization;
        var found = authorization is not null && authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        value = found ? authorization![prefix.Length..].Trim() : "";
        return found;
    }
}
