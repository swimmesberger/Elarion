using Elarion.Abstractions.Hosting;
using Elarion.Agents.Copilot;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The agent runtime option of the composition entry (ADR-0152, ADR-0207).</summary>
public static class CopilotAgentRuntimeElarionBuilderExtensions {
    /// <summary>
    /// Configures the agent runtime: how the host connects to it, its directory and its process's environment. A host
    /// that references <c>Elarion.Agents.Copilot</c> gets the runtime without calling this.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">Configures the runtime.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseCopilotAgentRuntime(this IElarionBuilder elarion, Action<CopilotAgentOptions> configure) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(configure);
        configure(elarion.Options<CopilotAgentOptions>());
        return elarion;
    }
}
