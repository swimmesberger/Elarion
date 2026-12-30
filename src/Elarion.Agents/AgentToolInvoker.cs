using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.Auditing;
using Elarion.JsonRpc;
using Elarion.JsonRpc.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents;

/// <summary>Who made an agent's tool call: the session, the tool call and the agent (ADR-0207).</summary>
public sealed record AgentCall {
    /// <summary>The agent session the call belongs to.</summary>
    public required string SessionId { get; init; }

    /// <summary>
    /// The runtime's id of the tool call, exactly as the runtime gave it. It is opaque and may be long: a model endpoint
    /// can pack state it needs back into it, so it is never shortened or rewritten.
    /// </summary>
    public required string ToolCallId { get; init; }

    /// <summary>The agent's name.</summary>
    public required string Agent { get; init; }

    /// <summary>
    /// The call's key: bounded, derived from <see cref="SessionId"/> and <see cref="ToolCallId"/> (see
    /// <see cref="KeyFor"/>). It is the idempotency key of an <c>[Idempotent]</c> operation and the call's audit detail.
    /// </summary>
    public string Key => KeyFor(SessionId, ToolCallId);

    /// <summary>
    /// The key of a tool call: <c>agent-</c> and the lower-case hex SHA-256 of the session id, a line feed and the tool
    /// call id (70 characters), so a key fits every store whatever the id's length, and two sessions that reuse an id
    /// get different keys.
    /// </summary>
    /// <param name="sessionId">The agent session's id.</param>
    /// <param name="toolCallId">The runtime's id of the tool call.</param>
    public static string KeyFor(string sessionId, string toolCallId) {
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(toolCallId);
        return "agent-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId + "\n" + toolCallId)));
    }
}

/// <summary>The outcome of an agent's tool call, as the model reads it.</summary>
public sealed record AgentToolReply {
    /// <summary>Whether the operation succeeded.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>
    /// What the model reads: the result as JSON, or <c>{"error":{"code":…,"message":…,"data":…}}</c>.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>The error's code, when it failed.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The success value or the error's data as JSON, when there is one.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>The reply of a call that failed, for an agent runtime that refuses a call before it runs.</summary>
    /// <param name="code">The error's code.</param>
    /// <param name="message">What the model reads.</param>
    /// <param name="data">The error's data, or <see langword="null"/>.</param>
    public static AgentToolReply Error(string code, string message, JsonNode? data = null) {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null)
            error["data"] = data;
        return new AgentToolReply {
            Succeeded = false, ErrorCode = code, Text = new JsonObject { ["error"] = error }.ToJsonString()
        };
    }
}

/// <summary>
/// Runs an agent's tool call (ADR-0207): the operation through <see cref="RpcToolInvoker"/> in a fresh scope, as the
/// turn's user, with the tool-call id as idempotency key and the session and tool-call ids on the audit record.
/// </summary>
public sealed class AgentToolInvoker(
    OperationDispatcher dispatcher,
    IServiceProvider services,
    IElarionJsonSerialization json) {
    /// <summary>The audit detail that names the agent session of a call.</summary>
    public const string SessionIdDetail = "agent.session_id";

    /// <summary>The audit detail that names the tool call, by its <see cref="AgentCall.Key"/>.</summary>
    public const string ToolCallKeyDetail = "agent.tool_call_key";

    /// <summary>The audit detail that names the task of an independent agent (ADR-0328).</summary>
    public const string TaskIdDetail = "agent.task_id";

    /// <summary>Runs the operation and answers what the model reads.</summary>
    /// <param name="tool">The tool.</param>
    /// <param name="arguments">The model's arguments, a JSON object.</param>
    /// <param name="user">The signed-in user the call runs as.</param>
    /// <param name="call">The session, tool call and agent.</param>
    /// <param name="ct">A cancellation token; cancelled when the turn is aborted.</param>
    public async Task<AgentToolReply> InvokeAsync(AgentTool tool, JsonElement arguments, ClaimsPrincipal user,
        AgentCall call, CancellationToken ct) {
        return (await InvokeAsync(tool, arguments, user, call, null, services, ct).ConfigureAwait(false)).Reply;
    }

    /// <summary>Runs the operation for a turn nobody watches, in a scope of the store its task is in.</summary>
    internal async Task<(AgentToolReply Reply, ErrorKind? Error)> InvokeUnattendedAsync(AgentTool tool, JsonElement arguments,
        UnattendedCall unattended, AgentCall call, CancellationToken ct) {
        // What the operation leads to is recognised by the trace of the task, whichever thread the runtime calls on.
        using var trace = AgentTaskTelemetry.Enter(unattended.Trace);
        return await InvokeAsync(tool, arguments, unattended.Principal, call, unattended.TaskId, unattended.Services, ct).ConfigureAwait(false);
    }

    private async Task<(AgentToolReply Reply, ErrorKind? Error)> InvokeAsync(AgentTool tool, JsonElement arguments,
        ClaimsPrincipal user, AgentCall call, Guid? taskId, IServiceProvider scopes, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(call);

        var context = new DispatchScopeContext();
        context.Set(user);
        context.Set(call);
        if (taskId is { } task) context.Set(new AgentTaskOfCall(task));
        // The model asks once and builds on the answer; nobody reloads for it.
        context.Set(CacheFreshness.Current);
        var result = await RpcToolInvoker.InvokeAsync(dispatcher, OperationTransports.Agent, tool.Operation, arguments,
            scopes, json.Options,
            new RpcToolCallOptions { Context = context, IdempotencyKey = call.Key, TelemetrySystem = "agent" },
            ct).ConfigureAwait(false);

        if (!result.IsError) {
            using var document = JsonDocument.Parse(result.Text);
            return (new AgentToolReply { Succeeded = true, Text = result.Text, Data = document.RootElement.Clone() }, null);
        }

        var code = result.ErrorData?.Code ?? "error";
        JsonNode? data = result.ErrorData?.Data is { } payload
            ? JsonSerializer.SerializeToNode(payload, json.Options.GetTypeInfo(payload.GetType()))
            : null;
        var reply = AgentToolReply.Error(code, result.Text, data);
        if (result.ErrorData?.Reference is { } reference)
            reply = reply with {
                Text = new JsonObject {
                    ["error"] = new JsonObject {
                        ["code"] = code, ["message"] = result.Text, ["data"] = data?.DeepClone(), ["reference"] = reference
                    }
                }.ToJsonString()
            };

        return (reply with { Data = data is null ? null : Element(data) }, result.ErrorKind);
    }

    private static JsonElement Element(JsonNode node) {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}

/// <summary>The task an independent agent makes a call in.</summary>
internal sealed record AgentTaskOfCall(Guid TaskId);

/// <summary>
/// Seeds the scope of an agent's tool call (ADR-0207): the session and tool-call ids as audit call details, and the
/// caller's principal for the agents' own operations.
/// </summary>
internal sealed class AgentCallScopeInitializer : IDispatchScopeInitializer {
    public void Initialize(IServiceProvider callScope, DispatchScopeContext context) {
        if (context.TryGet<ClaimsPrincipal>(out var principal) && principal is not null)
            callScope.GetService<AgentCaller>()?.Set(principal);

        if (!context.TryGet<AgentCall>(out var call) || call is null)
            return;

        if (callScope.GetService<AuditScope>() is { } audit) {
            audit.SetCallDetail(AgentToolInvoker.SessionIdDetail, call.SessionId);
            audit.SetCallDetail(AgentToolInvoker.ToolCallKeyDetail, call.Key);
            if (context.TryGet<AgentTaskOfCall>(out var task) && task is not null)
                audit.SetCallDetail(AgentToolInvoker.TaskIdDetail, task.TaskId.ToString());
        }
    }
}

/// <summary>
/// The principal a dispatch scope runs for, captured from its dispatch context, so a turn passes the same user on to
/// every tool call it makes.
/// </summary>
public sealed class AgentCaller {
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    /// <summary>The principal, or an anonymous one when the scope carried none.</summary>
    public ClaimsPrincipal Principal { get; private set; } = Anonymous;

    /// <summary>Sets the principal; the transport's dispatch scope does it, a test may.</summary>
    /// <param name="principal">The principal.</param>
    public void Set(ClaimsPrincipal principal) {
        ArgumentNullException.ThrowIfNull(principal);
        Principal = principal;
    }
}
