using Elarion.Abstractions.Agents;
using Elarion.JsonRpc.Mcp;

namespace Elarion.Agents;

/// <summary>
/// An agent (ADR-0207): its instructions, the operations it may call, the remote MCP tools and skills it may use, and
/// its model. Built with <see cref="AgentsBuilder.Agent"/>.
/// </summary>
public sealed record AgentDefinition {
    /// <summary>The agent's name, unique in the application; sessions name it.</summary>
    public required string Name { get; init; }

    /// <summary>The agent's instructions, after the base prompt.</summary>
    public string Instructions { get; init; } = "";

    /// <summary>
    /// The operations the agent may call, among those whose transports include <c>OperationTransports.Agent</c> (ADR-0207,
    /// ADR-0234); an empty selection gives it none, and one that names what the composition does not declare fails the
    /// start.
    /// </summary>
    public ToolSelection Tools { get; init; } = ToolSelection.None;

    /// <summary>The tools of remote MCP servers the agent may call: server name to tool names.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> McpTools { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>
    /// The skill folders shipped with the application the agent may use (absolute, or relative to the content root).
    /// Only an agent that names one gets the runtime's skill tool.
    /// </summary>
    public IReadOnlyList<string> Skills { get; init; } = [];

    /// <summary>The model, or <see langword="null"/> for <see cref="AgentsOptions.DefaultModel"/>.</summary>
    public string? Model { get; init; }

    /// <summary>
    /// Whether the model may ask the user questions (the runtime's <c>ask_user</c>, and a remote MCP server's
    /// elicitation), each an <c>input_required</c> interrupt (ADR-0211). On by default.
    /// </summary>
    public bool AsksQuestions { get; init; } = true;

    /// <summary>
    /// The most a session with the agent may be allowed (ADR-0212): its owner chooses a mode up to it.
    /// <see cref="AgentAccessMode.ReadOnly"/> unless the application allows more.
    /// </summary>
    public AgentAccessMode MaxAccessMode { get; init; } = AgentAccessMode.ReadOnly;

    /// <summary>The mode a new session with the agent starts in; at most <see cref="MaxAccessMode"/>.</summary>
    public AgentAccessMode InitialAccessMode { get; init; } = AgentAccessMode.ReadOnly;

    /// <summary>
    /// The remote MCP tools a read-only session may call although they do not declare MCP's <c>readOnlyHint</c>: server
    /// name to tool names, an empty list for every tool of the server (ADR-0212).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReadOnlyMcpTools { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Whether a read-only session may call a remote MCP tool.</summary>
    /// <param name="server">The server's name.</param>
    /// <param name="tool">The tool's name on the server.</param>
    /// <param name="readOnlyHint">The tool's <c>readOnlyHint</c>, when the runtime reports it.</param>
    public bool AllowsInReadOnly(string server, string tool, bool? readOnlyHint) {
        return readOnlyHint is true ||
               (ReadOnlyMcpTools.TryGetValue(server, out var tools) && (tools.Count == 0 || tools.Contains("*") || tools.Contains(tool)));
    }
}

/// <summary>Builds an <see cref="AgentDefinition"/>.</summary>
public sealed class AgentDefinitionBuilder {
    private readonly string _name;
    private readonly List<string> _modules = [];
    private readonly List<string> _tags = [];
    private readonly List<string> _operations = [];
    private readonly List<string> _excluded = [];
    private readonly Dictionary<string, List<string>> _mcpTools = new(StringComparer.Ordinal);
    private readonly List<string> _skills = [];
    private string _instructions = "";
    private string? _model;
    private bool _asksQuestions = true;
    private AgentAccessMode _maxAccessMode = AgentAccessMode.ReadOnly;
    private AgentAccessMode _initialAccessMode = AgentAccessMode.ReadOnly;
    private readonly Dictionary<string, List<string>> _readOnlyMcpTools = new(StringComparer.Ordinal);

    internal AgentDefinitionBuilder(string name) {
        _name = name;
    }

    /// <summary>Sets the agent's instructions, which follow the base prompt.</summary>
    /// <param name="instructions">The instructions.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder Instructions(string instructions) {
        ArgumentNullException.ThrowIfNull(instructions);
        _instructions = instructions;
        return this;
    }

    /// <summary>Chooses every agent-callable operation of a module.</summary>
    /// <param name="module">The module's name.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder Module(string module) {
        ArgumentException.ThrowIfNullOrEmpty(module);
        _modules.Add(module);
        return this;
    }

    /// <summary>Chooses every agent-callable operation with a client tag.</summary>
    /// <param name="tag">The tag's key.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder Tag(string tag) {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        _tags.Add(tag);
        return this;
    }

    /// <summary>Chooses operations by name.</summary>
    /// <param name="operations">The operation names, for example <c>notes.list</c>.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder Operations(params string[] operations) {
        _operations.AddRange(operations);
        return this;
    }

    /// <summary>Leaves operations out, whatever chose them.</summary>
    /// <param name="operations">The operation names.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder Except(params string[] operations) {
        _excluded.AddRange(operations);
        return this;
    }

    /// <summary>Lets the agent call tools of a remote MCP server.</summary>
    /// <param name="server">The server's name in <see cref="AgentsOptions.McpServers"/>.</param>
    /// <param name="tools">The tools' names on the server.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder McpTools(string server, params string[] tools) {
        ArgumentException.ThrowIfNullOrEmpty(server);
        if (!_mcpTools.TryGetValue(server, out var list))
            _mcpTools[server] = list = [];
        list.AddRange(tools);
        return this;
    }

    /// <summary>
    /// Lets the agent use the skills in a folder shipped with the application: each skill is a subfolder with a
    /// <c>SKILL.md</c>. Only an agent that names a skill folder is offered the runtime's skill tool.
    /// </summary>
    /// <param name="folder">The folder, absolute or relative to the content root.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder Skill(string folder) {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        _skills.Add(folder);
        return this;
    }

    /// <summary>Sets the agent's model, instead of <see cref="AgentsOptions.DefaultModel"/>.</summary>
    /// <param name="model">The model's name at the endpoint.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder Model(string model) {
        ArgumentException.ThrowIfNullOrEmpty(model);
        _model = model;
        return this;
    }

    /// <summary>
    /// Keeps the model from asking the user questions: no <c>ask_user</c> tool, and a remote MCP server's elicitation
    /// is declined (ADR-0211).
    /// </summary>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder WithoutQuestions() {
        _asksQuestions = false;
        return this;
    }

    /// <summary>
    /// Sets how much a session with the agent may be allowed, and the mode a new one starts in (ADR-0212). Without it an
    /// agent is read-only: it may call only the application's queries.
    /// </summary>
    /// <param name="highest">The most a session's owner may choose.</param>
    /// <param name="initial">The mode a new session starts in; read-only unless given.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="initial"/> is above <paramref name="highest"/>.</exception>
    public AgentDefinitionBuilder AccessMode(AgentAccessMode highest, AgentAccessMode initial = AgentAccessMode.ReadOnly) {
        if (!Enum.IsDefined(highest) || !Enum.IsDefined(initial))
            throw new ArgumentException("The access mode is not one Elarion knows.");
        if (initial > highest)
            throw new ArgumentException(
                $"Agent '{_name}' would start sessions in {initial}, above the most it allows, {highest}.", nameof(initial));
        _maxAccessMode = highest;
        _initialAccessMode = initial;
        return this;
    }

    /// <summary>
    /// Lets a read-only session call a remote MCP server's tools that do not declare MCP's <c>readOnlyHint</c>, because
    /// the application knows they only read (ADR-0212). A tool that declares the hint needs no listing.
    /// </summary>
    /// <param name="server">The server's name in <see cref="AgentsOptions.McpServers"/>.</param>
    /// <param name="tools">The tools' names on the server; none, or <c>*</c>, for every tool of the server.</param>
    /// <returns>The builder.</returns>
    public AgentDefinitionBuilder ReadOnlyMcpTools(string server, params string[] tools) {
        ArgumentException.ThrowIfNullOrEmpty(server);
        if (!_readOnlyMcpTools.TryGetValue(server, out var list))
            _readOnlyMcpTools[server] = list = [];
        list.AddRange(tools);
        return this;
    }

    internal AgentDefinition Build() {
        return new AgentDefinition {
            Name = _name,
            Instructions = _instructions,
            Tools = new ToolSelection {
                Modules = _modules.ToArray(), Tags = _tags.ToArray(), Operations = _operations.ToArray(),
                Excluded = _excluded.ToArray()
            },
            McpTools = _mcpTools.ToDictionary(static pair => pair.Key,
                static IReadOnlyList<string> (pair) => pair.Value.ToArray(), StringComparer.Ordinal),
            Skills = _skills.ToArray(),
            Model = _model,
            AsksQuestions = _asksQuestions,
            MaxAccessMode = _maxAccessMode,
            InitialAccessMode = _initialAccessMode,
            ReadOnlyMcpTools = _readOnlyMcpTools.ToDictionary(static pair => pair.Key,
                static IReadOnlyList<string> (pair) => pair.Value.ToArray(), StringComparer.Ordinal)
        };
    }
}

/// <summary>Configures the agents: <c>elarion.UseAgents(agents =&gt; agents.Agent("assistant", …))</c>.</summary>
public sealed class AgentsBuilder {
    internal AgentsBuilder(AgentsOptions options) {
        Options = options;
    }

    /// <summary>The options the builder sets; the model endpoint, servers and limits are set here.</summary>
    public AgentsOptions Options { get; }

    /// <summary>Defines an agent.</summary>
    /// <param name="name">The agent's name, unique in the application.</param>
    /// <param name="configure">Its instructions, tools, skills and model.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">An agent with that name is defined already.</exception>
    public AgentsBuilder Agent(string name, Action<AgentDefinitionBuilder> configure) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new AgentDefinitionBuilder(name);
        configure(builder);
        if (!Options.Agents.TryAdd(name, builder.Build()))
            throw new InvalidOperationException($"An agent named '{name}' is defined already.");
        return this;
    }

    /// <summary>
    /// Turns independent agents on (ADR-0328): service accounts to which an administrator gives instructions while the
    /// application runs. The host says which operations it offers them and which occasions can wake them.
    /// </summary>
    /// <param name="configure">The operations, the occasions, skills and a model.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">They are turned on already.</exception>
    public AgentsBuilder IndependentAgents(Action<IndependentAgentsBuilder> configure) {
        ArgumentNullException.ThrowIfNull(configure);
        if (Options.Independent is not null)
            throw new InvalidOperationException("The independent agents are turned on already: configure them in one call.");
        var builder = new IndependentAgentsBuilder();
        configure(builder);
        Options.Independent = builder.Build();
        return this;
    }

    /// <summary>Sets the model endpoint, from configuration and in code.</summary>
    /// <param name="configure">Sets the endpoint's options.</param>
    /// <returns>The builder.</returns>
    public AgentsBuilder ModelEndpoint(Action<ModelEndpointOptions> configure) {
        ArgumentNullException.ThrowIfNull(configure);
        configure(Options.ModelEndpoint);
        return this;
    }

    /// <summary>Adds or changes a remote MCP server.</summary>
    /// <param name="name">The server's name, which agents name in <see cref="AgentDefinitionBuilder.McpTools"/>.</param>
    /// <param name="configure">Sets the server's options.</param>
    /// <returns>The builder.</returns>
    public AgentsBuilder McpServer(string name, Action<RemoteMcpServerOptions> configure) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(configure);
        if (!Options.McpServers.TryGetValue(name, out var server))
            Options.McpServers[name] = server = new RemoteMcpServerOptions();
        configure(server);
        return this;
    }
}
