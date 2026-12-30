using System.Buffers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Hosting;
using Elarion.Agents.Independent;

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
[UsesCapability(ElarionCapability.Agents)]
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

    /// <summary>
    /// The signed-in user the turn runs for: the principal of the request that started it, replaced by the principal of
    /// each request that resumes it, so a call that waited for the user runs with the claims of the request that answered.
    /// </summary>
    public required ClaimsPrincipal User {
        get => Volatile.Read(ref _user);
        init => _user = value;
    }

    private ClaimsPrincipal _user = null!;

    // A resume's principal: the same user, whose claims may have changed since the turn started.
    internal void ActFor(ClaimsPrincipal principal) {
        Volatile.Write(ref _user, principal);
    }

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

    // What records and allows the calls of a turn nobody watches (ADR-0328); null for a turn of a signed-in user.
    internal IUnattendedCalls? Unattended { get; init; }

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
    /// <param name="readOnlyHint">The tool's MCP <c>readOnlyHint</c>, when the runtime reports it; a read-only session
    /// runs the tool only when it is set or the agent lists the tool (ADR-0212).</param>
    /// <param name="ct">Cancelled when the turn is aborted.</param>
    /// <returns>The answer; only <see cref="AgentApprovalOutcome.Approved"/> lets the tool run.</returns>
    public Task<AgentApprovalAnswer> ApproveMcpCallAsync(string server, string toolName, JsonElement arguments,
        string toolCallId, bool? readOnlyHint, CancellationToken ct) {
        return _host.ApproveMcpCallAsync(this, server, toolName, arguments, toolCallId, readOnlyHint, ct);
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
    AgentToolCatalog catalog,
    IAgentSessionStore store,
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
        if (turn.Unattended is { } calls)
            return await CallUnattendedAsync(turn, calls, toolName, arguments, toolCallId, ct).ConfigureAwait(false);

        // A command a read-only turn was not offered (ADR-0212) is still the agent's: the mode check below answers it, so
        // the model learns why it cannot run rather than that it does not exist, and it runs if the owner has since
        // switched the session to read/write.
        var tool = turn.Tools.FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.Ordinal)) ??
                   catalog.For(turn.Agent).FirstOrDefault(t => !t.IsQuery && string.Equals(t.Name, toolName, StringComparison.Ordinal));
        if (tool is null)
            return AgentToolReply.Error("tool.unknown", $"There is no tool named '{toolName}'.");

        turn.Emit(new AgentToolCallStarted {
            ToolCallId = toolCallId, Tool = tool.Name, Operation = tool.Operation, Arguments = arguments.Clone()
        });

        // A decision is the user's (ADR-0207 decision 8): an answer the model sends is dropped before the policy, the user
        // and the operation see the call. Only InvokeDecidingAsync adds answers.
        if (tool.DecisionsMember is { } decisionsMember)
            arguments = WithMember(arguments, decisionsMember, null);

        var call = new AgentCall { SessionId = turn.Session.Id, ToolCallId = toolCallId, Agent = turn.Agent.Name };
        var mode = policy.Decide(new AgentApprovalRequest {
            Agent = turn.Agent, User = turn.User, ToolName = tool.Name, Arguments = arguments, Tool = tool
        });

        // A read-only session runs no command (ADR-0212): refused before the preview and the approval, so nothing runs
        // and nobody is asked, and again after each wait, because the owner may switch while the call waits.
        if (!tool.IsQuery && !await WritableAsync(turn, ct).ConfigureAwait(false))
            return Finish(turn, toolCallId, NoWriteAccessReply());

        var decisions = new JsonArray();
        var effectiveArguments = arguments;
        if (mode is AgentApprovalMode.Ask or AgentApprovalMode.PreviewFirst) {
            JsonElement? preview = null;
            if (mode is AgentApprovalMode.PreviewFirst && tool.PreviewMembers is { } members) {
                var previewReply = await InvokeDecidingAsync(turn, tool, WithMember(arguments, members.Preview, true),
                    call with { ToolCallId = toolCallId + ":preview" }, decisions, ct).ConfigureAwait(false);
                // A model that asked for the preview itself has its answer; approving that call would write nothing. Both
                // preview members stay the model's to send, because they only narrow a call: dropping them would turn its
                // dry run into a write. Its fingerprint gives way to that of the preview the user sees.
                if (!previewReply.Succeeded || AsksForPreview(arguments, members.Preview))
                    return Finish(turn, toolCallId, previewReply);

                preview = previewReply.Data;
                if (preview is { ValueKind: JsonValueKind.Object } outcome &&
                    TryGetMember(outcome, members.OutcomeFingerprint, out var fingerprint) &&
                    fingerprint.ValueKind is JsonValueKind.String)
                    effectiveArguments = WithMember(arguments, members.Fingerprint, fingerprint.GetString()!);
            }

            var answer = await AskApprovalAsync(turn, tool.Name, tool.Operation, arguments, preview, toolCallId, ct)
                .ConfigureAwait(false);
            if (answer.Outcome is not AgentApprovalOutcome.Approved)
                return Finish(turn, toolCallId, Refusal(answer));
            if (!tool.IsQuery && !await WritableAsync(turn, ct).ConfigureAwait(false))
                return Finish(turn, toolCallId, NoWriteAccessReply());
        }

        if (decisions.Count > 0)
            effectiveArguments = WithMember(effectiveArguments, tool.DecisionsMember!, decisions.DeepClone());
        var reply = await InvokeDecidingAsync(turn, tool, effectiveArguments, call, decisions, ct).ConfigureAwait(false);
        return Finish(turn, toolCallId, reply);
    }

    // A call nobody watches (ADR-0328): no approval and no question. What the model sends as an answer to a decision is dropped,
    // the call is recorded, and it runs as the agent's service account as that stands now. A tool the turn was not offered is
    // tried all the same when the host offers it: the account may have got the right since, and otherwise the operation refuses
    // it as it refuses anybody, which the task then shows.
    private async Task<AgentToolReply> CallUnattendedAsync(AgentTurn turn, IUnattendedCalls calls, string toolName,
        JsonElement arguments, string toolCallId, CancellationToken ct) {
        var tool = catalog.For(turn.Agent).FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.Ordinal));
        if (tool is null)
            return AgentToolReply.Error("tool.unknown", $"There is no tool named '{toolName}'.");

        turn.Emit(new AgentToolCallStarted {
            ToolCallId = toolCallId, Tool = tool.Name, Operation = tool.Operation, Arguments = arguments.Clone()
        });
        if (tool.DecisionsMember is { } decisions)
            arguments = WithMember(arguments, decisions, null);

        var kind = tool.IsQuery ? AgentCallKind.Query
            : tool.PreviewMembers is { } members && IsPreview(arguments, members.Preview) ? AgentCallKind.Preview
            : AgentCallKind.Command;
        if (await calls.BeginAsync(tool, kind, ct).ConfigureAwait(false) is not { } call)
            return Finish(turn, toolCallId, AgentToolReply.Error(AgentTaskErrors.Stopped, "The task was stopped; nothing ran."));

        var (reply, error) = await invoker.InvokeUnattendedAsync(tool, arguments, call,
            new AgentCall { SessionId = turn.Session.Id, ToolCallId = toolCallId, Agent = turn.Agent.Name }, ct).ConfigureAwait(false);
        if (error is ErrorKind.DecisionRequired)
            reply = AgentToolReply.Error(AgentTaskErrors.NeedsPerson,
                "A person has to decide something before this can run; nothing changed. Do not try another way: say in your report " +
                "that a person has to do it.");
        // Refused before it changed anything: it does not keep the task from being tried again (FR-032).
        var refused = error is ErrorKind.Forbidden or ErrorKind.Unauthorized or ErrorKind.Validation or ErrorKind.RateLimited
            or ErrorKind.DecisionRequired;
        await calls.EndAsync(call, reply.ErrorCode, refused).ConfigureAwait(false);
        return Finish(turn, toolCallId, reply);
    }

    // Only a call the serializer surely reads as a preview is one: the member once, by its exact name, and true. Everything else
    // may write.
    private static bool IsPreview(JsonElement arguments, string preview) {
        if (arguments.ValueKind is not JsonValueKind.Object) return false;
        var named = arguments.EnumerateObject()
            .Where(property => string.Equals(property.Name, preview, StringComparison.OrdinalIgnoreCase)).ToArray();
        return named is [var only] && string.Equals(only.Name, preview, StringComparison.Ordinal)
                                   && only.Value.ValueKind is JsonValueKind.True;
    }

    internal async Task<AgentApprovalAnswer> ApproveMcpCallAsync(AgentTurn turn, string server, string toolName,
        JsonElement arguments, string toolCallId, bool? readOnlyHint, CancellationToken ct) {
        // A remote tool is not one of the application's operations: in a read-only session it runs only when it
        // declares itself read-only or the agent lists it as safe to read with (ADR-0212).
        var reads = turn.Agent.AllowsInReadOnly(server, toolName, readOnlyHint);
        if (!reads && !await WritableAsync(turn, ct).ConfigureAwait(false))
            return new AgentApprovalAnswer(AgentApprovalOutcome.NoWriteAccess, NoWriteAccessMessage);

        var mode = policy.Decide(new AgentApprovalRequest {
            Agent = turn.Agent, User = turn.User, ToolName = toolName, Arguments = arguments, McpServer = server
        });
        if (mode is AgentApprovalMode.RunWithoutAsking)
            return new AgentApprovalAnswer(AgentApprovalOutcome.Approved);

        var answer = await AskApprovalAsync(turn, toolName, null, arguments, null, toolCallId, ct).ConfigureAwait(false);
        return answer.Outcome is AgentApprovalOutcome.Approved && !reads && !await WritableAsync(turn, ct).ConfigureAwait(false)
            ? new AgentApprovalAnswer(AgentApprovalOutcome.NoWriteAccess, NoWriteAccessMessage)
            : answer;
    }

    internal const string NoWriteAccessMessage =
        "The user has not given this agent write access: the session is read-only, so only calls that read run. " +
        "Nothing ran. Tell the user what you would do; they can switch the session to read/write.";

    private static AgentToolReply NoWriteAccessReply() {
        return AgentToolReply.Error(AgentSessions.NoWriteAccess, NoWriteAccessMessage);
    }

    // The mode is read from the store when the call runs, not from the turn: the owner may change it while the turn
    // runs or waits on an approval, and that change applies to the next call (ADR-0212). The agent's definition bounds
    // it: a session stored as read/write writes only while its agent still allows it. A session gone is not writable.
    private async ValueTask<bool> WritableAsync(AgentTurn turn, CancellationToken ct) {
        var session = await store.Of(turn.Session).FindAsync(turn.Session.Id, ct).ConfigureAwait(false);
        return session is not null &&
               AgentSessions.Bounded(session.AccessMode, turn.Agent.MaxAccessMode) >= AgentAccessMode.ReadWrite;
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

            if (!tool.IsQuery && !await WritableAsync(turn, ct).ConfigureAwait(false))
                return NoWriteAccessReply();

            foreach (var decided in DecisionAnswers(code, answer.Payload!.Value))
                decisions.Add(catalog.ToJson(decided));
            arguments = WithMember(arguments, tool.DecisionsMember!, decisions.DeepClone());
            reply = await invoker.InvokeAsync(tool, arguments, turn.User,
                call with { ToolCallId = $"{call.ToolCallId}:decided:{round}" }, ct).ConfigureAwait(false);
        }

        return reply;
    }

    // The payload the run checked: {option} for the whole request, {answers:[{item, option}]} per item.
    private static IEnumerable<DecisionAnswer> DecisionAnswers(string code, JsonElement payload) {
        if (payload.TryGetProperty("option", out var option))
            yield return new DecisionAnswer { Code = code, Option = option.GetString()! };
        if (payload.TryGetProperty("answers", out var answers))
            foreach (var answer in answers.EnumerateArray())
                yield return new DecisionAnswer {
                    Code = code, Item = answer.GetProperty("item").GetString(), Option = answer.GetProperty("option").GetString()!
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

    // Any member of that name counts: which one binds when the model wrote several is the serializer's choice.
    private static bool AsksForPreview(JsonElement arguments, string preview) {
        return arguments.ValueKind is JsonValueKind.Object && arguments.EnumerateObject().Any(property =>
            string.Equals(property.Name, preview, StringComparison.OrdinalIgnoreCase) &&
            property.Value.ValueKind is JsonValueKind.True);
    }

    // The arguments with that member, or without it when the value is null. Every member of the name goes, whatever its
    // casing and however often the model wrote it; a JsonObject would throw on a name written twice.
    private static JsonElement WithMember(JsonElement arguments, string name, JsonNode? value) {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            if (arguments.ValueKind is JsonValueKind.Object)
                foreach (var property in arguments.EnumerateObject())
                    if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                        property.WriteTo(writer);
            if (value is not null) {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
