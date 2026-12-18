namespace Elarion.Abstractions.Authorization;

/// <summary>
/// How a client authenticates with an authentication scheme of the host: the credential it sends and where. A document
/// that tells clients how to call the application reads it, such as the OpenAPI document of
/// <c>Elarion.AspNetCore.OpenApi</c>, which lists the scheme as a security scheme (ADR-0238).
/// </summary>
/// <remarks>
/// A package that registers an authentication scheme registers its description beside it as a singleton; a host does
/// the same for a scheme of its own. The last description registered for a scheme wins. The schemes of the shared
/// framework (cookies, bearer tokens) and the JWT bearer handler need none: the OpenAPI package describes them itself.
/// </remarks>
/// <example>
/// <code>
/// builder.Services.AddAuthentication().AddScheme&lt;ApiKeyOptions, ApiKeyHandler&gt;("ApiKey", null);
/// builder.Services.AddSingleton(AuthenticationSchemeDescription.ApiKeyInHeader("ApiKey", "X-Api-Key"));
/// </code>
/// </example>
public sealed record AuthenticationSchemeDescription {
    /// <summary>The name of the authentication scheme it describes.</summary>
    public required string Scheme { get; init; }

    /// <summary>The credential a client sends for the scheme.</summary>
    public required ClientCredential Credential { get; init; }

    /// <summary>
    /// The header, query parameter or cookie that carries an API key; required for the <c>ApiKeyIn…</c> credentials and
    /// ignored for the others.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>The format of a bearer token (for example <c>JWT</c>), as a hint; <see langword="null"/> when opaque.</summary>
    public string? BearerFormat { get; init; }

    /// <summary>A sentence for the reader of the document, or <see langword="null"/>.</summary>
    public string? Description { get; init; }

    /// <summary>A bearer token in the <c>Authorization</c> header.</summary>
    /// <param name="scheme">The scheme's name.</param>
    /// <param name="format">The token's format (for example <c>JWT</c>), or <see langword="null"/>.</param>
    public static AuthenticationSchemeDescription Bearer(string scheme, string? format = null) {
        return new AuthenticationSchemeDescription {
            Scheme = scheme, Credential = ClientCredential.Bearer, BearerFormat = format
        };
    }

    /// <summary>A user name and a password with HTTP Basic.</summary>
    /// <param name="scheme">The scheme's name.</param>
    public static AuthenticationSchemeDescription Basic(string scheme) {
        return new AuthenticationSchemeDescription { Scheme = scheme, Credential = ClientCredential.Basic };
    }

    /// <summary>An API key in a request header.</summary>
    /// <param name="scheme">The scheme's name.</param>
    /// <param name="header">The header's name.</param>
    public static AuthenticationSchemeDescription ApiKeyInHeader(string scheme, string header) {
        return ApiKey(scheme, ClientCredential.ApiKeyInHeader, header);
    }

    /// <summary>An API key in a query parameter.</summary>
    /// <param name="scheme">The scheme's name.</param>
    /// <param name="parameter">The query parameter's name.</param>
    public static AuthenticationSchemeDescription ApiKeyInQuery(string scheme, string parameter) {
        return ApiKey(scheme, ClientCredential.ApiKeyInQuery, parameter);
    }

    /// <summary>An API key in a cookie.</summary>
    /// <param name="scheme">The scheme's name.</param>
    /// <param name="cookie">The cookie's name.</param>
    public static AuthenticationSchemeDescription ApiKeyInCookie(string scheme, string cookie) {
        return ApiKey(scheme, ClientCredential.ApiKeyInCookie, cookie);
    }

    /// <summary>
    /// A scheme no client of the document presents a credential for: one a trusted proxy satisfies, or one read from the
    /// path. A document leaves it out without a warning.
    /// </summary>
    /// <param name="scheme">The scheme's name.</param>
    public static AuthenticationSchemeDescription NotSentByClients(string scheme) {
        return new AuthenticationSchemeDescription { Scheme = scheme, Credential = ClientCredential.None };
    }

    private static AuthenticationSchemeDescription ApiKey(string scheme, ClientCredential credential, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new AuthenticationSchemeDescription { Scheme = scheme, Credential = credential, Name = name };
    }
}

/// <summary>The credential a client sends for an authentication scheme (<see cref="AuthenticationSchemeDescription"/>).</summary>
public enum ClientCredential {
    /// <summary>None a client of the document sends: a trusted proxy or the path satisfies the scheme.</summary>
    None,

    /// <summary>A bearer token in the <c>Authorization</c> header.</summary>
    Bearer,

    /// <summary>A user name and a password with HTTP Basic.</summary>
    Basic,

    /// <summary>An API key in a request header.</summary>
    ApiKeyInHeader,

    /// <summary>An API key in a query parameter.</summary>
    ApiKeyInQuery,

    /// <summary>An API key in a cookie.</summary>
    ApiKeyInCookie
}
