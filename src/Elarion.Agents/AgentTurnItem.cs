using System.Text.Json;

namespace Elarion.Agents;

/// <summary>
/// One item of a turn, as a runtime adapter emits it (ADR-0211): text as it arrives, the tool calls, the interrupts
/// they wait on, usage, and exactly one end item, <see cref="AgentTurnEnded"/> or <see cref="AgentTurnFailed"/>.
/// </summary>
/// <remarks>
/// The items are the seam between a runtime adapter and <c>Elarion.Agents</c>, not a wire: a run turns them into AG-UI
/// events at the edge, and they carry no JSON type discriminator, so they cannot be serialized as a protocol of their
/// own by accident.
/// </remarks>
public abstract record AgentTurnItem {
    /// <summary>Whether the item ends the turn.</summary>
    public virtual bool EndsTurn => false;
}

/// <summary>
/// The tool calls of one model message, before they run: a run that waits for the user ends only once each of them
/// is finished or waits for the user (FR-022).
/// </summary>
public sealed record AgentToolCallsRequested : AgentTurnItem {
    /// <summary>The tool calls' ids, as the runtime gave them.</summary>
    public required IReadOnlyList<string> ToolCallIds { get; init; }
}

/// <summary>
/// The turn waits for the user (ADR-0211): an approval, a decision or a question. The run ends with it as an AG-UI
/// interrupt, and the next run's resume answers it.
/// </summary>
public abstract record AgentInterruptOpened : AgentTurnItem {
    /// <summary>The interrupt's id, which the resume names.</summary>
    public required string InterruptId { get; init; }

    /// <summary>The tool call the interrupt belongs to, or <see langword="null"/> when the runtime does not say.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>When the interrupt expires; the turn is cancelled then if nobody answered.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>A piece of the model's text.</summary>
public sealed record AgentTextDelta : AgentTurnItem {
    /// <summary>The message the text belongs to.</summary>
    public required string MessageId { get; init; }

    /// <summary>The text.</summary>
    public required string Text { get; init; }
}

/// <summary>The model called a tool.</summary>
public sealed record AgentToolCallStarted : AgentTurnItem {
    /// <summary>The tool call's id.</summary>
    public required string ToolCallId { get; init; }

    /// <summary>The tool's name, as the model called it.</summary>
    public required string Tool { get; init; }

    /// <summary>The application's operation, or <see langword="null"/> for a remote MCP server's tool.</summary>
    public string? Operation { get; init; }

    /// <summary>The model's arguments.</summary>
    public JsonElement? Arguments { get; init; }
}

/// <summary>A tool call waits for the user's approval; its interrupt id is the tool call's id.</summary>
public sealed record AgentApprovalRequested : AgentInterruptOpened {
    /// <summary>The tool's name.</summary>
    public required string Tool { get; init; }

    /// <summary>The application's operation, or <see langword="null"/> for a remote MCP server's tool.</summary>
    public string? Operation { get; init; }

    /// <summary>The model's arguments.</summary>
    public JsonElement? Arguments { get; init; }

    /// <summary>The preview's outcome, for a previewable command; what an approval commits.</summary>
    public JsonElement? Preview { get; init; }
}

/// <summary>
/// An operation the agent called needs a decision only the person may make (<c>[RequiresDecision]</c>): the tool call
/// waits for the user's choice among the declared options, and the model never sees them.
/// </summary>
public sealed record AgentDecisionRequired : AgentInterruptOpened {
    /// <summary>The operation.</summary>
    public required string Operation { get; init; }

    /// <summary>The decision's error code.</summary>
    public required string Code { get; init; }

    /// <summary>The error's message.</summary>
    public required string Message { get; init; }

    /// <summary>The model's arguments, which the person's decision completes.</summary>
    public JsonElement? Arguments { get; init; }

    /// <summary>The error's data: what the handler tells the person about the decision.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>The declared options' wire names (<c>confirm</c> for a confirmation).</summary>
    public required IReadOnlyList<string> Options { get; init; }

    /// <summary>Whether each item is decided on its own; the answer then names the item.</summary>
    public bool PerItem { get; init; }
}

/// <summary>
/// The model asks the user a question (the runtime's <c>ask_user</c>, or a remote MCP server's elicitation); the
/// answer is an object the <see cref="ResponseSchema"/> describes.
/// </summary>
public sealed record AgentQuestionAsked : AgentInterruptOpened {
    /// <summary>The question.</summary>
    public required string Message { get; init; }

    /// <summary>A JSON Schema object the answer conforms to, in the runtime's form vocabulary.</summary>
    public required JsonElement ResponseSchema { get; init; }
}

/// <summary>A tool call ended.</summary>
public sealed record AgentToolCallFinished : AgentTurnItem {
    /// <summary>The tool call's id.</summary>
    public required string ToolCallId { get; init; }

    /// <summary>Whether it succeeded.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>The error's code, when it failed (<c>approval.declined</c> when the user declined it).</summary>
    public string? ErrorCode { get; init; }

    /// <summary>What the model received as the call's result.</summary>
    public string? Content { get; init; }
}

/// <summary>Tokens one model request used.</summary>
public sealed record AgentUsage : AgentTurnItem {
    /// <summary>The model that answered.</summary>
    public required string Model { get; init; }

    /// <summary>Input tokens.</summary>
    public required long InputTokens { get; init; }

    /// <summary>Output tokens.</summary>
    public required long OutputTokens { get; init; }

    /// <summary>Input tokens read from the endpoint's cache, when it says.</summary>
    public long? CacheReadTokens { get; init; }

    /// <summary>Input tokens written to the endpoint's cache, when it says.</summary>
    public long? CacheWriteTokens { get; init; }
}

/// <summary>The turn ended normally.</summary>
public sealed record AgentTurnEnded : AgentTurnItem {
    /// <summary>The last message's id, when there was one.</summary>
    public string? MessageId { get; init; }

    /// <summary>The last message's text.</summary>
    public required string Text { get; init; }

    /// <inheritdoc />
    public override bool EndsTurn => true;
}

/// <summary>The turn failed; the session may continue with the next turn.</summary>
public sealed record AgentTurnFailed : AgentTurnItem {
    /// <summary>A stable code: <c>agent.runtime_lost</c>, <c>agent.model_error</c>, <c>agent.failed</c>.</summary>
    public required string Code { get; init; }

    /// <summary>A message for the user.</summary>
    public required string Message { get; init; }

    /// <inheritdoc />
    public override bool EndsTurn => true;
}
