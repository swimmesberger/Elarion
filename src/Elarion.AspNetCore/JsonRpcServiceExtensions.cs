using Elarion.JsonRpc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Elarion.AspNetCore;

/// <summary>
/// Extension methods for registering JSON-RPC 2.0 services and endpoints.
/// </summary>
public static class JsonRpcServiceExtensions {
    /// <summary>
    /// Adds JSON-RPC 2.0 services to the DI container: options, batch strategy,
    /// and a <see cref="System.Text.Json.JsonSerializerOptions"/> singleton.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional configuration delegate for <see cref="JsonRpcOptions"/> (endpoint path,
    /// batch size). JSON serialization is configured centrally via <c>ConfigureElarionJson</c>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddElarionJsonRpc(
        this IServiceCollection services,
        Action<JsonRpcOptions>? configure = null
    ) {
        if (configure is not null)
            services.Configure(configure);
        else
            services.AddOptions<JsonRpcOptions>();

        services.AddSingleton<IBatchExecutionStrategy, SequentialBatchStrategy>();

        return services;
    }

    /// <summary>
    /// Maps the JSON-RPC 2.0 POST endpoint at the path specified in <see cref="JsonRpcOptions.EndpointPath"/>.
    /// The endpoint only accepts a JSON <c>Content-Type</c> (see <see cref="JsonRpcOptions.RequireJsonContentType"/>).
    /// </summary>
    /// <param name="app">The endpoint route builder (typically <see cref="WebApplication"/>).</param>
    /// <returns>The route handler builder for further customization.</returns>
    /// <remarks><c>app.MapElarion()</c> maps it with every other Elarion route; call it directly only to place the
    /// endpoint yourself.</remarks>
    public static IEndpointConventionBuilder MapElarionJsonRpc(this IEndpointRouteBuilder app) {
        var options = app.ServiceProvider.GetRequiredService<IOptions<JsonRpcOptions>>().Value;
        // Explicit cast so the AOT-safe Map*(string, RequestDelegate) overload is provably chosen and never
        // regresses into the reflection-based RequestDelegateFactory path (ADR-0071).
        return app.MapPost(options.EndpointPath, (RequestDelegate)JsonRpcEndpoint.HandleRpc);
    }
}
