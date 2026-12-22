namespace Elarion.AppPasswords.AspNetCore;

/// <summary>The defaults of the app-password authentication scheme.</summary>
public static class AppPasswordAuthenticationDefaults {
    /// <summary>The default scheme name: <c>ElarionAppPassword</c>.</summary>
    public const string AuthenticationScheme = "ElarionAppPassword";

    /// <summary>The default display name: <c>App password</c>.</summary>
    public const string DisplayName = "App password";

    /// <summary>The default realm of the Basic challenge: <c>DAV</c>.</summary>
    public const string Realm = "DAV";
}

/// <summary>How the client presented its credential.</summary>
public enum AppPasswordCredentialKind {
    /// <summary>
    /// HTTP Basic, the way calendar apps send an app password of scope <c>dav</c>, and command-line tools an API token when
    /// the scheme sets <see cref="ApiTokenAuthenticationOptions.AcceptBasic"/>.
    /// </summary>
    Basic = 0,

    /// <summary>A feed token in the path of a feed URL, the way subscribed calendars send it.</summary>
    Feed = 1,

    /// <summary>
    /// <c>Authorization: Bearer</c>, the way a script sends an API token to the application's operations (ADR-0237).
    /// </summary>
    Bearer = 2,

    /// <summary>
    /// A header the host names in <see cref="ApiTokenAuthenticationOptions.TokenHeaders"/>, which holds the token as its whole
    /// value (ADR-0256).
    /// </summary>
    Header = 3,
}

/// <summary>The defaults of the API token authentication scheme (ADR-0237).</summary>
public static class ApiTokenAuthenticationDefaults {
    /// <summary>The default scheme name: <c>ElarionApiToken</c>.</summary>
    public const string AuthenticationScheme = "ElarionApiToken";

    /// <summary>The default display name: <c>API token</c>.</summary>
    public const string DisplayName = "API token";

    /// <summary>The default realm of the Bearer challenge: <c>API</c>.</summary>
    public const string Realm = "API";
}
