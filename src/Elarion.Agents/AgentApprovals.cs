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

/// <summary>How a pending approval ended.</summary>
public enum AgentApprovalOutcome {
    /// <summary>The user approved the call.</summary>
    Approved,

    /// <summary>The user declined the call.</summary>
    Declined,

    /// <summary>Nobody answered before the approval timed out.</summary>
    Unavailable
}

/// <summary>The answer to a pending approval, with the user's reason when they gave one.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Reason">The user's reason for a decline, or <see langword="null"/>.</param>
public readonly record struct AgentApprovalAnswer(AgentApprovalOutcome Outcome, string? Reason = null);

/// <summary>
/// The approvals that wait for an answer, per session and tool call (ADR-0207 decision 8). An approval ends when it is
/// answered, when its turn is aborted (the wait is cancelled and the approval dropped), or when its timeout passes.
/// </summary>
/// <remarks>
/// Pending approvals live in the node that runs the turn: the answer must reach that node, which it does because the
/// turn's stream is open there. A node that does not run the turn answers not-found.
/// </remarks>
public sealed class AgentApprovalBroker(TimeProvider time) {
    private readonly ConcurrentDictionary<(string Session, string ToolCall), TaskCompletionSource<AgentApprovalAnswer>>
        _pending = new();

    /// <summary>Waits for the answer to one tool call's approval.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="toolCallId">The tool call, which is the approval's id.</param>
    /// <param name="timeout">How long to wait before answering <see cref="AgentApprovalOutcome.Unavailable"/>.</param>
    /// <param name="ct">Cancelled when the turn is aborted; the approval is then dropped.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="OperationCanceledException">The turn was aborted.</exception>
    public async Task<AgentApprovalAnswer> WaitAsync(string sessionId, string toolCallId, TimeSpan timeout,
        CancellationToken ct) {
        var pending = new TaskCompletionSource<AgentApprovalAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = (sessionId, toolCallId);
        if (!_pending.TryAdd(key, pending))
            throw new InvalidOperationException($"Tool call '{toolCallId}' already waits for an approval.");

        try {
            using var timeoutSource = new CancellationTokenSource(timeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutSource.Token);
            try {
                return await pending.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutSource.IsCancellationRequested) {
                return new AgentApprovalAnswer(AgentApprovalOutcome.Unavailable);
            }
        }
        finally {
            _pending.TryRemove(new KeyValuePair<(string, string), TaskCompletionSource<AgentApprovalAnswer>>(key, pending));
        }
    }

    /// <summary>Answers a pending approval; <see langword="false"/> when none waits under that id.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="toolCallId">The tool call.</param>
    /// <param name="answer">The answer.</param>
    public bool TryAnswer(string sessionId, string toolCallId, AgentApprovalAnswer answer) {
        return _pending.TryGetValue((sessionId, toolCallId), out var pending) && pending.TrySetResult(answer);
    }

    /// <summary>Whether an approval waits under that id.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="toolCallId">The tool call.</param>
    public bool IsPending(string sessionId, string toolCallId) {
        return _pending.ContainsKey((sessionId, toolCallId));
    }
}
