using Elarion.Hosting;
using System.Diagnostics.CodeAnalysis;
using Elarion.AspNetCore;
using Elarion.AspNetCore.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

// The request pipeline half of the composition entry, beside the ASP.NET methods it is called with.
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// The request pipeline half of the composition entry (ADR-0152): <see cref="UseElarion"/> adds Elarion's middleware,
/// <see cref="MapElarion"/> maps every Elarion route.
/// </summary>
public static class ElarionWebApplicationExtensions {
    internal const string UseElarionKey = "Elarion.UseElarion";

    /// <summary>
    /// Adds Elarion's middleware: it copies the authenticated principal into the scoped current user every handler
    /// reads, and names the server's build in the answers of the operation wire and of the client events, so that the
    /// refusals of the middleware after it carry the header too. Call it after <c>UseAuthentication()</c> and before <c>UseAuthorization()</c>.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <returns>The application builder, for chaining.</returns>
    public static IApplicationBuilder UseElarion(this IApplicationBuilder app) {
        ArgumentNullException.ThrowIfNull(app);
        app.Properties[UseElarionKey] = true;
        app.Use(static (context, next) => {
            BuildHeader.Write(context);
            return next(context);
        });
        return app.UseMiddleware<CurrentUserMiddleware>();
    }

    /// <summary>
    /// Maps every Elarion route into one prefix-less route group: the routes of the composed modules, the operations at
    /// <c>/rpc/{operation}</c> when the host has operations on the operation wire and did not map them with
    /// <c>MapElarionOperations</c> before, <c>/session</c> (anonymous), and the routes of the packages that contribute
    /// some (the MCP endpoint, the OpenAPI document). Conventions on the returned group apply to all of them, for
    /// example <c>.RequireAuthorization()</c>; the session stays anonymous.
    /// </summary>
    /// <param name="endpoints">The application's route builder.</param>
    /// <returns>The group holding every Elarion route.</returns>
    public static RouteGroupBuilder MapElarion(this IEndpointRouteBuilder endpoints) {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (endpoints is IApplicationBuilder app && !app.Properties.ContainsKey(UseElarionKey))
            throw new InvalidOperationException(
                "MapElarion needs Elarion's middleware: call app.UseElarion() after UseAuthentication(), before MapElarion().");

        var services = endpoints.ServiceProvider;
        var map = services.GetService<ElarionEndpointMap>()
                  ?? throw new InvalidOperationException(
                      "MapElarion maps the routes the composition registered: call builder.AddElarion() first.");
        var group = map.Map(endpoints, services.GetRequiredService<IConfiguration>());
        if (services.GetService<ElarionOperationsMap>() is { IsMapped: false })
            group.MapElarionOperations();
        group.MapElarionSession().AllowAnonymous();
        foreach (var contributor in services.GetServices<IElarionEndpointContributor>())
            contributor.Map(group);

        return group;
    }

    /// <summary>
    /// Maps the routes of the HTTP API <paramref name="name"/>, the <c>[HttpEndpoint]</c> handlers whose class or module
    /// declares <c>[HttpApi(name)]</c>, under <paramref name="prefix"/> (ADR-0233). <see cref="MapElarion"/> does not
    /// map them. Conventions on the returned group apply to every route of the HTTP API, for example
    /// <c>.RequireAuthorization("api")</c>, a rate limit or CORS; the handler pipeline's authorization runs behind them
    /// as on any route. A module's <c>ConfigureEndpointGroup</c> hook receives the group for the module's routes in it.
    /// </summary>
    /// <remarks>
    /// The host maps each declared HTTP API once, or fails to start; a name no handler declares fails at once. A module
    /// configuration switches off contributes no route. The routes carry the HTTP API's name as their ApiExplorer group
    /// name, so <c>Elarion.AspNetCore.OpenApi</c> describes them in the HTTP API's own document only.
    /// </remarks>
    /// <param name="endpoints">The application's route builder.</param>
    /// <param name="name">The HTTP API's name.</param>
    /// <param name="prefix">The path its routes are mapped under, such as <c>/api/v1</c>.</param>
    /// <returns>The group holding the HTTP API's routes.</returns>
    /// <example>
    /// <code>
    /// app.MapElarionHttpApi("public", "/api/v1").RequireAuthorization("api");
    /// app.MapElarion();
    /// </code>
    /// </example>
    public static RouteGroupBuilder MapElarionHttpApi(
        this IEndpointRouteBuilder endpoints,
        string name,
        [StringSyntax("Route")] string prefix) {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(prefix);
        if (endpoints is IApplicationBuilder app && !app.Properties.ContainsKey(UseElarionKey))
            throw new InvalidOperationException(
                "MapElarionHttpApi needs Elarion's middleware: call app.UseElarion() after UseAuthentication(), before it.");

        var services = endpoints.ServiceProvider;
        var map = services.GetService<ElarionHttpApiMap>()
                  ?? throw new InvalidOperationException(ElarionHttpApiMap.Undeclared(name, []));
        var group = endpoints.MapGroup(prefix);
        group.WithGroupName(name).WithMetadata(new HttpEndpointContracts.HttpApiRouteMetadata(name));
        map.Map(group, services.GetRequiredService<IConfiguration>(), name);
        return group;
    }
}
