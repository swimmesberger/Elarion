using System.Diagnostics.CodeAnalysis;

namespace Elarion.Abstractions.Hosting;

/// <summary>
/// The configuration key of the public base URL, its validation, and the calls that build absolute URLs from an
/// <see cref="IPublicBaseUrl"/> (ADR-0205).
/// </summary>
public static class PublicBaseUrl {
    /// <summary>The configuration key the default <see cref="IPublicBaseUrl"/> reads: <c>PublicBaseUrl</c>.</summary>
    public const string ConfigurationKey = "PublicBaseUrl";

    /// <summary>
    /// The public base URL for the current scope.
    /// </summary>
    /// <param name="publicBaseUrl">The seam.</param>
    /// <returns>The public base URL, as <see cref="IPublicBaseUrl.Find"/> answers it.</returns>
    /// <exception cref="InvalidOperationException">The host knows no public base URL in this scope.</exception>
    public static Uri GetRequired(this IPublicBaseUrl publicBaseUrl) {
        ArgumentNullException.ThrowIfNull(publicBaseUrl);
        return publicBaseUrl.Find() ?? throw new InvalidOperationException(
            $"The application's public base URL is unknown here: set {ConfigurationKey} in the host's configuration to "
            + "the absolute URL clients reach the application at (such as https://example.com), or, for a domain per "
            + "tenant, register an IPublicBaseUrl of the application's own.");
    }

    /// <summary>
    /// The absolute URL of the application-relative <paramref name="path"/>: the public base URL without a trailing
    /// slash, followed by the path as given, its query and fragment included.
    /// </summary>
    /// <param name="publicBaseUrl">The seam.</param>
    /// <param name="path">A path from the application's root, starting with <c>/</c>, such as <c>/ai-gateway/v1</c>.</param>
    /// <returns>The absolute URL, such as <c>https://example.com/suite/ai-gateway/v1</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty or does not start with <c>/</c>.</exception>
    /// <exception cref="InvalidOperationException">The host knows no public base URL in this scope.</exception>
    /// <example>
    /// <code>
    /// Uri link = publicBaseUrl.ToAbsoluteUrl($"/invitations/{invitation.Id}");
    /// </code>
    /// </example>
    public static Uri ToAbsoluteUrl(this IPublicBaseUrl publicBaseUrl, string path) {
        ArgumentNullException.ThrowIfNull(publicBaseUrl);
        CheckPath(path);
        return Combine(publicBaseUrl.GetRequired(), path);
    }

    /// <summary>
    /// The absolute URL of the application-relative <paramref name="path"/> on <paramref name="baseUrl"/>, as
    /// <see cref="ToAbsoluteUrl"/> builds it.
    /// </summary>
    /// <param name="baseUrl">A public base URL, as <see cref="IPublicBaseUrl.Find"/> answers it.</param>
    /// <param name="path">A path from the application's root, starting with <c>/</c>.</param>
    /// <returns>The absolute URL.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty or does not start with <c>/</c>.</exception>
    public static Uri Combine(Uri baseUrl, string path) {
        ArgumentNullException.ThrowIfNull(baseUrl);
        CheckPath(path);
        return new Uri(baseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/') + path, UriKind.Absolute);
    }

    /// <summary>
    /// Reads <paramref name="value"/> as a public base URL: an absolute <c>http</c> or <c>https</c> URL without user
    /// information, query or fragment. A trailing slash is dropped; a path is kept as the path base.
    /// </summary>
    /// <param name="value">The value, such as the configuration's <c>PublicBaseUrl</c>.</param>
    /// <param name="baseUrl">The normalized public base URL, when the value is one.</param>
    /// <param name="error">Why the value is not one, when it is not; names <see cref="ConfigurationKey"/>.</param>
    /// <returns>Whether <paramref name="value"/> is a public base URL.</returns>
    public static bool TryParse(string? value, [NotNullWhen(true)] out Uri? baseUrl, [NotNullWhen(false)] out string? error) {
        baseUrl = null;
        const string expected = "an absolute http or https URL without user information, query or fragment, such as "
                                + "https://example.com or https://example.com/suite";
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) {
            error = $"{ConfigurationKey} is '{value}', not {expected}.";
            return false;
        }

        if ((uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.UserInfo.Length > 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.Host.Length == 0) {
            error = $"{ConfigurationKey} is '{value}', not {expected}.";
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        baseUrl = new Uri(uri.GetLeftPart(UriPartial.Authority) + (path.Length == 0 ? "/" : path), UriKind.Absolute);
        error = null;
        return true;
    }

    private static void CheckPath(string path) {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0 || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException(
                $"'{path}' is not an application-relative path: it must start with a single '/', such as /ai-gateway/v1.",
                nameof(path));
    }
}
