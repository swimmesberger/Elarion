using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elarion.Abstractions;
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

    /// <summary>The runtime's id of the tool call; the idempotency key of an <c>[Idempotent]</c> operation.</summary>
    public required string ToolCallId { get; init; }

    /// <summary>The agent's name.</summary>
    public required string Agent { get; init; }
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

    internal static AgentToolReply Error(string code, string message, JsonNode? data = null) {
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
    HandlerDispatcher dispatcher,
    IServiceProvider services,
    IElarionJsonSerialization json) {
    /// <summary>The audit detail that names the agent session of a call.</summary>
    public const string SessionIdDetail = "agent.session_id";

    /// <summary>The audit detail that names the tool call.</summary>
    public const string ToolCallIdDetail = "agent.tool_call_id";

    /// <summary>Runs the operation and answers what the model reads.</summary>
    /// <param name="tool">The tool.</param>
    /// <param name="arguments">The model's arguments, a JSON object.</param>
    /// <param name="user">The signed-in user the call runs as.</param>
    /// <param name="call">The session, tool call and agent.</param>
    /// <param name="ct">A cancellation token; cancelled when the turn is aborted.</param>
    public async Task<AgentToolReply> InvokeAsync(AgentTool tool, JsonElement arguments, ClaimsPrincipal user,
        AgentCall call, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(call);

        var context = new DispatchScopeContext();
        context.Set(user);
        context.Set(call);
        var result = await RpcToolInvoker.InvokeAsync(dispatcher, HandlerTransports.Agent, tool.Operation, arguments,
            services, json.Options,
            new RpcToolCallOptions { Context = context, IdempotencyKey = call.ToolCallId, TelemetrySystem = "agent" },
            ct).ConfigureAwait(false);

        if (!result.IsError) {
            using var document = JsonDocument.Parse(result.Text);
            return new AgentToolReply { Succeeded = true, Text = result.Text, Data = document.RootElement.Clone() };
        }

        var code = result.ErrorData?.Code ?? "error";
        JsonNode? data = result.ErrorData?.Data is { } payload
            ? JsonSerializer.SerializeToNode(payload, payload.GetType(), json.Options)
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

        return reply with { Data = data is null ? null : JsonSerializer.SerializeToElement(data, json.Options) };
    }
}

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
            audit.SetCallDetail(AgentToolInvoker.ToolCallIdDetail, call.ToolCallId);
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
