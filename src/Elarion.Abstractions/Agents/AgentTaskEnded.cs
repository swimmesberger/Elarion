using System.Text.Json.Serialization;
using Elarion.Abstractions.Messaging;

namespace Elarion.Abstractions.Agents;

/// <summary>Where a task of an independent agent stands (ADR-0328).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentTaskState>))]
public enum AgentTaskState {
    /// <summary>It has not started, or not again after an attempt that failed.</summary>
    Waiting = 0,

    /// <summary>An attempt of it runs, or the next one is due.</summary>
    Running,

    /// <summary>The agent came to its end. Whether it changed something is in the operations it called.</summary>
    Completed,

    /// <summary>It failed: after its last attempt, or after a command began.</summary>
    Failed,

    /// <summary>Its process went away after a command began, so nobody knows how far that came.</summary>
    Interrupted,

    /// <summary>It waited too long to start.</summary>
    Expired,

    /// <summary>A person, a turned-off agent, an account that cannot act or the configuration stopped it.</summary>
    Cancelled
}

/// <summary>
/// A task of an independent agent ended (ADR-0328). Consume it to tell somebody, for example the person responsible for an
/// agent whose task failed.
/// </summary>
public sealed record AgentTaskEnded : IIntegrationEvent {
    /// <summary>The service account of the agent.</summary>
    public required Guid ServiceAccountId { get; init; }

    /// <summary>The task.</summary>
    public required Guid TaskId { get; init; }

    /// <summary>How it ended.</summary>
    public required AgentTaskState State { get; init; }

    /// <summary>The code of the error it ended with, or <see langword="null"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The user id of whoever turned the agent on last, or <see langword="null"/> when code did.</summary>
    public string? ResponsibleUserId { get; init; }
}
