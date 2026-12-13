using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Serialization;
using Elarion.Agents;
using Elarion.Agents.Copilot;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the agent runtime over <c>Microsoft.Copilot.SDK</c> (ADR-0207).</summary>
public static class CopilotAgentRuntimeServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="CopilotAgentRuntime"/> as the <see cref="IAgentRuntime"/>, unless another is registered.
    /// A host gets it from <c>builder.AddElarion()</c> when it references the package; call it directly only in a host
    /// composed by hand.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The runtime's options.</param>
    /// <param name="contentRoot">The directory a relative base directory is under.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddElarionCopilotAgentRuntime(this IServiceCollection services,
        CopilotAgentOptions options, string contentRoot) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(contentRoot);
        services.TryAddSingleton(options);
        services.TryAddSingleton<IAgentRuntime>(sp => new CopilotAgentRuntime(sp.GetRequiredService<CopilotAgentOptions>(),
            sp.GetRequiredService<IAgentSessionStore>(), sp.GetRequiredService<IElarionJsonSerialization>(),
            sp.GetRequiredService<ILogger<CopilotAgentRuntime>>(), contentRoot));
        return services;
    }
}
