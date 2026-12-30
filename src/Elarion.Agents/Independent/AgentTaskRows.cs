using Elarion.Abstractions.Agents;
using Elarion.Sql;

// The muted occasions are a text[] column, a type only PostgreSQL has.
[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]

namespace Elarion.Agents.Independent;

/// <summary>An agent of the store as <c>elarion_independent_agents</c> keeps it: the purpose of a service account.</summary>
[SqlRecord("elarion_independent_agents")]
internal sealed partial record IndependentAgentRow {
    /// <summary>The service account, which is the agent's only id (ADR-0328).</summary>
    [SqlKey]
    public required Guid ServiceAccountId { get; init; }

    /// <summary>Whether somebody turned it on.</summary>
    public required bool IsOn { get; init; }

    /// <summary>Who turned it on last.</summary>
    public string? ResponsibleUserId { get; init; }

    /// <summary>Since when it is on.</summary>
    public DateTimeOffset? OnSince { get; init; }

    /// <summary>Its instructions; empty until somebody writes them.</summary>
    public required string Instructions { get; init; }

    /// <summary>The names of the occasions it does not hear, also of ones this version does not declare (FR-045).</summary>
    public required string[] MutedOccasions { get; init; }

    /// <summary>The cron expression of its schedule.</summary>
    public string? Cron { get; init; }

    /// <summary>The time zone of its schedule.</summary>
    public string? TimeZone { get; init; }

    /// <summary>The next time its schedule comes; <see langword="null"/> while it is off or has none.</summary>
    public DateTimeOffset? NextAt { get; init; }

    /// <summary>How often it was turned off: a task given before the last time ends without running (FR-044).</summary>
    public required long TimesTurnedOff { get; init; }

    /// <summary>Counts the changes of the purpose, from 1 (FR-040).</summary>
    public required long Version { get; init; }

    /// <summary>The columns, for a <c>SELECT</c> or a <c>RETURNING</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(IndependentAgentRowSqlMapper.Columns.All);

    /// <summary>Its schedule.</summary>
    [SqlIgnore]
    public AgentSchedule? Schedule => Cron is null || TimeZone is null ? null : new AgentSchedule(Cron, TimeZone);
}

/// <summary>The id of a task an announcement wrote to.</summary>
[SqlRecord("elarion_agent_tasks")]
internal sealed partial record AgentTaskId {
    /// <summary>The task.</summary>
    [SqlKey]
    public required Guid Id { get; init; }
}

/// <summary>One text of a task, an element of <c>elarion_agent_tasks.texts</c>.</summary>
/// <param name="Occasion">The occasion that brought it, or <see langword="null"/>.</param>
/// <param name="Text">What the application said.</param>
/// <param name="At">When.</param>
internal sealed record AgentTaskText(string? Occasion, string Text, DateTimeOffset At);

/// <summary>What woke a task, as <c>elarion_agent_tasks.woken_by</c> keeps it.</summary>
internal static class AgentWokenBy {
    /// <summary>One or several occasions.</summary>
    public const string Occasion = "occasion";

    /// <summary>The agent's schedule.</summary>
    public const string Schedule = "schedule";

    /// <summary>A person, who ran the agent once or repeated a task.</summary>
    public const string Person = "person";
}

/// <summary>The states of a task as <c>elarion_agent_tasks.state</c> keeps them.</summary>
internal static class AgentTaskStates {
    public const string Waiting = "waiting";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Interrupted = "interrupted";
    public const string Expired = "expired";
    public const string Cancelled = "cancelled";

    /// <summary>The state as the column keeps it.</summary>
    public static string Of(AgentTaskState state) {
        return state switch {
            AgentTaskState.Waiting => Waiting,
            AgentTaskState.Running => Running,
            AgentTaskState.Completed => Completed,
            AgentTaskState.Failed => Failed,
            AgentTaskState.Interrupted => Interrupted,
            AgentTaskState.Expired => Expired,
            _ => Cancelled
        };
    }

    /// <summary>The state callers see.</summary>
    public static AgentTaskState Of(string state) {
        return state switch {
            Waiting => AgentTaskState.Waiting,
            Running => AgentTaskState.Running,
            Completed => AgentTaskState.Completed,
            Failed => AgentTaskState.Failed,
            Interrupted => AgentTaskState.Interrupted,
            Expired => AgentTaskState.Expired,
            Cancelled => AgentTaskState.Cancelled,
            _ => throw new InvalidOperationException($"'{state}' is no state of an agent's task.")
        };
    }
}

/// <summary>A task as <c>elarion_agent_tasks</c> keeps it, without what the end of an attempt writes.</summary>
[SqlRecord("elarion_agent_tasks")]
internal sealed partial record AgentTaskRow {
    /// <summary>The task.</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The agent.</summary>
    public required Guid ServiceAccountId { get; init; }

    /// <summary>One of <see cref="AgentWokenBy"/>.</summary>
    public required string WokenBy { get; init; }

    /// <summary>What it is about, or <see langword="null"/>.</summary>
    public string? TaskKey { get; init; }

    /// <summary>The texts, read by <see cref="AgentTaskTexts"/>.</summary>
    public required string Texts { get; init; }

    /// <summary>How many earlier texts were left out.</summary>
    public required int TextsLeftOut { get; init; }

    /// <summary>How often the agent had been turned off when the task was given.</summary>
    public required long TimesTurnedOff { get; init; }

    /// <summary>One of <see cref="AgentTaskStates"/>.</summary>
    public required string State { get; init; }

    /// <summary>The attempt that runs or ran last, from 1; 0 before the first.</summary>
    public required int Attempt { get; init; }

    /// <summary>Whether somebody asked it to stop.</summary>
    public required bool StopAsked { get; init; }

    /// <summary>When its first text came.</summary>
    public required DateTimeOffset GivenAt { get; init; }

    /// <summary>The conversation of its last attempt, until that is deleted.</summary>
    public string? SessionId { get; init; }

    /// <summary>The input tokens of the attempts that ended.</summary>
    public required long InputTokens { get; init; }

    /// <summary>The output tokens of the attempts that ended.</summary>
    public required long OutputTokens { get; init; }

    /// <summary>How long the attempts that ended ran, in milliseconds.</summary>
    public required long RanMs { get; init; }

    /// <summary>Whether it has not ended.</summary>
    public bool IsOpen => State is AgentTaskStates.Waiting or AgentTaskStates.Running;

    /// <summary>The columns, for a <c>SELECT</c> or a <c>RETURNING</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(AgentTaskRowSqlMapper.Columns.All);
}

/// <summary>The task the current work follows from, as an announcement reads it.</summary>
[SqlRecord("elarion_agent_tasks")]
internal sealed partial record AgentTaskCause {
    /// <summary>Its id.</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The agents that do not hear what follows from it: its own, and those whose tasks it follows from.</summary>
    public required Guid[] Chain { get; init; }

    /// <summary>The columns, for a <c>SELECT</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(AgentTaskCauseSqlMapper.Columns.All);
}
