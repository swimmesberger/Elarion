using Elarion.Abstractions.Hosting;
using Elarion.Agents;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The agents option of the composition entry (ADR-0152, ADR-0207).</summary>
public static class AgentsElarionBuilderExtensions {
    /// <summary>
    /// Configures the agents: the model endpoint, remote MCP servers, model limits and the agents themselves.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.AddElarion(elarion => elarion.UseAgents(agents => agents
    ///     .ModelEndpoint(endpoint => endpoint.Bind(builder.Configuration.GetSection("Agents:ModelEndpoint")))
    ///     .Agent("assistant", agent => agent
    ///         .Instructions("You help the signed-in user with their notes.")
    ///         .Module("Notes")
    ///         .Except("notes.purge"))));
    /// </code>
    /// </example>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">Configures the agents.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseAgents(this IElarionBuilder elarion, Action<AgentsBuilder> configure) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(configure);
        configure(new AgentsBuilder(elarion.Options<AgentsOptions>()));
        return elarion;
    }
}
