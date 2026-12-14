using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using UIElicitationResponseAction = Microsoft.Copilot.Rpc.UIElicitationResponseAction;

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

                // The message's tool calls, before they run: a run waiting for the user ends once each of them is
                // finished or waits (FR-022), a signal, not a timing window.
                if (message.ToolRequests is { Length: > 0 } requests)
                    turn?.Emit(new AgentToolCallsRequested {
                        ToolCallIds = requests.Select(static request => request.ToolCallId).ToArray()
                    });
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
                    ErrorCode = complete.Success ? null : "mcp.failed",
                    // What the model received: the server's result, or the runtime's error.
                    Content = complete.Result?.Content ?? complete.Error?.Message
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
                    // The runtime reports the tool's readOnlyHint, which a read-only session goes by (ADR-0212).
                    var answer = await turn.ApproveMcpCallAsync(mcp.ServerName ?? "", mcp.ToolName ?? "",
                        mcp.Args ?? default, mcp.ToolCallId ?? invocation.RequestId ?? "", mcp.ReadOnly,
                        _turnCancellation).ConfigureAwait(false);
                    return answer.Outcome switch {
                        AgentApprovalOutcome.Approved => PermissionDecision.ApproveOnce(),
                        AgentApprovalOutcome.NoWriteAccess => PermissionDecision.Reject(answer.Reason),
                        AgentApprovalOutcome.Declined => PermissionDecision.Reject(answer.Reason is { Length: > 0 } reason
                            ? $"The user declined this call; nothing ran. Their reason: {reason}"
                            : "The user declined this call; nothing ran."),
                        _ => PermissionDecision.Reject("The user declined this call; nothing ran.")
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

    // ask_user's question with choices (ADR-0211): an input_required interrupt whose answer is one string, one of the
    // choices unless free text is allowed.
    public async Task<UserInputResponse> OnUserInputAsync(UserInputRequest request, UserInputInvocation invocation) {
        if (Current is not { } turn)
            return new UserInputResponse { Answer = "", WasFreeform = true };

        var answer = new JsonObject { ["type"] = "string" };
        if (request.Choices is { Count: > 0 } choices)
            answer[request.AllowFreeform is false ? "enum" : "examples"] =
                new JsonArray([.. choices.Select(static choice => (JsonNode)choice)]);
        var schema = new JsonObject {
            ["type"] = "object", ["properties"] = new JsonObject { ["answer"] = answer },
            ["required"] = new JsonArray("answer")
        };
        var resume = await turn.AskAsync(request.RequestId ?? Guid.CreateVersion7().ToString("N"),
            request.Question ?? "", Element(schema), null, _turnCancellation).ConfigureAwait(false);
        var text = resume is { Resolved: true, Payload: { } payload } && payload.TryGetProperty("answer", out var value) &&
                   value.ValueKind is JsonValueKind.String
            ? value.GetString()!
            : "";
        return new UserInputResponse {
            Answer = text, WasFreeform = request.Choices is not { Count: > 0 } || !request.Choices.Contains(text)
        };
    }

    // ask_user's form variant and a remote MCP server's elicitation: the runtime's form schema is the interrupt's
    // response schema as it is, in the runtime's vocabulary (ADR-0211). An agent without questions declines.
    public async Task<ElicitationResult> OnElicitationAsync(ElicitationContext context) {
        if (Current is not { } turn || !turn.Agent.AsksQuestions || context.RequestedSchema is null)
            return new ElicitationResult { Action = UIElicitationResponseAction.Decline };

        var schema = JsonSerializer.SerializeToElement(context.RequestedSchema, CopilotBindingJson.Default.ElicitationSchema);
        var resume = await turn.AskAsync(context.RequestId ?? Guid.CreateVersion7().ToString("N"), context.Message ?? "",
            schema, null, _turnCancellation).ConfigureAwait(false);
        if (resume is not { Resolved: true, Payload: { } payload })
            return new ElicitationResult { Action = UIElicitationResponseAction.Cancel };

        var content = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in payload.EnumerateObject())
            content[property.Name] = property.Value.Clone();
        return new ElicitationResult { Action = UIElicitationResponseAction.Accept, Content = content };
    }

    private static JsonElement Element(JsonObject node) {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private static TaskCompletionSource Completed() {
        var completed = new TaskCompletionSource();
        completed.SetResult();
        return completed;
    }
}

[JsonSerializable(typeof(ElicitationSchema))]
internal sealed partial class CopilotBindingJson : JsonSerializerContext;
