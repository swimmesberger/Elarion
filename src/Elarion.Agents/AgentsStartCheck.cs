using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents;

internal static class AgentsStartCheck {
    // A capability a composed module uses without a provider refuses the host (framework.instructions): the Agents module
    // needs a runtime, and an agent needs a model endpoint to talk to.
    public static string? Check(IServiceProvider services) {
        var options = services.GetRequiredService<AgentsOptions>();
        if (options.Agents.Count == 0)
            return null;
        if (services.GetService<IAgentRuntime>() is null)
            return "The agents need an agent runtime: reference Elarion.Agents.Copilot, or register an IAgentRuntime.";
        if (options.ModelEndpoint.BaseUrl is null)
            return "The agents need a model endpoint: set AgentsOptions.ModelEndpoint.BaseUrl with UseAgents.";
        foreach (var agent in options.Agents.Values)
        foreach (var server in agent.McpTools.Keys)
            if (!options.McpServers.TryGetValue(server, out var mcp) || mcp.Url is null)
                return $"Agent '{agent.Name}' names the remote MCP server '{server}', which has no URL.";
        return null;
    }
}
