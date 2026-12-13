using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Elarion.Abstractions.Agents;

namespace Elarion.Agents;

/// <summary>
/// The agent runtime (ADR-0207): runs one turn of a session's loop (model requests, tool calls, compaction) and
/// streams its items. <c>Elarion.Agents.Copilot</c> implements it over the Copilot runtime.
/// </summary>
/// <remarks>
/// A runtime keeps a session's state in the registered <see cref="IAgentSessionStore"/>, so a fresh runtime, after a
/// crash or on another node, resumes a session from the store alone. It calls the application's operations only
/// through <see cref="AgentTurn.CallToolAsync"/>, which applies the approval policy and runs as the turn's user, and
/// asks before a remote MCP server's tool through <see cref="AgentTurn.ApproveMcpCallAsync"/>.
/// </remarks>
public interface IAgentRuntime {
    /// <summary>
    /// Runs a turn: sends the message, emits its items through <see cref="AgentTurn.Emit"/>, and returns when the turn
    /// ended, after emitting <see cref="AgentTurnEnded"/> or <see cref="AgentTurnFailed"/>.
    /// </summary>
    /// <param name="turn">The turn.</param>
    /// <param name="ct">Cancelled when the turn's consumer goes away; the runtime then aborts the turn.</param>
    Task RunTurnAsync(AgentTurn turn, CancellationToken ct);

    /// <summary>Forgets a session the store is about to delete: closes it, if the runtime holds it.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask ForgetSessionAsync(string sessionId, CancellationToken ct);
}

/// <summary>A model, as a turn uses it: its name at the endpoint and its limits.</summary>
public sealed record AgentModel {
    /// <summary>The model's name at the endpoint, for example <c>auto</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Its limits, or <see langword="null"/> for the runtime's defaults.</summary>
    public AgentModelLimits? Limits { get; init; }

    /// <summary>Whether the model can call tools, when the endpoint says; <see langword="null"/> when it does not.</summary>
    public bool? SupportsTools { get; init; }
}

/// <summary>The model endpoint, as a turn reaches it: URL, key and every header for this session.</summary>
public sealed record AgentEndpoint {
    /// <summary>The base URL.</summary>
    public required Uri BaseUrl { get; init; }

    /// <summary>The key, or <see langword="null"/>.</summary>
    public string? ApiKey { get; init; }

    /// <summary>The static and the session's headers together.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>A remote MCP server, as a turn reaches it: its URL, headers, and the tools the agent may call.</summary>
public sealed record AgentMcpServer {
    /// <summary>The server's name.</summary>
    public required string Name { get; init; }

    /// <summary>The server's URL.</summary>
    public required Uri Url { get; init; }

    /// <summary>The static and the session's headers together.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>The tools the agent may call, by their name on the server.</summary>
    public required IReadOnlyList<string> Tools { get; init; }
}

/// <summary>
/// One turn of an agent session, handed to <see cref="IAgentRuntime.RunTurnAsync"/> (ADR-0207): what the runtime
/// configures the session with, the sink for the turn's items, and the callbacks for tool calls and approvals.
/// </summary>
public sealed class AgentTurn {
    private readonly ChannelWriter<AgentTurnItem> _items;
    private readonly AgentTurnHost _host;
    private int _ended;

    internal AgentTurn(AgentTurnHost host, ChannelWriter<AgentTurnItem> items) {
        _host = host;
        _items = items;
    }

    /// <summary>The session.</summary>
    public required AgentSession Session { get; init; }

    /// <summary>The agent.</summary>
    public required AgentDefinition Agent { get; init; }

    /// <summary>The user's message.</summary>
    public required string Message { get; init; }

    /// <summary>The signed-in user the turn runs for.</summary>
    public required ClaimsPrincipal User { get; init; }

    /// <summary>The application's operations the agent may call.</summary>
    public required IReadOnlyList<AgentTool> Tools { get; init; }

    /// <summary>The system prompt: the base text and the agent's instructions. It replaces the runtime's own.</summary>
    public required string SystemPrompt { get; init; }

    /// <summary>The model.</summary>
    public required AgentModel Model { get; init; }

    /// <summary>The model endpoint.</summary>
    public required AgentEndpoint Endpoint { get; init; }

    /// <summary>The remote MCP servers the agent may call tools of.</summary>
    public required IReadOnlyList<AgentMcpServer> McpServers { get; init; }

    /// <summary>The skill folders the agent may use, absolute; empty for none.</summary>
    public required IReadOnlyList<string> Skills { get; init; }

    /// <summary>Whether the turn emitted its end item.</summary>
    public bool HasEnded => Volatile.Read(ref _ended) == 1;

    /// <summary>Emits an item; after an end item, further items are dropped.</summary>
    /// <param name="item">The item.</param>
    public void Emit(AgentTurnItem item) {
        ArgumentNullException.ThrowIfNull(item);
        if (HasEnded)
            return;
        if (item.EndsTurn && Interlocked.Exchange(ref _ended, 1) == 1)
            return;

        _items.TryWrite(item);
    }

    /// <summary>
    /// Runs one of <see cref="Tools"/>: applies the approval policy (asking the user and waiting when it says so),
    /// runs the operation as <see cref="User"/>, emits the tool call's items, and answers what the model reads.
    /// </summary>
    /// <param name="toolName">The tool's name, as the model called it.</param>
    /// <param name="arguments">The model's arguments, a JSON object.</param>
    /// <param name="toolCallId">The runtime's id of the tool call.</param>
    /// <param name="ct">Cancelled when the turn is aborted; a pending approval is then dropped.</param>
    public Task<AgentToolReply> CallToolAsync(string toolName, JsonElement arguments, string toolCallId,
        CancellationToken ct) {
        return _host.CallToolAsync(this, toolName, arguments, toolCallId, ct);
    }

    /// <summary>
    /// Asks before a remote MCP server's tool runs, when the approval policy says so; emits the approval items.
    /// </summary>
    /// <param name="server">The server's name.</param>
    /// <param name="toolName">The tool's name on the server.</param>
    /// <param name="arguments">The model's arguments.</param>
    /// <param name="toolCallId">The runtime's id of the tool call.</param>
    /// <param name="ct">Cancelled when the turn is aborted.</param>
    /// <returns>The answer; only <see cref="AgentApprovalOutcome.Approved"/> lets the tool run.</returns>
    public Task<AgentApprovalAnswer> ApproveMcpCallAsync(string server, string toolName, JsonElement arguments,
        string toolCallId, CancellationToken ct) {
        return _host.ApproveMcpCallAsync(this, server, toolName, arguments, toolCallId, ct);
    }
}

/// <summary>
/// The node-wide part of running turns: the runtime, the approval broker and policy, the catalogue and the invoker,
/// and which sessions have a turn running.
/// </summary>
public sealed class AgentTurnHost(
    IAgentRuntime runtime,
    AgentApprovalBroker approvals,
    IAgentApprovalPolicy policy,
    AgentToolInvoker invoker,
    AgentsOptions options,
    TimeProvider time) {
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _running = new(StringComparer.Ordinal);

    internal IAgentRuntime Runtime => runtime;

    internal AgentApprovalBroker Approvals => approvals;

    internal bool IsRunning(string sessionId) {
        return _running.ContainsKey(sessionId);
    }

    internal bool TryBegin(string sessionId) {
        return _running.TryAdd(sessionId, 0);
    }

    internal void End(string sessionId) {
        _running.TryRemove(sessionId, out _);
    }

    internal async Task<AgentToolReply> CallToolAsync(AgentTurn turn, string toolName, JsonElement arguments,
        string toolCallId, CancellationToken ct) {
        var tool = turn.Tools.FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.Ordinal));
        if (tool is null)
            return AgentToolReply.Error("tool.unknown", $"There is no tool named '{toolName}'.");

        turn.Emit(new AgentToolCallStarted {
            ToolCallId = toolCallId, Tool = tool.Name, Operation = tool.Operation, Arguments = arguments.Clone()
        });

        var call = new AgentCall { SessionId = turn.Session.Id, ToolCallId = toolCallId, Agent = turn.Agent.Name };
        var mode = policy.Decide(new AgentApprovalRequest {
            Agent = turn.Agent, User = turn.User, ToolName = tool.Name, Arguments = arguments, Tool = tool
        });

        var effectiveArguments = arguments;
        if (mode is AgentApprovalMode.Ask or AgentApprovalMode.PreviewFirst) {
            JsonElement? preview = null;
            if (mode is AgentApprovalMode.PreviewFirst && tool.IsPreviewable) {
                var previewReply = await invoker.InvokeAsync(tool, WithMember(arguments, "preview", true), turn.User,
                    call with { ToolCallId = toolCallId + ":preview" }, ct).ConfigureAwait(false);
                if (!previewReply.Succeeded)
                    return Finish(turn, tool, toolCallId, arguments, previewReply);

                preview = previewReply.Data;
                if (preview is { ValueKind: JsonValueKind.Object } outcome &&
                    TryGetMember(outcome, "previewFingerprint", out var fingerprint) &&
                    fingerprint.ValueKind is JsonValueKind.String)
                    effectiveArguments = WithMember(arguments, "previewFingerprint", fingerprint.GetString()!);
            }

            var answer = await AskAsync(turn, tool.Name, tool.Operation, arguments, preview, toolCallId, ct)
                .ConfigureAwait(false);
            if (answer.Outcome is not AgentApprovalOutcome.Approved)
                return Finish(turn, tool, toolCallId, arguments, Refusal(answer));
        }

        var reply = await invoker.InvokeAsync(tool, effectiveArguments, turn.User, call, ct).ConfigureAwait(false);
        return Finish(turn, tool, toolCallId, arguments, reply);
    }

    internal async Task<AgentApprovalAnswer> ApproveMcpCallAsync(AgentTurn turn, string server, string toolName,
        JsonElement arguments, string toolCallId, CancellationToken ct) {
        var mode = policy.Decide(new AgentApprovalRequest {
            Agent = turn.Agent, User = turn.User, ToolName = toolName, Arguments = arguments, McpServer = server
        });
        if (mode is AgentApprovalMode.RunWithoutAsking)
            return new AgentApprovalAnswer(AgentApprovalOutcome.Approved);

        return await AskAsync(turn, toolName, null, arguments, null, toolCallId, ct).ConfigureAwait(false);
    }

    private async Task<AgentApprovalAnswer> AskAsync(AgentTurn turn, string tool, string? operation,
        JsonElement arguments, JsonElement? preview, string toolCallId, CancellationToken ct) {
        var wait = approvals.WaitAsync(turn.Session.Id, toolCallId, options.ApprovalTimeout, ct);
        turn.Emit(new AgentApprovalRequested {
            ToolCallId = toolCallId, Tool = tool, Operation = operation, Arguments = arguments.Clone(), Preview = preview,
            ExpiresAt = time.GetUtcNow() + options.ApprovalTimeout
        });
        return await wait.ConfigureAwait(false);
    }

    private static AgentToolReply Refusal(AgentApprovalAnswer answer) {
        return answer.Outcome is AgentApprovalOutcome.Declined
            ? AgentToolReply.Error("approval.declined",
                "The user declined this call; nothing ran." +
                (answer.Reason is { Length: > 0 } reason ? $" Their reason: {reason}" : ""))
            : AgentToolReply.Error("approval.unavailable",
                "The call needed the user's approval and nobody answered in time; nothing ran.");
    }

    private static AgentToolReply Finish(AgentTurn turn, AgentTool tool, string toolCallId, JsonElement arguments,
        AgentToolReply reply) {
        if (!reply.Succeeded && reply.ErrorCode is { } code && tool.DecisionCodes.Contains(code, StringComparer.Ordinal)) {
            // A decision is the person's (ADR-0207 decision 8): the user is told, the model is not given the options.
            turn.Emit(new AgentDecisionRequired {
                ToolCallId = toolCallId, Operation = tool.Operation, Code = code, Message = Message(reply),
                Arguments = arguments.Clone(), Data = reply.Data
            });
            reply = AgentToolReply.Error("decision.required",
                "This needs a decision only the user may make; it was shown to them. Tell them, and do not decide it " +
                "or call the operation again yourself.") with { ErrorCode = code };
        }

        turn.Emit(new AgentToolCallFinished { ToolCallId = toolCallId, Succeeded = reply.Succeeded, ErrorCode = reply.ErrorCode });
        return reply;
    }

    private static string Message(AgentToolReply reply) {
        using var document = JsonDocument.Parse(reply.Text);
        return document.RootElement.TryGetProperty("error", out var error) &&
               error.TryGetProperty("message", out var message) && message.ValueKind is JsonValueKind.String
            ? message.GetString()!
            : reply.Text;
    }

    private static bool TryGetMember(JsonElement element, string name, out JsonElement value) {
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) {
                value = property.Value;
                return true;
            }

        value = default;
        return false;
    }

    private static JsonElement WithMember(JsonElement arguments, string name, JsonNode? value) {
        var node = arguments.ValueKind is JsonValueKind.Object
            ? JsonNode.Parse(arguments.GetRawText())!.AsObject()
            : new JsonObject();
        foreach (var existing in node.Select(static pair => pair.Key).ToArray())
            if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
                node.Remove(existing);
        node[name] = value;
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
