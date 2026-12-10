using Elarion.AspNetCore.Mcp;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the MCP server that <see cref="ElarionMcpServiceExtensions.AddElarionMcp"/> registers.</summary>
public static class ElarionMcpEndpointRouteBuilderExtensions {
    /// <summary>
    /// Maps the MCP Streamable-HTTP endpoint at <see cref="ElarionMcpOptions.EndpointPath"/>. Returns the
    /// endpoint builder so the consumer can chain conventions (e.g. <c>RequireAuthorization()</c>).
    /// <c>app.MapElarion()</c> maps it with every other Elarion route; call it directly only to place it yourself.
    /// </summary>
    public static IEndpointConventionBuilder MapElarionMcp(this IEndpointRouteBuilder app) {
        var options = app.ServiceProvider.GetRequiredService<ElarionMcpOptions>();
        return app.MapMcp(options.EndpointPath);
    }
}
