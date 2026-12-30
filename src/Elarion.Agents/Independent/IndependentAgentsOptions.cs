using Elarion.JsonRpc.Mcp;

namespace Elarion.Agents;

/// <summary>An occasion code can announce to independent agents (ADR-0328).</summary>
/// <param name="Name">Its name, for example <c>inbox.mailArrived</c>.</param>
/// <param name="Title">What a person reads, for example "A customer's mail arrived".</param>
/// <param name="Permission">The permission an agent's account needs to hear it.</param>
public sealed record AgentOccasion(string Name, string Title, string Permission);

/// <summary>The limits of each independent agent, the same for all of a host (ADR-0328).</summary>
public sealed record IndependentAgentLimits {
    /// <summary>The tasks an agent starts in any 24 hours; more of them wait.</summary>
    public int TasksPerDay { get; init; } = 100;

    /// <summary>The tasks an agent starts for one key in any 24 hours; more of them wait. A task without a key has no such limit.</summary>
    public int TasksPerKeyAndDay { get; init; } = 10;

    /// <summary>The tokens a task uses, input and output of all its attempts together; it can go over by one answer of the model.</summary>
    public long TokensPerTask { get; init; } = 500_000;

    /// <summary>How long the attempts of a task run together.</summary>
    public TimeSpan TimePerTask { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How long after its first text a task may still start; after that it expires.</summary>
    public TimeSpan ExpireAfter { get; init; } = TimeSpan.FromDays(3);

    /// <summary>How long a task is kept after its end.</summary>
    public TimeSpan KeepFor { get; init; } = TimeSpan.FromDays(30);

    internal bool AreValid => TasksPerDay > 0 && TasksPerKeyAndDay > 0 && TokensPerTask > 0 && TimePerTask > TimeSpan.Zero
                              && ExpireAfter > TimeSpan.Zero && KeepFor > TimeSpan.Zero;
}

/// <summary>What a host offers to independent agents, and what can wake them (ADR-0328); no agent is named here.</summary>
public sealed class IndependentAgentsOptions {
    /// <summary>The configuration key that keeps every independent agent off when it is <c>false</c>.</summary>
    public const string EnabledKey = "Agents:IndependentAgents:Enabled";

    /// <summary>The operations the host offers; an agent gets those of them its account may call.</summary>
    public ToolSelection Tools { get; internal set; } = ToolSelection.None;

    /// <summary>The occasions code can announce, in the order they were declared.</summary>
    public IReadOnlyList<AgentOccasion> Occasions { get; internal set; } = [];

    /// <summary>The skill folders shipped with the application every independent agent may use.</summary>
    public IReadOnlyList<string> Skills { get; internal set; } = [];

    /// <summary>The model, or <see langword="null"/> for <see cref="AgentsOptions.DefaultModel"/>.</summary>
    public string? Model { get; internal set; }

    /// <summary>The limits of each agent.</summary>
    public IndependentAgentLimits Limits { get; internal set; } = new();

    // What the declaration got wrong, for the check at the start of the host, which says all of it at once.
    internal IReadOnlyList<string> Mistakes { get; set; } = [];

    /// <summary>The occasion of a name, or <see langword="null"/>.</summary>
    /// <param name="name">The name.</param>
    public AgentOccasion? Occasion(string name) {
        return Occasions.FirstOrDefault(occasion => string.Equals(occasion.Name, name, StringComparison.Ordinal));
    }
}

/// <summary>Builds the <see cref="IndependentAgentsOptions"/>.</summary>
public sealed class IndependentAgentsBuilder {
    private readonly List<string> _modules = [];
    private readonly List<string> _tags = [];
    private readonly List<string> _operations = [];
    private readonly List<string> _excluded = [];
    private readonly List<string> _skills = [];
    private readonly List<AgentOccasion> _occasions = [];
    private readonly List<string> _mistakes = [];
    private string? _model;
    private IndependentAgentLimits _limits = new();

    internal IndependentAgentsBuilder() { }

    /// <summary>Offers every agent-callable operation of a module.</summary>
    /// <param name="module">The module's name.</param>
    /// <returns>The builder.</returns>
    public IndependentAgentsBuilder Module(string module) {
        ArgumentException.ThrowIfNullOrEmpty(module);
        _modules.Add(module);
        return this;
    }

    /// <summary>Offers every agent-callable operation with a client tag.</summary>
    /// <param name="tag">The tag's key.</param>
    /// <returns>The builder.</returns>
    public IndependentAgentsBuilder Tag(string tag) {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        _tags.Add(tag);
        return this;
    }

    /// <summary>Offers operations by name.</summary>
    /// <param name="operations">The operation names.</param>
    /// <returns>The builder.</returns>
    public IndependentAgentsBuilder Operations(params string[] operations) {
        _operations.AddRange(operations);
        return this;
    }

    /// <summary>Leaves operations out, whatever chose them.</summary>
    /// <param name="operations">The operation names.</param>
    /// <returns>The builder.</returns>
    public IndependentAgentsBuilder Except(params string[] operations) {
        _excluded.AddRange(operations);
        return this;
    }

    /// <summary>Declares an occasion that code announces with <c>IAgentOccasions</c>.</summary>
    /// <param name="name">Its name, unique in the host.</param>
    /// <param name="title">What a person reads on the page of the agents.</param>
    /// <param name="permission">The permission an agent's account needs to hear it: who may read mails hears of mails.</param>
    /// <returns>The builder.</returns>
    public IndependentAgentsBuilder Occasion(string name, string title, string permission) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (string.IsNullOrWhiteSpace(permission))
            _mistakes.Add($"The occasion '{name}' has no permission: name the one an agent's account needs to hear it.");
        if (_occasions.Any(occasion => string.Equals(occasion.Name, name, StringComparison.Ordinal)))
            _mistakes.Add($"The occasion '{name}' is declared twice: give each occasion a name of its own.");
        _occasions.Add(new AgentOccasion(name, title, permission));
        return this;
    }

    /// <summary>Lets every independent agent use the skills in a folder shipped with the application.</summary>
    /// <param name="folder">The folder, absolute or relative to the content root.</param>
    /// <returns>The builder.</returns>
    public IndependentAgentsBuilder Skill(string folder) {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        _skills.Add(folder);
        return this;
    }

    /// <summary>Sets the model, instead of <see cref="AgentsOptions.DefaultModel"/>.</summary>
    /// <param name="model">The model's name at the endpoint.</param>
    /// <returns>The builder.</returns>
    public IndependentAgentsBuilder Model(string model) {
        ArgumentException.ThrowIfNullOrEmpty(model);
        _model = model;
        return this;
    }

    /// <summary>Sets the limits of each agent.</summary>
    /// <param name="limits">The limits; what it does not name has the value of <see cref="IndependentAgentLimits"/>.</param>
    /// <returns>The builder.</returns>
    public IndependentAgentsBuilder Limits(IndependentAgentLimits limits) {
        ArgumentNullException.ThrowIfNull(limits);
        if (!limits.AreValid) _mistakes.Add("Each limit of the independent agents has to be more than zero.");
        _limits = limits;
        return this;
    }

    internal IndependentAgentsOptions Build() {
        return new IndependentAgentsOptions {
            Tools = new ToolSelection {
                Modules = [.. _modules], Tags = [.. _tags], Operations = [.. _operations], Excluded = [.. _excluded]
            },
            Occasions = [.. _occasions], Skills = [.. _skills], Model = _model, Limits = _limits, Mistakes = [.. _mistakes]
        };
    }
}
