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
    /// reads. Call it after <c>UseAuthentication()</c> and before <c>UseAuthorization()</c>.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <returns>The application builder, for chaining.</returns>
    public static IApplicationBuilder UseElarion(this IApplicationBuilder app) {
        ArgumentNullException.ThrowIfNull(app);
        app.Properties[UseElarionKey] = true;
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
}
