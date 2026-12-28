using System.Text;
using Elarion.Abstractions.Dispatch;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Elarion.AspNetCore;

/// <summary>
/// Reads the client contracts (<see cref="HttpEndpointContract"/>, ADR-0219) of the <c>[HttpEndpoint]</c> handlers a
/// host mapped that are not on the operation wire, or that an HTTP API has as well: the input of the schema's
/// <c>endpoints</c> block, and of the name of the HTTP API at an operation. The schema
/// generation tool reads them from the built host; a test that exports a module's schema reads them from the
/// application it mapped the module on.
/// </summary>
/// <example>
/// <code>
/// app.MapElarionEndpoints();
/// var schema = OperationSchemaExporter.Generate(app.Services, new OperationSchemaExportOptions {
///     Module = "Banking",
///     HttpEndpoints = HttpEndpointContracts.Read(app)
/// });
/// </code>
/// </example>
public static class HttpEndpointContracts {
    /// <summary>The contracts of the endpoints mapped on <paramref name="endpoints"/>; the application need not be started.</summary>
    /// <param name="endpoints">The application, or the route builder its endpoints are mapped on.</param>
    public static IReadOnlyList<HttpEndpointContract> Read(IEndpointRouteBuilder endpoints) {
        ArgumentNullException.ThrowIfNull(endpoints);
        return Read(endpoints.DataSources.SelectMany(static source => source.Endpoints));
    }

    /// <summary>The contracts of the endpoints of <paramref name="endpoints"/>, the data source a started host registers.</summary>
    /// <param name="endpoints">The host's endpoints.</param>
    public static IReadOnlyList<HttpEndpointContract> Read(EndpointDataSource endpoints) {
        ArgumentNullException.ThrowIfNull(endpoints);
        return Read(endpoints.Endpoints);
    }

    private static List<HttpEndpointContract> Read(IEnumerable<Microsoft.AspNetCore.Http.Endpoint> endpoints) {
        var contracts = new List<HttpEndpointContract>();
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
            if (endpoint.Metadata.GetMetadata<HttpEndpointContract>() is { } contract)
                contracts.Add(contract with {
                    Route = ClientRoute(endpoint.RoutePattern),
                    HttpApi = endpoint.Metadata.GetMetadata<HttpApiRouteMetadata>()?.Name
                });

        return contracts;
    }

    /// <summary>On every route of an HTTP API (ADR-0233): the name of the API.</summary>
    internal sealed record HttpApiRouteMetadata(string Name);

    // The mapped pattern as a client fills it in: constraints and defaults are the server's business, so a parameter is
    // only its name, whether it may be left out, and whether it takes the rest of the path.
    private static string ClientRoute(RoutePattern pattern) {
        var route = new StringBuilder();
        foreach (var segment in pattern.PathSegments) {
            route.Append('/');
            foreach (var part in segment.Parts)
                switch (part) {
                    case RoutePatternParameterPart parameter:
                        var optional = parameter.IsOptional || parameter.Default is not null || parameter.IsCatchAll;
                        route.Append('{').Append(parameter.IsCatchAll ? "*" : "").Append(parameter.Name)
                            .Append(optional && !parameter.IsCatchAll ? "?" : "").Append('}');
                        break;
                    case RoutePatternLiteralPart literal:
                        route.Append(literal.Content);
                        break;
                    case RoutePatternSeparatorPart separator:
                        route.Append(separator.Content);
                        break;
                }
        }

        return route.Length == 0 ? "/" : route.ToString();
    }
}
