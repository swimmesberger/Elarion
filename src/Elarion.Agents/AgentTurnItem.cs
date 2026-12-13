using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.Agents;

/// <summary>
/// One item of a streamed turn (ADR-0207): text as it arrives, the tool calls and their approvals, usage, and exactly
/// one end item, <see cref="AgentTurnEnded"/> or <see cref="AgentTurnFailed"/>. On the wire each item carries a
/// <c>type</c> member that names its case.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AgentTextDelta), "text")]
[JsonDerivedType(typeof(AgentToolCallStarted), "toolCallStarted")]
[JsonDerivedType(typeof(AgentApprovalRequested), "approvalRequested")]
[JsonDerivedType(typeof(AgentDecisionRequired), "decisionRequired")]
[JsonDerivedType(typeof(AgentToolCallFinished), "toolCallFinished")]
[JsonDerivedType(typeof(AgentUsage), "usage")]
[JsonDerivedType(typeof(AgentTurnEnded), "ended")]
[JsonDerivedType(typeof(AgentTurnFailed), "failed")]
public abstract record AgentTurnItem {
    /// <summary>Whether the item ends the turn.</summary>
    [JsonIgnore]
    public virtual bool EndsTurn => false;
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

/// <summary>
/// A tool call waits for the user's approval; answer it with <c>agents.approvals.answer</c> and the
/// <see cref="ToolCallId"/>.
/// </summary>
public sealed record AgentApprovalRequested : AgentTurnItem {
    /// <summary>The tool call's id, which is the approval's id.</summary>
    public required string ToolCallId { get; init; }

    /// <summary>The tool's name.</summary>
    public required string Tool { get; init; }

    /// <summary>The application's operation, or <see langword="null"/> for a remote MCP server's tool.</summary>
    public string? Operation { get; init; }

    /// <summary>The model's arguments.</summary>
    public JsonElement? Arguments { get; init; }

    /// <summary>The preview's outcome, for a previewable command; what an approval commits.</summary>
    public JsonElement? Preview { get; init; }

    /// <summary>When the approval answers that no one is available.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// An operation the agent called needs a decision only the person may make (<c>[RequiresDecision]</c>); the model was
/// told to leave it to them.
/// </summary>
public sealed record AgentDecisionRequired : AgentTurnItem {
    /// <summary>The tool call's id.</summary>
    public required string ToolCallId { get; init; }

    /// <summary>The operation.</summary>
    public required string Operation { get; init; }

    /// <summary>The decision's error code.</summary>
    public required string Code { get; init; }

    /// <summary>The error's message.</summary>
    public required string Message { get; init; }

    /// <summary>The model's arguments, which the person's decision completes.</summary>
    public JsonElement? Arguments { get; init; }

    /// <summary>The error's data, the options among them.</summary>
    public JsonElement? Data { get; init; }
}

/// <summary>A tool call ended.</summary>
public sealed record AgentToolCallFinished : AgentTurnItem {
    /// <summary>The tool call's id.</summary>
    public required string ToolCallId { get; init; }

    /// <summary>Whether it succeeded.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>The error's code, when it failed (<c>approval.declined</c> when the user declined it).</summary>
    public string? ErrorCode { get; init; }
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
