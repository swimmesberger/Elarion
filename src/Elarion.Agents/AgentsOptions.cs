using System.Security.Claims;
using Microsoft.Extensions.Configuration;

namespace Elarion.Agents;

/// <summary>
/// The options of the agents (ADR-0207): the model endpoint, the remote MCP servers, the models' limits, the approval
/// timeout, the base prompt, and the agents themselves. Set with <c>UseAgents</c> on the composition entry.
/// </summary>
public sealed class AgentsOptions {
    /// <summary>The model endpoint every agent's model requests go to.</summary>
    public ModelEndpointOptions ModelEndpoint { get; } = new();

    /// <summary>The remote MCP servers agents may take tools from, by name.</summary>
    public IDictionary<string, RemoteMcpServerOptions> McpServers { get; } =
        new Dictionary<string, RemoteMcpServerOptions>(StringComparer.Ordinal);

    /// <summary>
    /// The limits of models by name, which win over what the endpoint's model list says (ADR-0207 decision 9). A model
    /// with neither gets the runtime's defaults.
    /// </summary>
    public IDictionary<string, AgentModelLimits> Models { get; } =
        new Dictionary<string, AgentModelLimits>(StringComparer.Ordinal);

    /// <summary>The model an agent uses when it names none. <c>auto</c> lets the endpoint choose.</summary>
    public string DefaultModel { get; set; } = "auto";

    /// <summary>How long the endpoint's model list is kept before it is read again.</summary>
    public TimeSpan ModelListCacheDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long an interrupt (an approval, a decision, a question) stays open for the user (ADR-0211): its
    /// <c>expiresAt</c> is this long after it opened, and a turn whose interrupt expires is cancelled.
    /// </summary>
    public TimeSpan InterruptTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How many turns of one user may be open at once, running or waiting for the user, across their sessions on this
    /// node (ADR-0211); a turn beyond it is refused with <c>agents.too_many_turns</c>.
    /// </summary>
    public int MaxTurnsPerUser { get; set; } = 5;

    /// <summary>
    /// The text every agent's system prompt starts with, before the agent's instructions (ADR-0207 decision 7).
    /// Defaults to <see cref="AgentPrompt.DefaultBaseText"/>; an empty text leaves only the agent's instructions.
    /// </summary>
    public string BasePrompt { get; set; } = AgentPrompt.DefaultBaseText;

    /// <summary>
    /// The directory the default session store keeps sessions in, when no other store is registered. Relative to the
    /// application's content root; defaults to <c>agent-sessions</c>.
    /// </summary>
    public string SessionDirectory { get; set; } = "agent-sessions";

    /// <summary>
    /// What the host offers to independent agents (ADR-0328), or <see langword="null"/> when it has none: then it gets no table,
    /// queue or worker of them.
    /// </summary>
    public IndependentAgentsOptions? Independent { get; internal set; }

    internal Dictionary<string, AgentDefinition> Agents { get; } = new(StringComparer.Ordinal);
}

/// <summary>The model endpoint: where model requests go and what they carry (ADR-0207).</summary>
public sealed class ModelEndpointOptions {
    /// <summary>The endpoint's base URL; requests go to <c>{BaseUrl}/v1/messages</c>.</summary>
    public Uri? BaseUrl { get; set; }

    /// <summary>The endpoint's key, sent as <c>x-api-key</c>. Keep it in a secret store, not in a file.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Headers every request to the endpoint carries.</summary>
    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Headers for one session, from its user and its id, sent with every request of that session besides
    /// <see cref="Headers"/>; the callback's value wins for a header both name. <see langword="null"/> for none.
    /// </summary>
    public Func<AgentHeaderContext, IReadOnlyDictionary<string, string>>? SessionHeaders { get; set; }

    /// <summary>Reads <c>BaseUrl</c>, <c>ApiKey</c> and <c>Headers:*</c> from a configuration section.</summary>
    /// <param name="section">The section, for example <c>Agents:ModelEndpoint</c>.</param>
    public void Bind(IConfiguration section) {
        ArgumentNullException.ThrowIfNull(section);
        if (section["BaseUrl"] is { Length: > 0 } baseUrl)
            BaseUrl = new Uri(baseUrl, UriKind.Absolute);
        if (section["ApiKey"] is { Length: > 0 } apiKey)
            ApiKey = apiKey;
        foreach (var header in section.GetSection("Headers").GetChildren())
            if (header.Value is { } value)
                Headers[header.Key] = value;
    }
}

/// <summary>A remote MCP server an agent may take tools from (ADR-0207).</summary>
public sealed class RemoteMcpServerOptions {
    /// <summary>The server's Streamable HTTP URL.</summary>
    public Uri? Url { get; set; }

    /// <summary>Headers every request to the server carries.</summary>
    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Headers for one session, from its user and its id, sent besides <see cref="Headers"/>; <see langword="null"/>
    /// for none.
    /// </summary>
    public Func<AgentHeaderContext, IReadOnlyDictionary<string, string>>? SessionHeaders { get; set; }

    /// <summary>Whether a call of one of the server's tools asks the user first. Defaults to <see langword="true"/>.</summary>
    public bool AskBeforeCalls { get; set; } = true;

    /// <summary>Reads <c>Url</c> and <c>Headers:*</c> from a configuration section.</summary>
    /// <param name="section">The section, for example <c>Agents:McpServers:search</c>.</param>
    public void Bind(IConfiguration section) {
        ArgumentNullException.ThrowIfNull(section);
        if (section["Url"] is { Length: > 0 } url)
            Url = new Uri(url, UriKind.Absolute);
        foreach (var header in section.GetSection("Headers").GetChildren())
            if (header.Value is { } value)
                Headers[header.Key] = value;
    }
}

/// <summary>What a header callback knows: the session's user and the session.</summary>
public sealed record AgentHeaderContext {
    /// <summary>The signed-in user the turn runs for.</summary>
    public required ClaimsPrincipal User { get; init; }

    /// <summary>The session's id.</summary>
    public required string SessionId { get; init; }

    /// <summary>The agent's name.</summary>
    public required string Agent { get; init; }
}

/// <summary>The limits of a model, in tokens (ADR-0207 decision 9).</summary>
public sealed record AgentModelLimits {
    /// <summary>How many tokens of input the model takes, or <see langword="null"/> when unknown.</summary>
    public int? ContextTokens { get; init; }

    /// <summary>How many tokens the model may answer with, or <see langword="null"/> when unknown.</summary>
    public int? MaxOutputTokens { get; init; }
}
