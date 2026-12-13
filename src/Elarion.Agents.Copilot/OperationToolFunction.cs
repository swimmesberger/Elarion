using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;

namespace Elarion.Agents.Copilot;

/// <summary>
/// One of the agent's tools as the runtime sees it (ADR-0207): the operation's name, description and input schema,
/// and a call that runs it through the turn that is open on the session, as that turn's user, after the approval
/// Elarion's policy asks for. The runtime's own permission step is skipped (<c>skip_permission</c>): Elarion asks.
/// </summary>
internal sealed class OperationToolFunction(AgentTool tool, CopilotSessionBinding binding, JsonSerializerOptions options)
    : AIFunction {
    private static readonly IReadOnlyDictionary<string, object?> SkipPermission =
        new Dictionary<string, object?> { ["skip_permission"] = true };

    public override string Name => tool.Name;

    public override string Description => tool.Description;

    public override JsonElement JsonSchema => tool.InputSchema;

    public override JsonSerializerOptions JsonSerializerOptions => options;

    public override IReadOnlyDictionary<string, object?> AdditionalProperties => SkipPermission;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,
        CancellationToken cancellationToken) {
        var toolCallId = arguments.Context?.Values.OfType<ToolInvocation>().FirstOrDefault()?.ToolCallId
                         ?? Guid.CreateVersion7().ToString("N");
        if (binding.Current is not { } turn)
            return Result(AgentToolReply.Error("agent.no_turn", "No turn is open on this session; nothing ran."));

        using var document = ToJson(arguments);
        var reply = await turn.CallToolAsync(tool.Name, document.RootElement, toolCallId, cancellationToken)
            .ConfigureAwait(false);
        return Result(reply);
    }

    private static ToolResultAIContent Result(AgentToolReply reply) {
        return new ToolResultAIContent(new ToolResultObject {
            ResultType = reply.Succeeded ? "success" : "failure",
            TextResultForLlm = reply.Text,
            Error = reply.Succeeded ? null : reply.ErrorCode
        });
    }

    private static JsonDocument ToJson(AIFunctionArguments arguments) {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            foreach (var (name, value) in arguments) {
                writer.WritePropertyName(name);
                switch (value) {
                    case null:
                        writer.WriteNullValue();
                        break;
                    case JsonElement element:
                        element.WriteTo(writer);
                        break;
                    case JsonNode node:
                        node.WriteTo(writer);
                        break;
                    default:
                        // The runtime sends JSON; anything else is a value the model cannot have meant.
                        writer.WriteStringValue(value.ToString());
                        break;
                }
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(buffer.WrittenMemory);
    }
}
