using System.Reflection;

namespace Elarion.AspNetCore.WebUi;

/// <summary>
/// How <c>app.MapElarionWebUi()</c> serves the web UI. Every path here is a path of the web UI, below the prefix it is
/// mapped at, and starts with a slash.
/// </summary>
public sealed class ElarionWebUiOptions {
    /// <summary>
    /// The folders whose files have a content hash in their name (<c>/assets</c>, where Vite writes them). Such a file
    /// is kept by the browser for a year without asking, and a missing one is <c>404</c> also when it is opened in the
    /// browser. A file copied there without a hash in its name would never be replaced on a client that has it.
    /// </summary>
    public IList<string> AssetPaths { get; } = ["/assets"];

    /// <summary>
    /// The paths that belong to the application's endpoints: an address below one that no endpoint answers is
    /// <c>404</c>, never the start page.
    /// </summary>
    public IList<string> ApiPaths { get; } = ["/api", "/rpc", "/mcp", "/.well-known"];

    /// <summary>
    /// Replaces the <c>Cache-Control</c> of a file, given its path (<c>/logo.svg</c>, <c>/index.html</c> for the start
    /// page); <see langword="null"/> keeps the default: a year for a file below <see cref="AssetPaths"/>, and
    /// <c>no-cache</c>, which lets the browser keep the file but ask before using it, for every other.
    /// </summary>
    /// <example>
    /// <code>options.CacheControl = path => path.StartsWith("/fonts/") ? "public, max-age=86400" : null;</code>
    /// </example>
    public Func<string, string?>? CacheControl { get; set; }

    /// <summary>
    /// A folder on disk to serve from instead of the application's own assembly, for work on the web application: it is
    /// read anew for each request, so a rebuilt file is served at once, and nothing is compressed. A relative path is
    /// taken from the content root.
    /// </summary>
    public string? Directory { get; set; }

    /// <summary>
    /// The assembly whose project sets <c>ElarionWebUiDirectory</c>; the application's own unless it is another
    /// project's.
    /// </summary>
    public Assembly? Assembly { get; set; }
}
