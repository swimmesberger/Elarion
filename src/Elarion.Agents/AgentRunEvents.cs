using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AGUI.Abstractions;

namespace Elarion.Agents;

/// <summary>
/// Turns one run's turn items into AG-UI 1.0 events (ADR-0211), and collects the messages they complete for the
/// session's transcript. It is the only place that knows both the items and the protocol.
/// </summary>
/// <remarks>
/// Interrupts produce no event of their own: the run ends with them on <c>RUN_FINISHED</c>, built by
/// <see cref="Interrupt"/>. Usage is summed per model and reported on the run's end.
/// </remarks>
internal sealed class AgentRunEvents(string threadId, string runId) {
    private readonly Dictionary<string, TokenUsage> _usage = new(StringComparer.Ordinal);
    private readonly HashSet<string> _streamed = new(StringComparer.Ordinal);
    private readonly List<AGUIMessage> _completed = [];
    private readonly StringBuilder _text = new();
    private string? _openMessage;

    /// <summary>Whether the turn failed in this run; its <c>RUN_ERROR</c> was mapped.</summary>
    public bool Failed { get; private set; }

    /// <summary>The run's usage so far, per model; <see langword="null"/> when no model request reported any.</summary>
    public IList<TokenUsage>? Usage => _usage.Count > 0 ? [.. _usage.Values] : null;

    public static string ResultMessageId(string toolCallId) {
        return "result-" + toolCallId;
    }

    /// <summary>Takes the messages completed since the last call, for the transcript.</summary>
    public IReadOnlyList<AGUIMessage> TakeCompleted() {
        if (_completed.Count == 0)
            return [];
        var taken = _completed.ToArray();
        _completed.Clear();
        return taken;
    }

    public RunStartedEvent Started() {
        return new RunStartedEvent { ThreadId = threadId, RunId = runId };
    }

    public RunFinishedEvent Finished(IReadOnlyCollection<AgentInterruptOpened> interrupts) {
        return new RunFinishedEvent {
            ThreadId = threadId, RunId = runId, Usage = Usage,
            Outcome = interrupts.Count > 0
                ? new RunFinishedInterruptOutcome { Interrupts = [.. interrupts.Select(Interrupt)] }
                : null
        };
    }

    public RunErrorEvent Error(string code, string message) {
        return new RunErrorEvent { Code = code, Message = message, Usage = Usage };
    }

    public IEnumerable<BaseEvent> Map(AgentTurnItem item) {
        switch (item) {
            case AgentTextDelta text:
                if (_openMessage != text.MessageId) {
                    foreach (var end in CloseText())
                        yield return end;
                    _openMessage = text.MessageId;
                    _streamed.Add(text.MessageId);
                    yield return new TextMessageStartEvent { MessageId = text.MessageId, Role = "assistant" };
                }

                _text.Append(text.Text);
                yield return new TextMessageContentEvent { MessageId = text.MessageId, Delta = text.Text };
                break;

            case AgentToolCallStarted call:
                foreach (var end in CloseText())
                    yield return end;
                var arguments = call.Arguments?.GetRawText() ?? "{}";
                yield return new ToolCallStartEvent {
                    ToolCallId = call.ToolCallId, ToolCallName = call.Tool,
                    // Which operation a tool is: an Elarion fact AG-UI has no field for.
                    Metadata = call.Operation is { } operation ? Json(new JsonObject { ["elarion:operation"] = operation }) : null
                };
                yield return new ToolCallArgsEvent { ToolCallId = call.ToolCallId, Delta = arguments };
                yield return new ToolCallEndEvent { ToolCallId = call.ToolCallId };
                // A client that gets no parent message id keys the call's assistant message by the call's id.
                _completed.Add(new AGUIAssistantMessage {
                    Id = call.ToolCallId,
                    ToolCalls = [new AGUIToolCall { Id = call.ToolCallId, Function = new AGUIToolCallFunction { Name = call.Tool, Arguments = arguments } }]
                });
                break;

            case AgentToolCallFinished finished:
                foreach (var end in CloseText())
                    yield return end;
                // The content is what the model received (FR-011).
                var content = finished.Content ?? (finished.Succeeded ? "{}" : "{\"error\":{}}");
                yield return new ToolCallResultEvent {
                    MessageId = ResultMessageId(finished.ToolCallId), ToolCallId = finished.ToolCallId,
                    Content = new AGUIContent(content), Role = "tool"
                };
                _completed.Add(new AGUIToolMessage {
                    Id = ResultMessageId(finished.ToolCallId), ToolCallId = finished.ToolCallId,
                    Content = new AGUIContent(content), Error = finished.ErrorCode
                });
                break;

            case AgentUsage usage: {
                if (!_usage.TryGetValue(usage.Model, out var entry))
                    _usage[usage.Model] = entry = new TokenUsage { Model = usage.Model, InputTokens = 0, OutputTokens = 0 };
                // AG-UI's inputTokens is the total, cache reads and writes included; the parts are named beside it.
                var cached = usage.CacheReadTokens ?? 0;
                var written = usage.CacheWriteTokens ?? 0;
                entry.InputTokens += usage.InputTokens + cached + written;
                entry.OutputTokens += usage.OutputTokens;
                if (usage.CacheReadTokens is not null)
                    entry.CachedInputTokens = (entry.CachedInputTokens ?? 0) + cached;
                if (usage.CacheWriteTokens is not null)
                    entry.CacheWriteInputTokens = (entry.CacheWriteInputTokens ?? 0) + written;
                entry.TotalTokens = entry.InputTokens + entry.OutputTokens;
                break;
            }

            case AgentTurnEnded ended:
                foreach (var end in CloseText())
                    yield return end;
                // A final text the turn never streamed still reaches the client as one whole message.
                if (ended.Text.Length > 0 && (ended.MessageId is null || !_streamed.Contains(ended.MessageId))) {
                    var id = ended.MessageId ?? "final-" + runId;
                    yield return new TextMessageStartEvent { MessageId = id, Role = "assistant" };
                    yield return new TextMessageContentEvent { MessageId = id, Delta = ended.Text };
                    yield return new TextMessageEndEvent { MessageId = id };
                    _completed.Add(new AGUIAssistantMessage { Id = id, Content = ended.Text });
                }

                break;

            case AgentTurnFailed failed:
                foreach (var end in CloseText())
                    yield return end;
                Failed = true;
                yield return Error(failed.Code, failed.Message);
                break;

            case AgentInterruptOpened:
                foreach (var end in CloseText())
                    yield return end;
                break;
        }
    }

    public IEnumerable<BaseEvent> CloseText() {
        if (_openMessage is not { } open)
            yield break;

        _openMessage = null;
        _completed.Add(new AGUIAssistantMessage { Id = open, Content = _text.ToString() });
        _text.Clear();
        yield return new TextMessageEndEvent { MessageId = open };
    }

    /// <summary>An open interrupt, as AG-UI carries it on <c>RUN_FINISHED</c> and a session read returns it.</summary>
    public static AGUIInterrupt Interrupt(AgentInterruptOpened open) {
        var interrupt = new AGUIInterrupt {
            Id = open.InterruptId, ToolCallId = open.ToolCallId, ExpiresAt = open.ExpiresAt.ToString("O")
        };
        switch (open) {
            case AgentApprovalRequested approval:
                interrupt.Reason = InterruptReason.ToolCall;
                interrupt.Message = $"Run {approval.Operation ?? approval.Tool}?";
                interrupt.ResponseSchema = Json(new JsonObject {
                    ["type"] = "object",
                    ["properties"] = new JsonObject {
                        ["approved"] = new JsonObject { ["type"] = "boolean" },
                        ["reason"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaxReasonLength }
                    },
                    ["required"] = new JsonArray("approved")
                });
                interrupt.Metadata = Json(new JsonObject {
                    // The tool runs on the server; the client sends the decision, never a result.
                    ["ag-ui:tool-execution"] = "server",
                    ["elarion:tool"] = approval.Tool,
                    ["elarion:operation"] = approval.Operation,
                    ["elarion:arguments"] = Node(approval.Arguments),
                    ["elarion:preview"] = Node(approval.Preview)
                });
                break;
            case AgentDecisionRequired decision:
                interrupt.Reason = InterruptReason.Decision;
                interrupt.Message = decision.Message;
                var option = new JsonObject {
                    ["type"] = "string", ["enum"] = new JsonArray([.. decision.Options.Select(static o => (JsonNode)o)])
                };
                interrupt.ResponseSchema = Json(decision.PerItem
                    ? new JsonObject {
                        ["type"] = "object",
                        ["properties"] = new JsonObject {
                            ["answers"] = new JsonObject {
                                ["type"] = "array", ["minItems"] = 1,
                                ["items"] = new JsonObject {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject { ["item"] = new JsonObject { ["type"] = "string" }, ["option"] = option },
                                    ["required"] = new JsonArray("item", "option")
                                }
                            }
                        },
                        ["required"] = new JsonArray("answers")
                    }
                    : new JsonObject {
                        ["type"] = "object", ["properties"] = new JsonObject { ["option"] = option },
                        ["required"] = new JsonArray("option")
                    });
                interrupt.Metadata = Json(new JsonObject {
                    ["elarion:operation"] = decision.Operation,
                    ["elarion:code"] = decision.Code,
                    ["elarion:arguments"] = Node(decision.Arguments),
                    ["elarion:data"] = Node(decision.Data)
                });
                break;
            case AgentQuestionAsked question:
                interrupt.Reason = InterruptReason.InputRequired;
                interrupt.Message = question.Message;
                interrupt.ResponseSchema = question.ResponseSchema;
                break;
        }

        return interrupt;
    }

    /// <summary>The longest reason an approval's resume may give.</summary>
    public const int MaxReasonLength = 2000;

    public static JsonElement ToJson(BaseEvent e) {
        return JsonSerializer.SerializeToElement(e, AGUIJsonSerializerContext.Default.BaseEvent);
    }

    public static JsonElement ToJson(AGUIInterrupt interrupt) {
        return JsonSerializer.SerializeToElement(interrupt, AGUIJsonSerializerContext.Default.AGUIInterrupt);
    }

    private static JsonNode? Node(JsonElement? element) {
        return element is { } value ? JsonNode.Parse(value.GetRawText()) : null;
    }

    private static JsonElement Json(JsonObject node) {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}

/// <summary>The interrupt reasons Elarion's runs end with (ADR-0211).</summary>
internal static class InterruptReason {
    /// <summary>AG-UI's reason for a tool call that waits for the user's approval.</summary>
    public const string ToolCall = "tool_call";

    /// <summary>AG-UI's reason for a question the user answers.</summary>
    public const string InputRequired = "input_required";

    /// <summary>Elarion's reason for a declared decision (<c>[RequiresDecision]</c>) only the person makes.</summary>
    public const string Decision = "elarion:decision";
}
