using Elarion.Hosting;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

// The mapping of the operation wire, beside the ASP.NET Map methods it is called with.
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the operation wire (ADR-0161): one URL per operation under one prefix.</summary>
public static class ElarionOperationsEndpointRouteBuilderExtensions {
    /// <summary>The prefix <c>MapElarion()</c> maps the operations at.</summary>
    public const string DefaultPrefix = "/rpc";

    private static readonly string[] CommandMethods = [HttpMethods.Post];
    private static readonly string[] QueryMethods = [HttpMethods.Query, HttpMethods.Post];

    /// <summary>
    /// Maps every operation of the operation wire at its own URL, <c>{prefix}/{operation}</c>, the operation name
    /// verbatim with its dot: <c>POST</c> for every operation, and <c>QUERY</c> as well for a query (an <c>IQuery</c>
    /// request). The body is the request DTO and must be sent as <c>application/json</c>; the answer is the response DTO
    /// with <c>200</c>, <c>204</c> for an operation without a value, or a problem details body (RFC 9457) with the
    /// members <c>code</c>, <c>data</c> and <c>reference</c>. The <c>Idempotency-Key</c> header keys an
    /// <c>[Idempotent]</c> operation's call.
    /// </summary>
    /// <param name="endpoints">The route builder: the application, or a group the host owns.</param>
    /// <param name="prefix">The path the operations are mapped under; <c>""</c> maps them directly under
    /// <paramref name="endpoints"/>.</param>
    /// <returns>
    /// The group of the operations, so the host adds its conventions to all of them (a rate limit, CORS, an endpoint
    /// filter). Each operation is an endpoint of its own, named after the operation. Authorization stays in the handler
    /// pipeline; <c>RequireAuthorization()</c> on the group adds a host condition and replaces nothing.
    /// </returns>
    /// <remarks>
    /// A former name of an operation (<see cref="OperationAttribute.Aliases"/>) has a URL as well, which no document shows.
    /// Every answer names the server's build in the header <c>Elarion-Build</c>, which the generated client hands to
    /// <c>onServerBuild</c>.
    /// The operations are mapped once per host: a second call fails. <c>app.MapElarion()</c> maps them at
    /// <see cref="DefaultPrefix"/> unless this was called before it.
    /// </remarks>
    public static RouteGroupBuilder MapElarionOperations(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string prefix = DefaultPrefix) {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(prefix);

        var services = endpoints.ServiceProvider;
        var map = services.GetService<ElarionOperationsMap>()
                  ?? throw new InvalidOperationException(
                      "MapElarionOperations maps the operations the composition registered: call builder.AddElarion() "
                      + "with a module that has an operation on the operation wire, or services.AddElarionOperations() "
                      + "for a host wired by hand.");
        var dispatcher = services.GetRequiredService<OperationDispatcher>();
        var options = services.GetRequiredService<IElarionJsonSerialization>().Options;
        map.MarkMapped(prefix);

        var group = endpoints.MapGroup(prefix);
        group.WithMetadata(BuildHeader.Of(services));
        foreach (var route in dispatcher.RoutesFor(OperationTransports.Rpc).OrderBy(static r => r.Name, StringComparer.Ordinal)) {
            MapOperation(group, route, new OperationEndpoint(route, options));
            foreach (var formerName in route.Aliases)
                if (dispatcher.TryGetRoute(formerName, OperationTransports.Rpc, out var former))
                    MapFormerName(group, formerName, former, new OperationEndpoint(former, options));
        }

        // A request no operation took: 404 for an unknown operation, 405 for a command called under QUERY, 415 for a
        // body that is not JSON (routing sets an operation aside for its content type). Literal routes win over this
        // parameter, so it never shadows an operation.
        group.MapMethods("/{operation}", QueryMethods, (RequestDelegate)OperationEndpoint.RefuseUnmatchedAsync)
            .ExcludeFromDescription();
        return group;
    }

    private static void MapOperation(RouteGroupBuilder group, OperationRoute route, OperationEndpoint endpoint) {
        var isQuery = OperationEndpoint.IsQuery(route);
        var module = route.Client?.Module;
        // Explicit cast so the AOT-safe Map*(string, RequestDelegate) overload is chosen (ADR-0071).
        var builder = group.MapMethods("/" + route.Name, isQuery ? QueryMethods : CommandMethods,
                (RequestDelegate)endpoint.InvokeAsync)
            .WithName(route.Name)
            .WithMetadata(
                new ElarionOperationEndpointMetadata(route.Name, isQuery, module),
                // The never-invoked shape ApiExplorer needs to describe an endpoint; the body and the answers come from
                // the metadata below, so OpenAPI documents the operation without reflection over a handler signature.
                ShapeMethod,
                new AcceptsMetadata([.. OperationEndpoint.ContentTypes], route.RequestType),
                endpoint.AnswersWithBody
                    ? new ProducesResponseTypeMetadata(StatusCodes.Status200OK, route.ResponseType,
                        [.. OperationEndpoint.ContentTypes])
                    : new ProducesResponseTypeMetadata(StatusCodes.Status204NoContent, typeof(void)));
        // The statuses the operation's error contract maps to, and the contract for the OpenAPI document (ADR-0235); a
        // route mapped by hand without a contract advertises every status a handler failure can produce.
        if (route.Errors is { } errors)
            builder.ProducesElarionErrors(errors);
        else
            builder.ProducesElarionErrors();
        // The handler's declared requirement, which the OpenAPI document turns into the operation's security requirement
        // (ADR-0238); inert, since the handler pipeline enforces it.
        if (route.Client is { } client)
            builder.WithMetadata(client);
        if (route.MaxRequestBytes is { } maxBytes)
            builder.LimitElarionRequestBody(maxBytes);
        if (route.Idempotent)
            builder.WithMetadata(ElarionIdempotentEndpointMetadata.Instance);
        if (module is not null)
            builder.WithTags(module);
    }

    // The URL of a former name: the same operation with the same limits, in no document and without an endpoint name of its
    // own, so what lists operations shows the present name only.
    private static void MapFormerName(
        RouteGroupBuilder group, string formerName, OperationRoute route, OperationEndpoint endpoint) {
        var isQuery = OperationEndpoint.IsQuery(route);
        var builder = group.MapMethods("/" + formerName, isQuery ? QueryMethods : CommandMethods,
                (RequestDelegate)endpoint.InvokeAsync)
            .WithMetadata(
                new ElarionOperationEndpointMetadata(route.Name, isQuery, route.Client?.Module) { FormerName = formerName },
                new AcceptsMetadata([.. OperationEndpoint.ContentTypes], route.RequestType))
            .ExcludeFromDescription();
        if (route.MaxRequestBytes is { } maxBytes)
            builder.LimitElarionRequestBody(maxBytes);
    }

    private static readonly MethodInfo ShapeMethod = ((Action)OperationShape).Method;

    private static void OperationShape() {
    }
}
