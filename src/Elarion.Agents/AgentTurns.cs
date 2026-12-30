using System.Diagnostics;
using System.Security.Claims;
using System.Threading.Channels;
using Elarion.Abstractions.Agents;
using Microsoft.Extensions.Hosting;

namespace Elarion.Agents;

/// <summary>Makes the turn of either kind of agent: the one that acts for the signed-in user, and the independent one.</summary>
internal static class AgentTurns {
    /// <summary>Makes a turn and the channel its items arrive in.</summary>
    public static async ValueTask<(AgentTurn Turn, Channel<AgentTurnItem> Items)> CreateAsync(AgentTurnHost host,
        AgentModelCatalog models, AgentsOptions options, IHostEnvironment? environment, AgentSession session,
        AgentDefinition agent, string message, ClaimsPrincipal principal, string systemPrompt, IReadOnlyList<AgentTool> tools,
        IUnattendedCalls? unattended, CancellationToken ct) {
        var context = new AgentHeaderContext { User = principal, SessionId = session.Id, Agent = agent.Name };
        var endpoint = options.ModelEndpoint;
        if (endpoint.BaseUrl is not { } baseUrl)
            throw new InvalidOperationException(
                "The agents have no model endpoint: set AgentsOptions.ModelEndpoint.BaseUrl with UseAgents.");

        var servers = new List<AgentMcpServer>();
        foreach (var (name, serverTools) in agent.McpTools) {
            if (!options.McpServers.TryGetValue(name, out var server) || server.Url is null)
                throw new InvalidOperationException(
                    $"Agent '{agent.Name}' names the remote MCP server '{name}', which has no URL in AgentsOptions.McpServers.");
            servers.Add(new AgentMcpServer {
                Name = name, Url = server.Url, Headers = Merge(server.Headers, server.SessionHeaders?.Invoke(context)),
                Tools = serverTools
            });
        }

        var items = Channel.CreateUnbounded<AgentTurnItem>(new UnboundedChannelOptions { SingleReader = true });
        var turn = new AgentTurn(host, items.Writer) {
            Session = session,
            Agent = agent,
            Message = message,
            User = principal,
            Tools = tools,
            SystemPrompt = systemPrompt,
            Model = await models.ResolveAsync(agent.Model ?? options.DefaultModel, ct).ConfigureAwait(false),
            Endpoint = new AgentEndpoint {
                BaseUrl = baseUrl, ApiKey = endpoint.ApiKey,
                Headers = Merge(endpoint.Headers, endpoint.SessionHeaders?.Invoke(context))
            },
            McpServers = servers,
            Skills = agent.Skills
                .Select(folder => Path.GetFullPath(folder, environment?.ContentRootPath ?? AppContext.BaseDirectory))
                .ToArray(),
            Unattended = unattended
        };
        return (turn, items);
    }

    private static Dictionary<string, string> Merge(IDictionary<string, string> fixedHeaders,
        IReadOnlyDictionary<string, string>? sessionHeaders) {
        var headers = new Dictionary<string, string>(fixedHeaders, StringComparer.OrdinalIgnoreCase);
        if (sessionHeaders is not null)
            foreach (var (name, value) in sessionHeaders)
                headers[name] = value;
        return headers;
    }
}

/// <summary>What a call of an operation is, as a task keeps it: only a command that began keeps a task from running again.</summary>
internal enum AgentCallKind {
    Query,
    Preview,
    Command
}

/// <summary>
/// The calls of a turn nobody watches (ADR-0328). It is asked before each operation, records it, and says as whom it runs.
/// </summary>
internal interface IUnattendedCalls {
    /// <summary>Records the call and answers how it runs, or <see langword="null"/> when the turn may begin none any more.</summary>
    ValueTask<UnattendedCall?> BeginAsync(AgentTool tool, AgentCallKind kind, CancellationToken ct);

    /// <summary>Records how the call ended.</summary>
    /// <param name="call">The call.</param>
    /// <param name="errorCode">The code it failed with, or <see langword="null"/>.</param>
    /// <param name="refused">Whether it was refused before it changed anything, so it does not count as begun.</param>
    ValueTask EndAsync(UnattendedCall call, string? errorCode, bool refused);
}

/// <summary>
/// A recorded call: its number in the attempt, who it runs as, the task and its trace, and the services its scope is made from.
/// </summary>
internal sealed record UnattendedCall(int Number, ClaimsPrincipal Principal, Guid TaskId, ActivityContext Trace,
    IServiceProvider Services);
