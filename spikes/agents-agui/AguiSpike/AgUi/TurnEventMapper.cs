using System.Text.Json;
using System.Text.Json.Nodes;
using AGUI.Abstractions;
using Elarion.Agents;

namespace AguiSpike.AgUi;

/// <summary>
/// Maps Elarion's turn items to AG-UI 1.0 events for one run. Approvals and decisions produce no event of their own:
/// they become the interrupts of the run's <c>RUN_FINISHED</c>, which the handler builds from what the run left open.
/// </summary>
public sealed class TurnEventMapper(string threadId, string runId) {
    private readonly Dictionary<string, TokenUsage> _usage = new(StringComparer.Ordinal);
    private readonly HashSet<string> _streamedMessages = new(StringComparer.Ordinal);
    private string? _openMessage;

    public bool Failed { get; private set; }

    public IList<TokenUsage>? Usage => _usage.Count > 0 ? [.. _usage.Values] : null;

    public IEnumerable<BaseEvent> Map(AgentTurnItem item) {
        switch (item) {
            case AgentTextDelta text:
                if (_openMessage != text.MessageId) {
                    foreach (var end in CloseText())
                        yield return end;
                    _openMessage = text.MessageId;
                    _streamedMessages.Add(text.MessageId);
                    yield return new TextMessageStartEvent { MessageId = text.MessageId, Role = "assistant" };
                }

                yield return new TextMessageContentEvent { MessageId = text.MessageId, Delta = text.Text };
                break;

            case AgentToolCallStarted call:
                foreach (var end in CloseText())
                    yield return end;
                yield return new ToolCallStartEvent {
                    ToolCallId = call.ToolCallId, ToolCallName = call.Tool,
                    // Which operation a tool is: an Elarion fact AG-UI has no field for; the event's metadata carries it.
                    Metadata = call.Operation is { } operation
                        ? TurnBridge.Element(new JsonObject { ["elarion:operation"] = operation }.ToJsonString())
                        : null
                };
                yield return new ToolCallArgsEvent {
                    ToolCallId = call.ToolCallId, Delta = call.Arguments?.GetRawText() ?? "{}"
                };
                yield return new ToolCallEndEvent { ToolCallId = call.ToolCallId };
                break;

            case AgentToolCallFinished finished:
                // Elarion's item says whether the call succeeded, not what it returned; AG-UI's result needs content.
                var outcome = new JsonObject { ["succeeded"] = finished.Succeeded };
                if (finished.ErrorCode is { } code)
                    outcome["errorCode"] = code;
                yield return new ToolCallResultEvent {
                    MessageId = "result-" + finished.ToolCallId, ToolCallId = finished.ToolCallId,
                    Content = new AGUIContent(outcome.ToJsonString()), Role = "tool"
                };
                break;

            case AgentUsage usage: {
                var entry = _usage.TryGetValue(usage.Model, out var existing)
                    ? existing
                    : _usage[usage.Model] = new TokenUsage { Model = usage.Model, InputTokens = 0, OutputTokens = 0 };
                // AG-UI's inputTokens is the total, cache reads and writes included; the parts are named beside it.
                var cached = usage.CacheReadTokens ?? 0;
                var written = usage.CacheWriteTokens ?? 0;
                entry.InputTokens += usage.InputTokens + cached + written;
                entry.OutputTokens += usage.OutputTokens;
                entry.CachedInputTokens = (entry.CachedInputTokens ?? 0) + cached;
                entry.CacheWriteInputTokens = (entry.CacheWriteInputTokens ?? 0) + written;
                entry.TotalTokens = entry.InputTokens + entry.OutputTokens;
                break;
            }

            case AgentTurnEnded ended:
                foreach (var end in CloseText())
                    yield return end;
                // A final text the turn never streamed still reaches the consumer as one whole message.
                if (ended.Text.Length > 0 && (ended.MessageId is null || !_streamedMessages.Contains(ended.MessageId))) {
                    var id = ended.MessageId ?? "final-" + runId;
                    yield return new TextMessageStartEvent { MessageId = id, Role = "assistant" };
                    yield return new TextMessageContentEvent { MessageId = id, Delta = ended.Text };
                    yield return new TextMessageEndEvent { MessageId = id };
                }

                break;

            case AgentTurnFailed failed:
                foreach (var end in CloseText())
                    yield return end;
                Failed = true;
                yield return new RunErrorEvent { Message = failed.Message, Code = failed.Code, Usage = Usage };
                break;

            case AgentApprovalRequested or AgentDecisionRequired:
                foreach (var end in CloseText())
                    yield return end;
                break;
        }
    }

    public IEnumerable<BaseEvent> CloseText() {
        if (_openMessage is { } open) {
            _openMessage = null;
            yield return new TextMessageEndEvent { MessageId = open };
        }
    }

    public RunStartedEvent Started() => new() { ThreadId = threadId, RunId = runId };

    public RunFinishedEvent Finished(IReadOnlyCollection<AGUIInterrupt> interrupts) => new() {
        ThreadId = threadId, RunId = runId, Usage = Usage,
        Outcome = interrupts.Count > 0
            ? new RunFinishedInterruptOutcome { Interrupts = [.. interrupts] }
            : null
    };

    public static JsonElement ToJson(BaseEvent e) =>
        JsonSerializer.SerializeToElement(e, AGUIJsonSerializerContext.Default.BaseEvent);
}
