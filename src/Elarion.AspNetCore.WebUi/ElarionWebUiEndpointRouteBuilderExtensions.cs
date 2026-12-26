using System.Reflection;
using Elarion.AspNetCore.WebUi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the web UI an application carries in its own assembly (ADR-0259).</summary>
public static class ElarionWebUiEndpointRouteBuilderExtensions {
    private const string CacheForAYear = "public, max-age=31536000, immutable";
    private const string AskBeforeUse = "no-cache";

    /// <summary>
    /// Serves the web UI that the project's <c>ElarionWebUiDirectory</c> put into the application, with no file beside
    /// the executable. It answers what no endpoint matches: a file of the web UI, the start page for an address a person
    /// opens in the browser, and <c>404</c> for everything else, among it a missing script and an unknown path below
    /// <see cref="ElarionWebUiOptions.ApiPaths"/>.
    /// </summary>
    /// <remarks>
    /// The web UI is one endpoint with the last order, so where the call stands among the others does not matter. In an
    /// application whose fallback policy asks for a signed-in user, allow it for everyone when the web UI holds the
    /// sign-in page. To serve it below a prefix, map it into a route group and build the web application for that base.
    /// </remarks>
    /// <example>
    /// <code>
    /// app.MapElarion();
    /// app.MapElarionWebUi().AllowAnonymous();
    /// </code>
    /// </example>
    /// <param name="endpoints">The application, or the route group whose prefix the web UI is served below.</param>
    /// <param name="configure">
    /// Changes the caching, the content security policy, the asset and API paths, or where the files come from.
    /// </param>
    /// <returns>The conventions of the web UI's endpoint, for example who may load it.</returns>
    public static IEndpointConventionBuilder MapElarionWebUi(
        this IEndpointRouteBuilder endpoints,
        Action<ElarionWebUiOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = new ElarionWebUiOptions();
        configure?.Invoke(options);

        return endpoints.MapElarionWebUi(options, cacheControl => {
            var environment = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
            return options.Directory is { } directory
                ? new FolderWebUiFiles(Path.GetFullPath(directory, environment.ContentRootPath), cacheControl)
                : EmbeddedWebUiFiles.From(options.Assembly ?? ApplicationAssembly(environment), cacheControl);
        });
    }

    /// <summary>Maps files from elsewhere: <paramref name="open"/> gets the caching rule of a path.</summary>
    internal static IEndpointConventionBuilder MapElarionWebUi(
        this IEndpointRouteBuilder endpoints,
        ElarionWebUiOptions options,
        Func<Func<string, string>, IWebUiFiles> open) {
        var assetPaths = Folders(options.AssetPaths);
        var files = open(CacheControlOf);
        if (!files.HasIndex)
            endpoints.ServiceProvider.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Elarion.AspNetCore.WebUi")
                .LogWarning("{Message}", WebUiEndpoint.MissingText);

        var endpoint = new WebUiEndpoint(files, assetPaths, Folders(options.ApiPaths),
            WebUiPolicy.HeaderOf(options.ContentSecurityPolicy));
        // For every method: with GET alone, routing would answer a POST to an address nobody has with 405, not 404.
        var builder = endpoints.Map($"{{**{WebUiEndpoint.PathParameter}}}", (RequestDelegate)endpoint.InvokeAsync);
        builder.WithDisplayName("Elarion web UI");
        builder.Add(static endpoint => ((RouteEndpointBuilder)endpoint).Order = int.MaxValue);
        return builder;

        string CacheControlOf(string path) {
            if (options.CacheControl?.Invoke("/" + path) is { } chosen) return chosen;

            return assetPaths.Any(folder => WebUiEndpoint.IsBelow(path, folder, StringComparison.Ordinal))
                ? CacheForAYear
                : AskBeforeUse;
        }
    }

    private static string[] Folders(IEnumerable<string> paths) {
        return [.. paths.Select(static path => path.Trim('/')).Where(static path => path.Length > 0)];
    }

    // The application's name is its assembly's, also below a test host, whose entry assembly is another one. A host that
    // renamed its application still has its entry assembly.
    private static Assembly ApplicationAssembly(IHostEnvironment environment) {
        try {
            return Assembly.Load(new AssemblyName(environment.ApplicationName));
        }
        catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or ArgumentException) {
            return Assembly.GetEntryAssembly()
                   ?? throw new InvalidOperationException(
                       "MapElarionWebUi does not find the application's assembly: set ElarionWebUiOptions.Assembly to the one "
                       + "whose project sets ElarionWebUiDirectory.", exception);
        }
    }
}
