using System.ComponentModel;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Previews;

namespace Elarion.Agents.Independent.Operations;

/// <summary>Lists the independent agents.</summary>
public sealed record ListIndependentAgents : IQuery;

/// <summary>The answer of <c>independentAgents.list</c>.</summary>
public sealed record IndependentAgentList {
    /// <summary>The service accounts that are agents or can become one, by name.</summary>
    public required IReadOnlyList<IndependentAgentView> Agents { get; init; }

    /// <summary>The limits of each agent.</summary>
    public required IndependentAgentLimitsView Limits { get; init; }
}

/// <summary>The limits of each agent, the same for all of the application.</summary>
public sealed record IndependentAgentLimitsView {
    /// <summary>The tasks an agent starts in any 24 hours.</summary>
    public required int TasksPerDay { get; init; }

    /// <summary>The tasks it starts for one key in any 24 hours.</summary>
    public required int TasksPerKeyAndDay { get; init; }

    /// <summary>The tokens a task may use.</summary>
    public required long TokensPerTask { get; init; }

    /// <summary>How many minutes a task may run.</summary>
    public required double MinutesPerTask { get; init; }
}

/// <summary>Why an agent does not run, whether or not it is on.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IndependentAgentHindrance>))]
public enum IndependentAgentHindrance {
    /// <summary>The configuration of the application keeps all independent agents off.</summary>
    Configuration = 0,

    /// <summary>Its service account is disabled.</summary>
    AccountDisabled,

    /// <summary>It has no instructions yet.</summary>
    NoInstructions
}

/// <summary>An independent agent, or a service account that can become one.</summary>
public sealed record IndependentAgentView {
    /// <summary>The service account, which is the agent's id.</summary>
    public required Guid ServiceAccountId { get; init; }

    /// <summary>The name of the account.</summary>
    public required string Name { get; init; }

    /// <summary>What the account is for.</summary>
    public string? Description { get; init; }

    /// <summary>Whether somebody turned it on.</summary>
    public required bool IsOn { get; init; }

    /// <summary>Why it does not run; <see langword="null"/> when nothing but <see cref="IsOn"/> decides it.</summary>
    public IndependentAgentHindrance? Hindrance { get; init; }

    /// <summary>The user id of whoever turned it on last.</summary>
    public string? ResponsibleUserId { get; init; }

    /// <summary>Since when it is on.</summary>
    public DateTimeOffset? OnSince { get; init; }

    /// <summary>The version of its purpose, which a change names; 0 before the first.</summary>
    public required long Version { get; init; }

    /// <summary>Its instructions.</summary>
    public required string Instructions { get; init; }

    /// <summary>When it wakes by the clock.</summary>
    public AgentSchedule? Schedule { get; init; }

    /// <summary>The next time its schedule comes; <see langword="null"/> while it is off.</summary>
    public DateTimeOffset? NextRunAt { get; init; }

    /// <summary>The occasions it does not hear although its account may, also those that this version does not declare. A change names all of them.</summary>
    public required IReadOnlyList<string> MutedOccasions { get; init; }

    /// <summary>Every occasion of the application, and whether the agent hears it.</summary>
    public required IReadOnlyList<HeardOccasionView> Occasions { get; init; }

    /// <summary>The operations it is offered: those of the application's selection that its account may call.</summary>
    public required IReadOnlyList<string> Operations { get; init; }

    /// <summary>The tasks it started in the last 24 hours, which count for the limit.</summary>
    public required int TasksStartedInDay { get; init; }

    /// <summary>The tasks that wait.</summary>
    public required int WaitingTasks { get; init; }

    /// <summary>The tasks that run.</summary>
    public required int RunningTasks { get; init; }
}

/// <summary>An occasion as an agent stands to it. It hears one that it may know of and that is not muted.</summary>
public sealed record HeardOccasionView {
    /// <summary>The occasion's name.</summary>
    public required string Name { get; init; }

    /// <summary>What a person reads.</summary>
    public required string Title { get; init; }

    /// <summary>The permission it needs.</summary>
    public required string Permission { get; init; }

    /// <summary>Whether the account holds the permission.</summary>
    public required bool HoldsPermission { get; init; }

    /// <summary>Whether somebody muted it for this agent.</summary>
    public required bool IsMuted { get; init; }
}

/// <summary>Lists the independent agents with their instructions, what they hear and what they may do.</summary>
[Operation(IndependentAgentsModule.List, Transports = IndependentAgentsModule.Transports)]
[Description("Lists the service accounts that act for themselves or can be set up to: whether each is on or why it cannot run, its instructions, its schedule, the occasions it hears and the operations it is offered.")]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class ListIndependentAgentsHandler(IndependentAgentBrowser agents, IServiceProvider services)
    : IHandler<ListIndependentAgents, Result<IndependentAgentList>> {
    /// <inheritdoc />
    public async ValueTask<Result<IndependentAgentList>> HandleAsync(ListIndependentAgents query, CancellationToken ct) {
        if (AgentStore.Refuse(services) is { } refused) return refused;

        return await agents.ListAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Lists the occasions.</summary>
public sealed record ListAgentOccasions : IQuery;

/// <summary>The answer of <c>independentAgents.occasions.list</c>.</summary>
public sealed record AgentOccasionList {
    /// <summary>The occasions, in the order the application declares them.</summary>
    public required IReadOnlyList<AgentOccasionView> Occasions { get; init; }
}

/// <summary>Something that can wake agents.</summary>
public sealed record AgentOccasionView {
    /// <summary>Its name.</summary>
    public required string Name { get; init; }

    /// <summary>What a person reads.</summary>
    public required string Title { get; init; }

    /// <summary>The permission an agent's account needs to hear it.</summary>
    public required string Permission { get; init; }

    /// <summary>How many agents hear it now: they are on, can run, hold the permission and have it not muted.</summary>
    public required int Hearing { get; init; }
}

/// <summary>Lists what can wake the independent agents, and how many hear it.</summary>
[Operation(IndependentAgentsModule.ListOccasions, Transports = IndependentAgentsModule.Transports)]
[Description("Lists the occasions of the application that can wake independent agents, the permission each needs, and how many agents hear it now.")]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class ListAgentOccasionsHandler(IndependentAgentBrowser agents, IServiceProvider services)
    : IHandler<ListAgentOccasions, Result<AgentOccasionList>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentOccasionList>> HandleAsync(ListAgentOccasions query, CancellationToken ct) {
        if (AgentStore.Refuse(services) is { } refused) return refused;

        return await agents.ListOccasionsAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Replaces the purpose of an agent, or gives a service account its first one.</summary>
public sealed record UpdateIndependentAgent : IPreviewableRequest {
    /// <summary>The service account.</summary>
    [Description("The id of the agent's service account.")]
    public required Guid ServiceAccountId { get; init; }

    /// <summary>The version the change is based on (<see cref="IndependentAgentView.Version"/>); 0 for the first purpose.</summary>
    [Description("The version the change is based on, 0 for the first purpose. The call is refused when somebody changed the agent since.")]
    public required long Version { get; init; }

    /// <summary>What it is to do.</summary>
    [Description("What the agent is to do, in up to 20,000 characters.")]
    public required string Instructions { get; init; }

    /// <summary>All occasions it does not hear from now on although its account may.</summary>
    [Description("All occasions the agent does not hear from now on although its account may, by name.")]
    public required IReadOnlyList<string> MutedOccasions { get; init; }

    /// <summary>When it wakes by the clock from now on; leaving it out removes the schedule.</summary>
    [Description("When it wakes by the clock: a cron expression of five fields and a time zone. Leaving it out removes the schedule.")]
    public AgentSchedule? Schedule { get; init; }

    /// <inheritdoc />
    [Description("Whether only to check the change and to answer the next times of its schedule. Nothing is written then.")]
    public bool Preview { get; init; } = false;

    /// <inheritdoc />
    [Description("The previewFingerprint of the preview this change was decided on.")]
    public string? PreviewFingerprint { get; init; } = null;
}

/// <summary>What a change of an agent's purpose leads to.</summary>
public sealed record UpdatedIndependentAgent : IPreviewOutcome<UpdatedIndependentAgent> {
    /// <summary>The service account.</summary>
    public required Guid ServiceAccountId { get; init; }

    /// <summary>The version after the change.</summary>
    public required long Version { get; init; }

    /// <summary>The next times of the schedule, at most five, whether or not the agent is on. Each of them costs a run of the model.</summary>
    public required IReadOnlyList<DateTimeOffset> NextTimes { get; init; }

    /// <summary>How often the schedule comes on a day on which it does; it counts for the tasks of the day.</summary>
    public required int TimesPerDay { get; init; }

    /// <inheritdoc />
    public string? PreviewFingerprint { get; init; }

    /// <inheritdoc />
    public UpdatedIndependentAgent WithPreviewFingerprint(string? fingerprint) => this with { PreviewFingerprint = fingerprint };
}

/// <summary>Replaces the instructions, the muted occasions and the schedule of an agent. Its next task runs with them.</summary>
[Operation(IndependentAgentsModule.Update, Transports = IndependentAgentsModule.Transports)]
[Auditable(Resource = IndependentAgentsModule.Resource, RequiresTrail = false)]
[Description("Replaces the instructions, the muted occasions and the schedule of an independent agent, or sets a service account up as one. Its next task runs with them. It does not turn the agent on and does not change what it may do.")]
[ProducesError(IndependentAgentErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(IndependentAgentErrorCodes.Changed, ErrorKind.Conflict)]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class UpdateIndependentAgentHandler(IndependentAgents agents, TimeProvider time, IAuditScope audit)
    : IHandler<UpdateIndependentAgent, Result<UpdatedIndependentAgent>> {
    private const int MaxMuted = 200;
    private const int Times = 5;

    /// <inheritdoc />
    public async ValueTask<Result<UpdatedIndependentAgent>> HandleAsync(UpdateIndependentAgent command, CancellationToken ct) {
        audit.SetResourceId(command.ServiceAccountId.ToString());
        if (command.MutedOccasions.Count > MaxMuted || command.MutedOccasions.Any(static name => name is null or { Length: 0 or > 200 }))
            return AppError.Validation("The muted occasions are wrong.", new Dictionary<string, string[]> {
                ["mutedOccasions"] = [$"Up to {MaxMuted} occasions can be muted, each by its name."]
            });

        var changed = await agents.SetPurposeAsync(command.ServiceAccountId, command.Version, new AgentPurpose {
            Instructions = command.Instructions, MutedOccasions = command.MutedOccasions, Schedule = command.Schedule
        }, ct).ConfigureAwait(false);
        if (!changed.IsSuccess) return changed.Error!;

        var now = time.GetUtcNow();
        var next = new List<DateTimeOffset>(Times);
        for (var at = command.Schedule?.NextAfter(now); at is { } found && next.Count < Times; at = command.Schedule!.NextAfter(found))
            next.Add(found);
        return new UpdatedIndependentAgent {
            ServiceAccountId = command.ServiceAccountId, Version = changed.Value!.Version, NextTimes = next,
            TimesPerDay = command.Schedule?.TimesPerDay(now) ?? 0
        };
    }
}

/// <summary>How an agent stands after it was turned on or off.</summary>
public sealed record IndependentAgentSwitch {
    /// <summary>The service account.</summary>
    public required Guid ServiceAccountId { get; init; }

    /// <summary>Whether it is on.</summary>
    public required bool IsOn { get; init; }

    /// <summary>The user id of whoever turned it on last.</summary>
    public string? ResponsibleUserId { get; init; }

    /// <summary>The next time its schedule comes.</summary>
    public DateTimeOffset? NextRunAt { get; init; }

    internal static Result<IndependentAgentSwitch> Of(Result<IndependentAgent> agent) {
        return agent.IsSuccess
            ? new IndependentAgentSwitch {
                ServiceAccountId = agent.Value!.ServiceAccountId, IsOn = agent.Value.IsOn,
                ResponsibleUserId = agent.Value.ResponsibleUserId, NextRunAt = agent.Value.NextRunAt
            }
            : agent.Error!;
    }
}

/// <summary>Turns an agent on.</summary>
public sealed record TurnOnIndependentAgent : ICommand {
    /// <summary>The service account.</summary>
    [Description("The id of the agent's service account.")]
    public required Guid ServiceAccountId { get; init; }
}

/// <summary>Turns an agent on and makes the caller responsible for it. What happened before gives it no task.</summary>
[Operation(IndependentAgentsModule.TurnOn, Transports = IndependentAgentsModule.Transports)]
[Auditable(Resource = IndependentAgentsModule.Resource, RequiresTrail = false)]
[Description("Turns an independent agent on and records the caller as responsible for it, also when it was on. What happened before gives it no task.")]
[ProducesError(IndependentAgentErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(IndependentAgentErrorCodes.NoInstructions, ErrorKind.BusinessRule)]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class TurnOnIndependentAgentHandler(IndependentAgents agents, IAuditScope audit)
    : IHandler<TurnOnIndependentAgent, Result<IndependentAgentSwitch>> {
    /// <inheritdoc />
    public async ValueTask<Result<IndependentAgentSwitch>> HandleAsync(TurnOnIndependentAgent command, CancellationToken ct) {
        audit.SetResourceId(command.ServiceAccountId.ToString());
        return IndependentAgentSwitch.Of(await agents.TurnOnAsync(command.ServiceAccountId, ct).ConfigureAwait(false));
    }
}

/// <summary>Turns an agent off.</summary>
public sealed record TurnOffIndependentAgent : ICommand {
    /// <summary>The service account.</summary>
    [Description("The id of the agent's service account.")]
    public required Guid ServiceAccountId { get; init; }
}

/// <summary>Turns an agent off: what waits is cancelled, and what runs begins no further operation.</summary>
[Operation(IndependentAgentsModule.TurnOff, Transports = IndependentAgentsModule.Transports)]
[Auditable(Resource = IndependentAgentsModule.Resource, RequiresTrail = false)]
[Description("Turns an independent agent off. Its waiting tasks are cancelled, and a running one begins no further operation once this answered.")]
[ProducesError(IndependentAgentErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class TurnOffIndependentAgentHandler(IndependentAgents agents, IAuditScope audit)
    : IHandler<TurnOffIndependentAgent, Result<IndependentAgentSwitch>> {
    /// <inheritdoc />
    public async ValueTask<Result<IndependentAgentSwitch>> HandleAsync(TurnOffIndependentAgent command, CancellationToken ct) {
        audit.SetResourceId(command.ServiceAccountId.ToString());
        return IndependentAgentSwitch.Of(await agents.TurnOffAsync(command.ServiceAccountId, ct).ConfigureAwait(false));
    }
}

/// <summary>Runs an agent once.</summary>
public sealed record RunIndependentAgentNow : ICommand {
    /// <summary>The service account.</summary>
    [Description("The id of the agent's service account.")]
    public required Guid ServiceAccountId { get; init; }
}

/// <summary>A task that a person gave an agent.</summary>
public sealed record GivenAgentTask {
    /// <summary>The task.</summary>
    public required Guid TaskId { get; init; }
}

/// <summary>Gives an agent that is on a task now, and leaves its schedule as it is.</summary>
[Operation(IndependentAgentsModule.RunNow, Transports = IndependentAgentsModule.Transports)]
[Auditable(Resource = IndependentAgentsModule.Resource, RequiresTrail = false)]
[Description("Gives an independent agent that is on a task now, without a reason of its own. Its schedule stays as it is. The task counts for the limits and answers with its id.")]
[ProducesError(IndependentAgentErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(IndependentAgentErrorCodes.Off, ErrorKind.BusinessRule)]
[ProducesError(IndependentAgentErrorCodes.CausedByItself, ErrorKind.BusinessRule)]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class RunIndependentAgentNowHandler(IndependentAgents agents, IAuditScope audit)
    : IHandler<RunIndependentAgentNow, Result<GivenAgentTask>> {
    /// <inheritdoc />
    public async ValueTask<Result<GivenAgentTask>> HandleAsync(RunIndependentAgentNow command, CancellationToken ct) {
        audit.SetResourceId(command.ServiceAccountId.ToString());
        var given = await agents.RunNowAsync(command.ServiceAccountId, ct).ConfigureAwait(false);
        return given.IsSuccess ? new GivenAgentTask { TaskId = given.Value } : given.Error!;
    }
}
