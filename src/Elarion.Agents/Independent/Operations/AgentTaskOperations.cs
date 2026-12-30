using System.ComponentModel;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Paging;

namespace Elarion.Agents.Independent.Operations;

/// <summary>What a task came to, as a person asks for it. It follows from the commands that succeeded, never from what the agent says.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentTaskEffect>))]
public enum AgentTaskEffect {
    /// <summary>A command of it succeeded, however it ended.</summary>
    Changed = 0,

    /// <summary>It ended, and no command of it succeeded.</summary>
    ChangedNothing,

    /// <summary>It failed, was interrupted or expired.</summary>
    EndedBadly
}

/// <summary>What woke an agent for a task.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentTaskWaker>))]
public enum AgentTaskWaker {
    /// <summary>One or several occasions.</summary>
    Occasion = 0,

    /// <summary>The agent's schedule.</summary>
    Schedule,

    /// <summary>A person, who ran the agent or repeated a task.</summary>
    Person
}

/// <summary>A limit a task waits for.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentTaskLimit>))]
public enum AgentTaskLimit {
    /// <summary>The tasks an agent starts in 24 hours.</summary>
    TasksPerDay = 0,

    /// <summary>The tasks it starts for one key in 24 hours.</summary>
    TasksPerKeyAndDay
}

/// <summary>Lists the tasks of the independent agents, newest first, a page at a time. Every part narrows it.</summary>
public sealed record ListAgentTasks : IQuery, IKeysetPageRequest {
    /// <summary>The tasks of one agent.</summary>
    [Description("The tasks of one agent, by the id of its service account.")]
    public Guid? ServiceAccountId { get; init; }

    /// <summary>The tasks in one state.</summary>
    [Description("The tasks in one state: Waiting, Running, Completed, Failed, Interrupted, Expired or Cancelled.")]
    public AgentTaskState? State { get; init; }

    /// <summary>The tasks that changed something, that changed nothing, or that did not end well.</summary>
    [Description("Changed: a command of the task succeeded. ChangedNothing: it ended without one. EndedBadly: it failed, was interrupted or expired.")]
    public AgentTaskEffect? Effect { get; init; }

    /// <summary>The tasks of one key.</summary>
    [Description("The tasks about one thing, by the key the application announced it with.")]
    public string? Key { get; init; }

    /// <summary>The tasks given from this time on.</summary>
    [Description("The tasks given from this time on.")]
    public DateTimeOffset? GivenFrom { get; init; }

    /// <summary>The tasks given before this time.</summary>
    [Description("The tasks given before this time.")]
    public DateTimeOffset? GivenBefore { get; init; }

    /// <inheritdoc />
    [Description("The endCursor of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <inheritdoc />
    [Description("The startCursor of the page after, to read the page before it.")]
    public string? Before { get; init; }

    /// <summary>How many tasks a page holds: 20 unless set, at most <see cref="IndependentAgentsModule.MaxPageSize"/>.</summary>
    [Description("How many tasks a page holds: 20 unless set, at most 100.")]
    public int Size { get; init; } = 20;
}

/// <summary>A page of tasks, newest first.</summary>
public sealed record AgentTaskPage {
    /// <summary>The tasks of the page.</summary>
    public required IReadOnlyList<AgentTaskSummary> Items { get; init; }

    /// <summary>The cursor of the first task: send it as <see cref="ListAgentTasks.Before"/> for the page before.</summary>
    public string? StartCursor { get; init; }

    /// <summary>The cursor of the last task: send it as <see cref="ListAgentTasks.After"/> for the page after.</summary>
    public string? EndCursor { get; init; }

    /// <summary>Whether older tasks follow.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether newer tasks precede.</summary>
    public bool HasPrevious { get; init; }
}

/// <summary>A task as the list shows it: neither what the application said, nor what the agent reports.</summary>
public sealed record AgentTaskSummary {
    /// <summary>The task, whose id is also the id of its trace.</summary>
    public required Guid Id { get; init; }

    /// <summary>The service account of the agent.</summary>
    public required Guid ServiceAccountId { get; init; }

    /// <summary>The agent's name; <see langword="null"/> when its account is gone.</summary>
    public string? AgentName { get; init; }

    /// <summary>What woke it.</summary>
    public required AgentTaskWaker WokenBy { get; init; }

    /// <summary>The names of the occasions that woke it, or that woke the task it repeats.</summary>
    public required IReadOnlyList<string> Occasions { get; init; }

    /// <summary>What it is about.</summary>
    public string? Key { get; init; }

    /// <summary>Where it stands.</summary>
    public required AgentTaskState State { get; init; }

    /// <summary>Whether a command of it succeeded.</summary>
    public required bool ChangedSomething { get; init; }

    /// <summary>When it was given.</summary>
    public required DateTimeOffset GivenAt { get; init; }

    /// <summary>When its first attempt started.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When it ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>The limit it waits for.</summary>
    public AgentTaskLimit? WaitsFor { get; init; }

    /// <summary>Until when it waits for the limit.</summary>
    public DateTimeOffset? WaitsUntil { get; init; }

    /// <summary>The code of the error it ended with.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The tokens of its ended attempts, input and output together.</summary>
    public required long Tokens { get; init; }

    /// <summary>Whether the agent left a report.</summary>
    public required bool HasReport { get; init; }
}

/// <summary>Lists what the independent agents were woken for and what came of it.</summary>
[Operation(IndependentAgentsModule.ListTasks, Transports = IndependentAgentsModule.Transports | OperationTransports.Agent)]
[Description("Lists the tasks of the agents that act for themselves, newest first: what woke each one, where it stands, whether it changed something, and what it used. Without what they report.")]
[ProducesError(IndependentAgentOperationErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class ListAgentTasksHandler(AgentTaskBrowser tasks, IServiceProvider services)
    : IHandler<ListAgentTasks, Result<AgentTaskPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentTaskPage>> HandleAsync(ListAgentTasks query, CancellationToken ct) {
        if (AgentStore.Refuse(services) is { } refused) return refused;

        try {
            return await tasks.ListAsync(query, ct).ConfigureAwait(false);
        }
        catch (MalformedCursorException) {
            return AppError.Validation("The cursor is not one this list answered.", IndependentAgentOperationErrors.MalformedCursor);
        }
    }
}

/// <summary>Reads one task.</summary>
public sealed record GetAgentTask : IQuery {
    /// <summary>The task.</summary>
    [Description("The task's id.")]
    public required Guid Id { get; init; }
}

/// <summary>One task with everything that is kept of it.</summary>
[DeclarePermission("independentAgents.tasks", "readReport")]
public sealed record AgentTaskView {
    /// <summary>The task, as the list shows it.</summary>
    public required AgentTaskSummary Task { get; init; }

    /// <summary>What the application said when it woke the agent, in the order it did.</summary>
    public required IReadOnlyList<AgentTaskTextView> Texts { get; init; }

    /// <summary>How many earlier texts were left out.</summary>
    public required int TextsLeftOut { get; init; }

    /// <summary>The user id of the person who ran the agent or repeated a task.</summary>
    public string? RanBy { get; init; }

    /// <summary>The task it follows from; <see langword="null"/> when it follows from none.</summary>
    public Guid? FollowsFrom { get; init; }

    /// <summary>The attempts that started.</summary>
    public required int Attempts { get; init; }

    /// <summary>The instructions it ran with; <see langword="null"/> before it started.</summary>
    public string? Instructions { get; init; }

    /// <summary>What the agent says it did. A model can be wrong, and can repeat what it read.</summary>
    [VisibleWith(IndependentAgentsModule.ReadReport)]
    public string? Report { get; init; }

    /// <summary>What it ended with instead of completing.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>The model.</summary>
    public string? Model { get; init; }

    /// <summary>The input tokens of its ended attempts.</summary>
    public required long InputTokens { get; init; }

    /// <summary>The output tokens of its ended attempts.</summary>
    public required long OutputTokens { get; init; }

    /// <summary>How many seconds its ended attempts ran.</summary>
    public required double RanSeconds { get; init; }

    /// <summary>The operations it called, in their order, without what they were asked and what they answered.</summary>
    public required IReadOnlyList<AgentTaskCallView> Calls { get; init; }
}

/// <summary>What the application said.</summary>
public sealed record AgentTaskTextView {
    /// <summary>The occasion that brought it.</summary>
    public string? Occasion { get; init; }

    /// <summary>The text.</summary>
    public required string Text { get; init; }

    /// <summary>When.</summary>
    public required DateTimeOffset At { get; init; }
}

/// <summary>What a call of an agent was.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentTaskCallKind>))]
public enum AgentTaskCallKind {
    /// <summary>It read.</summary>
    Query = 0,

    /// <summary>It asked what a command would do, and changed nothing.</summary>
    Preview,

    /// <summary>It changed something, when it succeeded.</summary>
    Command
}

/// <summary>An operation a task called.</summary>
public sealed record AgentTaskCallView {
    /// <summary>The operation.</summary>
    public required string Operation { get; init; }

    /// <summary>Whether it read, asked for a preview or was a command.</summary>
    public required AgentTaskCallKind Kind { get; init; }

    /// <summary>The attempt that called it.</summary>
    public required int Attempt { get; init; }

    /// <summary>When it began.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When it answered; <see langword="null"/> while it runs, and for good when its process went away.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>The code it was refused with or failed with; <see langword="null"/> when it succeeded or did not answer.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Whether it was refused, so that it did not run.</summary>
    public required bool WasRefused { get; init; }
}

/// <summary>Reads one task: what woke it, what it called and how that ended, and its report for those who may read it.</summary>
[Operation(IndependentAgentsModule.GetTask, Transports = IndependentAgentsModule.Transports)]
[Description("Reads one task of an independent agent: what woke it, the instructions it had, the operations it called and how each ended, what it used, and its report when the caller may read reports.")]
[ProducesError(IndependentAgentErrorCodes.TaskNotFound, ErrorKind.NotFound)]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class GetAgentTaskHandler(AgentTaskBrowser tasks, IServiceProvider services)
    : IHandler<GetAgentTask, Result<AgentTaskView>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentTaskView>> HandleAsync(GetAgentTask query, CancellationToken ct) {
        if (AgentStore.Refuse(services) is { } refused) return refused;

        return await tasks.FindAsync(query.Id, ct).ConfigureAwait(false) is { } task ? task : IndependentAgents.NoSuchTask();
    }
}

/// <summary>Cancels a task.</summary>
public sealed record CancelAgentTask : ICommand {
    /// <summary>The task.</summary>
    [Description("The task's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Cancels a task: one that waits ends, and one that runs begins no further operation.</summary>
[Operation(IndependentAgentsModule.CancelTask, Transports = IndependentAgentsModule.Transports)]
[Auditable(Resource = "independentAgents.tasks", RequiresTrail = false)]
[Description("Cancels a task of an independent agent. One that waits ends now, and one that runs begins no further operation once this answered. One that ended stays as it is.")]
[ProducesError(IndependentAgentErrorCodes.TaskNotFound, ErrorKind.NotFound)]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class CancelAgentTaskHandler(IndependentAgents agents, IAuditScope audit) : IHandler<CancelAgentTask> {
    /// <inheritdoc />
    public async ValueTask<Result> HandleAsync(CancelAgentTask command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        return await agents.CancelTaskAsync(command.Id, ct).ConfigureAwait(false);
    }
}

/// <summary>Repeats a task.</summary>
public sealed record RepeatAgentTask : ICommand {
    /// <summary>The task to repeat, which has ended.</summary>
    [Description("The id of the task to repeat, which has ended.")]
    public required Guid Id { get; init; }
}

/// <summary>Gives the agent of a task that ended a new one with the same texts and key, and the instructions in force now.</summary>
[Operation(IndependentAgentsModule.RepeatTask, Transports = IndependentAgentsModule.Transports)]
[Auditable(Resource = "independentAgents.tasks", RequiresTrail = false)]
[Description("Gives the agent a new task with what woke the one named, which has ended, and with the instructions in force now. What the first one did stays done. The new task counts for the limits.")]
[ProducesError(IndependentAgentErrorCodes.TaskNotFound, ErrorKind.NotFound)]
[ProducesError(IndependentAgentErrorCodes.TaskNotEnded, ErrorKind.BusinessRule)]
[ProducesError(IndependentAgentErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(IndependentAgentErrorCodes.Off, ErrorKind.BusinessRule)]
[ProducesError(IndependentAgentErrorCodes.CausedByItself, ErrorKind.BusinessRule)]
[ProducesError(IndependentAgentErrorCodes.StoreRequired, ErrorKind.Forbidden)]
internal sealed class RepeatAgentTaskHandler(IndependentAgents agents, IAuditScope audit)
    : IHandler<RepeatAgentTask, Result<GivenAgentTask>> {
    /// <inheritdoc />
    public async ValueTask<Result<GivenAgentTask>> HandleAsync(RepeatAgentTask command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        var given = await agents.RepeatTaskAsync(command.Id, ct).ConfigureAwait(false);
        return given.IsSuccess ? new GivenAgentTask { TaskId = given.Value } : given.Error!;
    }
}
