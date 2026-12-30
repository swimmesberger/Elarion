using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.Agents;
using Elarion.Agents.Independent;
using Elarion.JsonRpc.Mcp;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the agents' services (ADR-0207).</summary>
public static class AgentsServiceCollectionExtensions {
    /// <summary>
    /// Registers the agents' services with <paramref name="options"/>: the tool catalogue and invoker, the interrupt
    /// broker and the default approval policy, the owner of open turns, the model catalogue, the session service, and the base-directory session store
    /// unless another <see cref="IAgentSessionStore"/> is registered. A host gets it from <c>builder.AddElarion()</c>
    /// when it references the package, configured with <c>UseAgents</c>; call it directly only in a host composed by
    /// hand. An agent runtime (<c>Elarion.Agents.Copilot</c>) is registered on its own.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The agents' options.</param>
    /// <param name="contentRoot">The directory a relative session directory is under.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddElarionAgents(this IServiceCollection services, AgentsOptions options,
        string contentRoot) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(contentRoot);

        services.AddElarionJson();
        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new AgentToolCatalog(sp.GetRequiredService<OperationDispatcher>(),
            sp.GetRequiredService<IElarionJsonSerialization>(), sp.GetService<IRpcMcpMetadataSource>()));
        services.TryAddSingleton(sp => new AgentToolInvoker(sp.GetRequiredService<OperationDispatcher>(), sp,
            sp.GetRequiredService<IElarionJsonSerialization>()));
        services.TryAddSingleton<AgentInterruptBroker>();
        services.TryAddSingleton<IAgentApprovalPolicy, DefaultAgentApprovalPolicy>();
        services.TryAddSingleton<AgentModelCatalog>();
        services.TryAddSingleton<AgentTurnHost>();
        services.TryAddSingleton<AgentRuns>();
        // The parked turns' owner stops with the host: every open turn is cancelled (ADR-0211).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AgentRuns>(
            static sp => sp.GetRequiredService<AgentRuns>()));
        services.TryAddScoped<AgentCaller>();
        services.TryAddScoped<AgentSessions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDispatchScopeInitializer, AgentCallScopeInitializer>());
        var directory = Path.GetFullPath(options.SessionDirectory, contentRoot);
        services.TryAddSingleton<IAgentSessionStore>(new SessionDirectory(directory).CreateStore);
        // ADR-0328: tables, a queue and services of the independent agents, only where the host turned them on.
        if (options.Independent is not null) IndependentAgentsRegistration.Add(services);
        return services;
    }
}
