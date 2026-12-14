using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;

namespace Elarion.Agents;

/// <summary>What happens before an agent's tool call runs (ADR-0207 decision 8).</summary>
public enum AgentApprovalMode {
    /// <summary>The call runs without asking.</summary>
    RunWithoutAsking,

    /// <summary>The user is asked; the call runs only when they approve.</summary>
    Ask,

    /// <summary>
    /// A previewable command runs as a preview first; the user is asked with the preview's outcome, and an approved
    /// call commits with the preview's fingerprint. For an operation that is not previewable it is <see cref="Ask"/>.
    /// </summary>
    PreviewFirst
}

/// <summary>A tool call an approval policy decides on.</summary>
public sealed record AgentApprovalRequest {
    /// <summary>The agent that makes the call.</summary>
    public required AgentDefinition Agent { get; init; }

    /// <summary>The signed-in user the call runs as.</summary>
    public required ClaimsPrincipal User { get; init; }

    /// <summary>The tool's name, as the model called it.</summary>
    public required string ToolName { get; init; }

    /// <summary>The model's arguments.</summary>
    public required JsonElement Arguments { get; init; }

    /// <summary>The application's operation, or <see langword="null"/> for a remote MCP server's tool.</summary>
    public AgentTool? Tool { get; init; }

    /// <summary>The remote MCP server, or <see langword="null"/> for an application's operation.</summary>
    public string? McpServer { get; init; }
}

/// <summary>
/// Decides whether an agent's tool call asks the user first (ADR-0207 decision 8). Replace it by registering another
/// implementation; the default is <see cref="DefaultAgentApprovalPolicy"/>.
/// </summary>
public interface IAgentApprovalPolicy {
    /// <summary>Decides on one call.</summary>
    /// <param name="request">The call.</param>
    /// <returns>Whether it runs without asking, asks, or previews first.</returns>
    AgentApprovalMode Decide(AgentApprovalRequest request);
}

/// <summary>
/// The default approval policy: a query runs without asking, a previewable command previews first, any other command
/// asks; a remote MCP server's tool asks unless its server is configured not to.
/// </summary>
public sealed class DefaultAgentApprovalPolicy(AgentsOptions options) : IAgentApprovalPolicy {
    /// <inheritdoc />
    public AgentApprovalMode Decide(AgentApprovalRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Tool is null)
            return request.McpServer is { } server && options.McpServers.TryGetValue(server, out var mcp) &&
                   !mcp.AskBeforeCalls
                ? AgentApprovalMode.RunWithoutAsking
                : AgentApprovalMode.Ask;

        if (request.Tool.IsQuery)
            return AgentApprovalMode.RunWithoutAsking;

        return request.Tool.IsPreviewable ? AgentApprovalMode.PreviewFirst : AgentApprovalMode.Ask;
    }
}

/// <summary>How an approval ended.</summary>
public enum AgentApprovalOutcome {
    /// <summary>The user approved the call.</summary>
    Approved,

    /// <summary>The user declined the call, or dismissed the approval.</summary>
    Declined,

    /// <summary>
    /// The call writes and the session is read-only (ADR-0212), before or after the user was asked: nothing runs.
    /// </summary>
    NoWriteAccess
}

/// <summary>The answer to an approval, with the user's reason when they gave one.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Reason">The user's reason for a decline, or <see langword="null"/>.</param>
public readonly record struct AgentApprovalAnswer(AgentApprovalOutcome Outcome, string? Reason = null);

/// <summary>One entry of a resume, checked against its interrupt: resolved with a payload, or cancelled.</summary>
/// <param name="Resolved">Whether the user answered; <see langword="false"/> when they cancelled the interrupt.</param>
/// <param name="Payload">The answer, a JSON object, when resolved.</param>
public readonly record struct AgentResumeAnswer(bool Resolved, JsonElement? Payload);

/// <summary>
/// The interrupts a turn waits on, per session and interrupt id (ADR-0211): approvals, decisions and questions. An
/// interrupt ends when a resume answers it or when its turn is cancelled (aborted, expired, or the host stops); the
/// wait then throws and nothing acts on it.
/// </summary>
/// <remarks>
/// The interrupts live in the node that runs the turn: a resume must reach that node. Expiry is not the broker's: the
/// parked turn's owner, <see cref="AgentRuns"/>, cancels the turn at the deadline.
/// </remarks>
public sealed class AgentInterruptBroker {
    private readonly ConcurrentDictionary<(string Session, string Interrupt), TaskCompletionSource<AgentResumeAnswer>>
        _pending = new();

    /// <summary>Waits for the answer to one interrupt.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="interruptId">The interrupt's id.</param>
    /// <param name="ct">Cancelled when the turn is cancelled; the interrupt is then dropped.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="OperationCanceledException">The turn was cancelled.</exception>
    public async Task<AgentResumeAnswer> WaitAsync(string sessionId, string interruptId, CancellationToken ct) {
        var pending = new TaskCompletionSource<AgentResumeAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = (sessionId, interruptId);
        if (!_pending.TryAdd(key, pending))
            throw new InvalidOperationException($"Interrupt '{interruptId}' is already open.");

        try {
            return await pending.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally {
            _pending.TryRemove(new KeyValuePair<(string, string), TaskCompletionSource<AgentResumeAnswer>>(key, pending));
        }
    }

    /// <summary>Answers an open interrupt; <see langword="false"/> when none is open under that id.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="interruptId">The interrupt.</param>
    /// <param name="answer">The answer.</param>
    public bool TryAnswer(string sessionId, string interruptId, AgentResumeAnswer answer) {
        return _pending.TryGetValue((sessionId, interruptId), out var pending) && pending.TrySetResult(answer);
    }

    /// <summary>Whether an interrupt is open under that id.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="interruptId">The interrupt.</param>
    public bool IsOpen(string sessionId, string interruptId) {
        return _pending.ContainsKey((sessionId, interruptId));
    }
}
