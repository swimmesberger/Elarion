using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.JsonRpc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// DI registration for the JSON-RPC adapter (<see cref="JsonRpcDispatcher"/>) over the host's
/// <see cref="OperationDispatcher"/> (the named bus), which the composition entry builds once (ADR-0152).
/// </summary>
public static class JsonRpcDispatcherServiceExtensions {
    /// <summary>
    /// Registers a singleton <see cref="JsonRpcDispatcher"/> adapter over the registered <see cref="OperationDispatcher"/>.
    /// The adapter reads the canonical <see cref="IElarionJsonSerialization"/> options for params/result handling, and
    /// contributes the JSON-RPC envelope context to those options. A host calls it to dispatch JSON-RPC messages
    /// on a wire of its own (a custom transport); the operation wire and MCP do not use it (ADR-0161).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddElarionJsonRpcDispatcher(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionJsonRpcAdapter();
        return services;
    }

    private static void AddElarionJsonRpcAdapter(this IServiceCollection services) {
        // Contribute the JSON-RPC envelope context to the canonical options, first so it wins for envelope types
        // over module/host contexts. A host that must override an envelope type registers its context in
        // ElarionJsonOptions.OverrideTypeInfoResolvers, which is composed ahead of this list.
        services.ConfigureElarionJson(static o => {
            if (!o.TypeInfoResolvers.Contains(JsonRpcJsonContext.Default))
                o.TypeInfoResolvers.Insert(0, JsonRpcJsonContext.Default);
        });
        services.TryAddSingleton(sp => new JsonRpcDispatcher(
            sp.GetRequiredService<OperationDispatcher>(),
            sp.GetRequiredService<IElarionJsonSerialization>().Options,
            sp.GetService<ILogger<JsonRpcDispatcher>>()));
    }
}
