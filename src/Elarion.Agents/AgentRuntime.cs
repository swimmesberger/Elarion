using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Elarion.Abstractions.Agents;

namespace Elarion.Agents;

/// <summary>
/// The agent runtime (ADR-0207): runs one turn of a session's loop (model requests, tool calls, compaction) and
/// emits its items, which a run turns into AG-UI events (ADR-0211). <c>Elarion.Agents.Copilot</c> implements it over the Copilot runtime.
/// </summary>
/// <remarks>
/// A runtime keeps a session's state in the registered <see cref="IAgentSessionStore"/>, so a fresh runtime, after a
/// crash or on another node, resumes a session from the store alone. It calls the application's operations only
/// through <see cref="AgentTurn.CallToolAsync"/>, which applies the approval policy and runs as the turn's user, asks
/// before a remote MCP server's tool through <see cref="AgentTurn.ApproveMcpCallAsync"/>, and asks the user a question
/// through <see cref="AgentTurn.AskAsync"/>. Before a model message's tool calls run, it emits
/// <see cref="AgentToolCallsRequested"/> with their ids.
/// </remarks>
public interface IAgentRuntime {
    /// <summary>
    /// Runs a turn: sends the message, emits its items through <see cref="AgentTurn.Emit"/>, and returns when the turn
    /// ended, after emitting <see cref="AgentTurnEnded"/> or <see cref="AgentTurnFailed"/>.
    /// </summary>
    /// <param name="turn">The turn.</param>
    /// <param name="ct">Cancelled when the turn is cancelled (its consumer went away, its interrupts expired, or the host
    /// stops); the runtime then aborts the turn.</param>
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
    /// <param name="ct">Cancelled when the turn is cancelled; an open interrupt is then dropped.</param>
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

    /// <summary>
    /// Asks the user a question (ADR-0211): emits <see cref="AgentQuestionAsked"/>, which ends the run with an
    /// <c>input_required</c> interrupt, and waits for the next run's resume.
    /// </summary>
    /// <param name="questionId">The runtime's id of the request, which becomes the interrupt's id.</param>
    /// <param name="message">The question.</param>
    /// <param name="responseSchema">A JSON Schema object the answer conforms to.</param>
    /// <param name="toolCallId">The tool call that asks, or <see langword="null"/> when the runtime does not say.</param>
    /// <param name="ct">Cancelled when the turn is cancelled.</param>
    /// <returns>The answer, or a cancellation when the user dismissed the question.</returns>
    public Task<AgentResumeAnswer> AskAsync(string questionId, string message, JsonElement responseSchema,
        string? toolCallId, CancellationToken ct) {
        return _host.AskQuestionAsync(this, questionId, message, responseSchema, toolCallId, ct);
    }
}

/// <summary>
/// The node-wide part of running a turn's tools: the runtime, the interrupt broker and the approval policy, the
/// invoker, and how long an interrupt stays open.
/// </summary>
public sealed class AgentTurnHost(
    IAgentRuntime runtime,
    AgentInterruptBroker interrupts,
    IAgentApprovalPolicy policy,
    AgentToolInvoker invoker,
    AgentsOptions options,
    TimeProvider time) {
    // A decision answered, then another declared decision of the same call: the bound keeps a handler that asks forever
    // from holding the turn.
    private const int MaxDecisionsPerCall = 8;

    internal IAgentRuntime Runtime => runtime;

    internal AgentInterruptBroker Interrupts => interrupts;

    internal TimeProvider Time => time;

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

        var decisions = new JsonArray();
        var effectiveArguments = arguments;
        if (mode is AgentApprovalMode.Ask or AgentApprovalMode.PreviewFirst) {
            JsonElement? preview = null;
            if (mode is AgentApprovalMode.PreviewFirst && tool.IsPreviewable) {
                var previewReply = await InvokeDecidingAsync(turn, tool, WithMember(arguments, "preview", true),
                    call with { ToolCallId = toolCallId + ":preview" }, decisions, ct).ConfigureAwait(false);
                if (!previewReply.Succeeded)
                    return Finish(turn, toolCallId, previewReply);

                preview = previewReply.Data;
                if (preview is { ValueKind: JsonValueKind.Object } outcome &&
                    TryGetMember(outcome, "previewFingerprint", out var fingerprint) &&
                    fingerprint.ValueKind is JsonValueKind.String)
                    effectiveArguments = WithMember(arguments, "previewFingerprint", fingerprint.GetString()!);
            }

            var answer = await AskApprovalAsync(turn, tool.Name, tool.Operation, arguments, preview, toolCallId, ct)
                .ConfigureAwait(false);
            if (answer.Outcome is not AgentApprovalOutcome.Approved)
                return Finish(turn, toolCallId, Refusal(answer));
        }

        if (decisions.Count > 0)
            effectiveArguments = WithMember(effectiveArguments, "decisions", decisions.DeepClone());
        var reply = await InvokeDecidingAsync(turn, tool, effectiveArguments, call, decisions, ct).ConfigureAwait(false);
        return Finish(turn, toolCallId, reply);
    }

    internal async Task<AgentApprovalAnswer> ApproveMcpCallAsync(AgentTurn turn, string server, string toolName,
        JsonElement arguments, string toolCallId, CancellationToken ct) {
        var mode = policy.Decide(new AgentApprovalRequest {
            Agent = turn.Agent, User = turn.User, ToolName = toolName, Arguments = arguments, McpServer = server
        });
        if (mode is AgentApprovalMode.RunWithoutAsking)
            return new AgentApprovalAnswer(AgentApprovalOutcome.Approved);

        return await AskApprovalAsync(turn, toolName, null, arguments, null, toolCallId, ct).ConfigureAwait(false);
    }

    internal async Task<AgentResumeAnswer> AskQuestionAsync(AgentTurn turn, string questionId, string message,
        JsonElement responseSchema, string? toolCallId, CancellationToken ct) {
        var wait = interrupts.WaitAsync(turn.Session.Id, questionId, ct);
        turn.Emit(new AgentQuestionAsked {
            InterruptId = questionId, ToolCallId = toolCallId, Message = message, ResponseSchema = responseSchema.Clone(),
            ExpiresAt = time.GetUtcNow() + options.InterruptTimeout
        });
        return await wait.ConfigureAwait(false);
    }

    private async Task<AgentApprovalAnswer> AskApprovalAsync(AgentTurn turn, string tool, string? operation,
        JsonElement arguments, JsonElement? preview, string toolCallId, CancellationToken ct) {
        // The waiter is registered before the item is emitted, so a resume never finds the interrupt missing.
        var wait = interrupts.WaitAsync(turn.Session.Id, toolCallId, ct);
        turn.Emit(new AgentApprovalRequested {
            InterruptId = toolCallId, ToolCallId = toolCallId, Tool = tool, Operation = operation,
            Arguments = arguments.Clone(), Preview = preview, ExpiresAt = time.GetUtcNow() + options.InterruptTimeout
        });
        var answer = await wait.ConfigureAwait(false);
        // The run checked the payload (ADR-0211): {approved, reason?}, no editedArgs.
        if (!answer.Resolved)
            return new AgentApprovalAnswer(AgentApprovalOutcome.Declined, "The user dismissed the approval.");
        var payload = answer.Payload!.Value;
        var approved = payload.TryGetProperty("approved", out var value) && value.ValueKind is JsonValueKind.True;
        var reason = payload.TryGetProperty("reason", out var text) && text.ValueKind is JsonValueKind.String
            ? text.GetString()
            : null;
        return new AgentApprovalAnswer(approved ? AgentApprovalOutcome.Approved : AgentApprovalOutcome.Declined, reason);
    }

    // A declared decision is the person's (ADR-0207 decision 8, ADR-0211): the call waits for the user's choice, then
    // runs again as the user with it. The model reads only the outcome, never the options.
    private async Task<AgentToolReply> InvokeDecidingAsync(AgentTurn turn, AgentTool tool, JsonElement arguments,
        AgentCall call, JsonArray decisions, CancellationToken ct) {
        var reply = await invoker.InvokeAsync(tool, arguments, turn.User, call, ct).ConfigureAwait(false);
        for (var round = 1; round <= MaxDecisionsPerCall; round++) {
            if (reply.Succeeded || reply.ErrorCode is not { } code || !tool.Decisions.TryGetValue(code, out var contract))
                return reply;

            var interruptId = $"decision:{call.ToolCallId}:{round}";
            var wait = interrupts.WaitAsync(turn.Session.Id, interruptId, ct);
            turn.Emit(new AgentDecisionRequired {
                InterruptId = interruptId, ToolCallId = BaseToolCallId(call.ToolCallId), Operation = tool.Operation,
                Code = code, Message = Message(reply), Arguments = arguments.Clone(), Data = reply.Data,
                Options = contract.Options, PerItem = contract.PerItem,
                ExpiresAt = time.GetUtcNow() + options.InterruptTimeout
            });
            var answer = await wait.ConfigureAwait(false);
            if (!answer.Resolved)
                return AgentToolReply.Error("decision.declined",
                    "The operation needed a decision only the user may make, and they chose not to make it; nothing ran.");

            foreach (var decided in DecisionAnswers(code, answer.Payload!.Value))
                decisions.Add(decided);
            arguments = WithMember(arguments, "decisions", decisions.DeepClone());
            reply = await invoker.InvokeAsync(tool, arguments, turn.User,
                call with { ToolCallId = $"{call.ToolCallId}:decided:{round}" }, ct).ConfigureAwait(false);
        }

        return reply;
    }

    // The payload the run checked: {option} for the whole request, {answers:[{item, option}]} per item.
    private static IEnumerable<JsonNode> DecisionAnswers(string code, JsonElement payload) {
        if (payload.TryGetProperty("option", out var option))
            yield return new JsonObject { ["code"] = code, ["option"] = option.GetString() };
        if (payload.TryGetProperty("answers", out var answers))
            foreach (var answer in answers.EnumerateArray())
                yield return new JsonObject {
                    ["code"] = code, ["item"] = answer.GetProperty("item").GetString(),
                    ["option"] = answer.GetProperty("option").GetString()
                };
    }

    private static string BaseToolCallId(string toolCallId) {
        return toolCallId.EndsWith(":preview", StringComparison.Ordinal) ? toolCallId[..^":preview".Length] : toolCallId;
    }

    private static AgentToolReply Refusal(AgentApprovalAnswer answer) {
        return AgentToolReply.Error("approval.declined",
            "The user declined this call; nothing ran." +
            (answer.Reason is { Length: > 0 } reason ? $" Their reason: {reason}" : ""));
    }

    private static AgentToolReply Finish(AgentTurn turn, string toolCallId, AgentToolReply reply) {
        turn.Emit(new AgentToolCallFinished {
            ToolCallId = toolCallId, Succeeded = reply.Succeeded, ErrorCode = reply.ErrorCode, Content = reply.Text
        });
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
