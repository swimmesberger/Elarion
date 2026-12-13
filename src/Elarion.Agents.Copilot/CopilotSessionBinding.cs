using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Elarion.Agents.Copilot;

/// <summary>
/// What ties one runtime session to Elarion (ADR-0207): the turn that is open on it, through which its tools run and
/// its events become turn items, and its permission requests (a remote MCP server's tool calls) go to Elarion's
/// approvals. The runtime session outlives a turn and is bound to the next one; a session's tools never act for a turn
/// that is not open.
/// </summary>
internal sealed class CopilotSessionBinding {
    private readonly ConcurrentDictionary<string, byte> _mcpCalls = new(StringComparer.Ordinal);
    private AgentTurn? _current;
    private CancellationToken _turnCancellation;
    private TaskCompletionSource _idle = Completed();
    private string? _lastText;
    private string? _lastMessageId;

    public AgentTurn? Current => Volatile.Read(ref _current);

    /// <summary>Completes when the runtime reports the session idle (or failed) after the open turn's message.</summary>
    public Task Idle => Volatile.Read(ref _idle).Task;

    public void Begin(AgentTurn turn, CancellationToken ct) {
        _lastText = null;
        _lastMessageId = null;
        _mcpCalls.Clear();
        _turnCancellation = ct;
        Volatile.Write(ref _idle, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Volatile.Write(ref _current, turn);
    }

    public void End() {
        Volatile.Write(ref _current, null);
    }

    /// <summary>Fails the open turn: the runtime went away or refused it.</summary>
    public void Fail(string code, string message) {
        Current?.Emit(new AgentTurnFailed { Code = code, Message = message });
        Volatile.Read(ref _idle).TrySetResult();
    }

    public void OnEvent(SessionEvent evt) {
        var turn = Current;
        switch (evt) {
            case AssistantMessageDeltaEvent { Data: { DeltaContent: { Length: > 0 } delta } data }:
                turn?.Emit(new AgentTextDelta { MessageId = data.MessageId ?? "", Text = delta });
                break;
            case AssistantMessageEvent { Data: { } message }:
                if (message.Content is { Length: > 0 } content) {
                    _lastText = content;
                    _lastMessageId = message.MessageId;
                }

                break;
            case AssistantUsageEvent { Data: { } usage }:
                turn?.Emit(new AgentUsage {
                    Model = usage.Model ?? "", InputTokens = usage.InputTokens ?? 0, OutputTokens = usage.OutputTokens ?? 0,
                    CacheReadTokens = usage.CacheReadTokens, CacheWriteTokens = usage.CacheWriteTokens
                });
                break;
            case ToolExecutionStartEvent { Data: { McpServerName: { } server } start }:
                // An operation tool reports its own start and end through Elarion; a remote MCP server's tool is seen here.
                _mcpCalls[start.ToolCallId] = 0;
                turn?.Emit(new AgentToolCallStarted {
                    ToolCallId = start.ToolCallId, Tool = $"{server}/{start.McpToolName ?? start.ToolName}",
                    Arguments = start.Arguments is JsonElement arguments ? arguments.Clone() : null
                });
                break;
            case ToolExecutionCompleteEvent { Data: { } complete } when _mcpCalls.TryRemove(complete.ToolCallId, out _):
                turn?.Emit(new AgentToolCallFinished {
                    ToolCallId = complete.ToolCallId, Succeeded = complete.Success,
                    ErrorCode = complete.Success ? null : "mcp.failed"
                });
                break;
            case SessionIdleEvent:
                turn?.Emit(new AgentTurnEnded { MessageId = _lastMessageId, Text = _lastText ?? "" });
                Volatile.Read(ref _idle).TrySetResult();
                break;
            case SessionErrorEvent { Data: var error }:
                turn?.Emit(new AgentTurnFailed {
                    Code = "agent.model_error", Message = error?.Message ?? "The model endpoint failed the turn."
                });
                Volatile.Read(ref _idle).TrySetResult();
                break;
        }
    }

    public async Task<PermissionDecision> OnPermissionAsync(PermissionRequest request, PermissionInvocation invocation) {
        switch (request) {
            case PermissionRequestMcp mcp when Current is { } turn:
                try {
                    var answer = await turn.ApproveMcpCallAsync(mcp.ServerName ?? "", mcp.ToolName ?? "",
                        mcp.Args ?? default, mcp.ToolCallId ?? invocation.RequestId ?? "", _turnCancellation).ConfigureAwait(false);
                    return answer.Outcome switch {
                        AgentApprovalOutcome.Approved => PermissionDecision.ApproveOnce(),
                        AgentApprovalOutcome.Declined => PermissionDecision.Reject(answer.Reason is { Length: > 0 } reason
                            ? $"The user declined this call; nothing ran. Their reason: {reason}"
                            : "The user declined this call; nothing ran."),
                        _ => PermissionDecision.UserNotAvailable()
                    };
                }
                catch (OperationCanceledException) {
                    return PermissionDecision.Reject("The turn was stopped; nothing ran.");
                }
            case PermissionRequestCustomTool:
                // The operation tools skip the runtime's permission step: Elarion asks before it runs them.
                return PermissionDecision.ApproveOnce();
            default:
                // The runtime's own tools (shell, files, URLs) are not offered; anything that still asks is refused.
                return PermissionDecision.Reject("This application does not allow that.");
        }
    }

    private static TaskCompletionSource Completed() {
        var completed = new TaskCompletionSource();
        completed.SetResult();
        return completed;
    }
}
