using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AGUI.Abstractions;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Results;
using Elarion.Agents;

namespace AguiSpike.AgUi;

/// <summary>
/// The AG-UI run as an Elarion stream handler: the host binds the body (AG-UI's <c>RunAgentInput</c>) and hands it in
/// as JSON, so the dispatch pipeline runs as for any operation: authentication, the dispatch scope with its user,
/// audit. Each item is one AG-UI event, already in AG-UI's JSON.
/// </summary>
public sealed record AgUiRunRequest : ICommand {
    public required JsonElement Input { get; init; }
}

[RequireAuthenticated]
public sealed class RunAgUi(
    AgentSessions sessions,
    TurnBridge bridge,
    AgentToolInvoker invoker,
    AgentToolCatalog catalog,
    AgentCaller caller,
    TimeProvider time,
    ILogger<RunAgUi> logger) : IStreamHandler<AgUiRunRequest, JsonElement> {
    public async ValueTask<Result<IAsyncEnumerable<JsonElement>>> HandleAsync(AgUiRunRequest request, CancellationToken ct) {
        RunAgentInput? input;
        try {
            input = request.Input.Deserialize(AGUIJsonSerializerContext.Default.RunAgentInput);
        }
        catch (JsonException ex) {
            return AppError.Validation($"The body is not an AG-UI RunAgentInput: {ex.Message}");
        }

        if (input is null)
            return AppError.Validation("The body is not an AG-UI RunAgentInput.");

        // The thread is the session: the owner and tenant check (FR-010) answers before anything is streamed.
        var found = await sessions.GetAsync(input.ThreadId, ct);
        if (!found.IsSuccess)
            return found.Error;
        return Result<IAsyncEnumerable<JsonElement>>.Success(RunAsync(input, found.Value!));
    }

    private async IAsyncEnumerable<JsonElement> RunAsync(RunAgentInput input, AgentSession session,
        [EnumeratorCancellation] CancellationToken ct = default) {
        var mapper = new TurnEventMapper(input.ThreadId, input.RunId);
        yield return TurnEventMapper.ToJson(mapper.Started());

        var parked = bridge.Find(input.ThreadId);
        var resume = input.Resume ?? [];
        var resumeEvents = new List<BaseEvent>();
        if (resume.Count > 0) {
            if (parked is null || parked.Open.Count == 0) {
                yield return Error("agui.nothing_to_resume", "The thread has no open interrupt; nothing is resumed.");
                yield break;
            }

            // Rule 3 and the producer's error handling: an uncovered interrupt stays open, nothing runs on its absence.
            var covered = resume.Select(static entry => entry.InterruptId).ToHashSet(StringComparer.Ordinal);
            if (parked.Open.Keys.FirstOrDefault(id => !covered.Contains(id)) is { } uncovered) {
                yield return Error("agui.resume_incomplete", $"The resume does not answer the interrupt '{uncovered}'.");
                yield break;
            }

            if (resume.FirstOrDefault(entry => entry.Status == "resolved" && parked.Open.TryGetValue(entry.InterruptId,
                    out var open) && open.ExpiresAt <= time.GetUtcNow()) is { } stale) {
                yield return Error("agui.interrupt_expired", $"The interrupt '{stale.InterruptId}' has expired.");
                yield break;
            }

            if (!parked.TryAttach()) {
                yield return Error("agui.run_attached", "Another run reads this thread's turn.");
                yield break;
            }

            foreach (var entry in resume) {
                if (!parked.Open.TryGetValue(entry.InterruptId, out var open)) {
                    logger.LogWarning("Resume entry for unknown interrupt {InterruptId} ignored", entry.InterruptId);
                    continue;
                }

                if (open.Kind == "approval")
                    resumeEvents.AddRange(await AnswerApprovalAsync(input.ThreadId, open, entry, ct));
                else
                    resumeEvents.AddRange(await DecideAsync(session, open, entry, ct));
            }

            parked.Open.Clear();
        }
        else {
            if (parked is not null) {
                // Rule 4: pending interrupts block new input.
                yield return parked.Open.Count > 0
                    ? Error("agui.interrupts_pending", "The thread has open interrupts; resume them first.")
                    : Error(AgentSessions.TurnRunning, "The session's previous turn still runs.");
                yield break;
            }

            if (LastUserText(input) is not { Length: > 0 } text) {
                yield return Error("agui.no_message", "The input carries no user message to send.");
                yield break;
            }

            var started = await sessions.RunTurnAsync(input.ThreadId, text, ct);
            if (!started.IsSuccess) {
                yield return Error(started.Error!.Code ?? "agents.failed", started.Error.Message);
                yield break;
            }

            parked = bridge.Park(input.ThreadId, started.Value!);
            parked.TryAttach();
        }

        foreach (var e in resumeEvents)
            yield return TurnEventMapper.ToJson(e);

        if (parked.TurnEnded) {
            // Only decisions were open: the turn itself had ended; the run closes now.
            bridge.Forget(parked);
            yield return TurnEventMapper.ToJson(mapper.Finished([]));
            yield break;
        }

        var settled = false;
        try {
            var reader = parked.Items.Reader;
            while (await reader.WaitToReadAsync(ct)) {
                while (reader.TryRead(out var item)) {
                    foreach (var e in mapper.Map(item))
                        yield return TurnEventMapper.ToJson(e);
                    Track(parked, item);
                }

                if (parked.TurnEnded)
                    break;
                if (parked.Open.Values.Any(static open => open.Kind == "approval")) {
                    // FR-022: approvals of one model message open at once; give the others a moment to arrive so the
                    // run ends with all of them, not one run per approval.
                    var more = reader.WaitToReadAsync(ct).AsTask();
                    if (await Task.WhenAny(more, Task.Delay(TimeSpan.FromMilliseconds(250), ct)) == more && await more)
                        continue;
                    break;
                }
            }

            if (!parked.TurnEnded && parked.Open.Count == 0) {
                // The pump ended without an end item: the turn was aborted under us.
                yield return Error("agent.aborted", "The turn was aborted.");
            }
            else if (!mapper.Failed) {
                foreach (var e in mapper.CloseText())
                    yield return TurnEventMapper.ToJson(e);
                yield return TurnEventMapper.ToJson(mapper.Finished(parked.Open.Values.Select(Interrupt).ToArray()));
            }

            if (parked.Open.Count > 0)
                bridge.Detach(parked, time);
            else
                bridge.Forget(parked);
            settled = true;
        }
        finally {
            // The consumer went away mid-run (not at an interrupt): FR-012 holds, the turn is aborted.
            if (!settled)
                await bridge.AbortAsync(parked, "the consumer went away mid-run");
        }
    }

    private static void Track(ParkedTurn parked, AgentTurnItem item) {
        switch (item) {
            case AgentApprovalRequested approval:
                parked.Open[approval.ToolCallId] = new OpenInterrupt {
                    Id = approval.ToolCallId, Kind = "approval", ToolCallId = approval.ToolCallId, Approval = approval,
                    ExpiresAt = approval.ExpiresAt
                };
                break;
            case AgentToolCallFinished finished when parked.Open.TryGetValue(finished.ToolCallId, out var open) &&
                                                     open.Kind == "approval":
                // Answered elsewhere or timed out while this run streamed: no longer open.
                parked.Open.Remove(finished.ToolCallId);
                break;
            case AgentDecisionRequired decision:
                var id = "decision:" + decision.ToolCallId;
                parked.Open[id] = new OpenInterrupt {
                    Id = id, Kind = "decision", ToolCallId = decision.ToolCallId, Decision = decision
                };
                break;
            case { EndsTurn: true }:
                parked.TurnEnded = true;
                break;
        }
    }

    private static AGUIInterrupt Interrupt(OpenInterrupt open) {
        if (open.Approval is { } approval) {
            var metadata = new JsonObject {
                // The tool runs on the server; the client sends the decision, never a result (AG-UI's own marker).
                ["ag-ui:tool-execution"] = "server", ["elarion:tool"] = approval.Tool,
                ["elarion:operation"] = approval.Operation,
                ["elarion:arguments"] = approval.Arguments is { } args ? JsonNode.Parse(args.GetRawText()) : null,
                ["elarion:preview"] = approval.Preview is { } preview ? JsonNode.Parse(preview.GetRawText()) : null
            };
            return new AGUIInterrupt {
                Id = open.Id, Reason = "tool_call", ToolCallId = approval.ToolCallId,
                Message = $"Run {approval.Operation ?? approval.Tool}?",
                ResponseSchema = TurnBridge.Element("""
                    {"type":"object","properties":{"approved":{"type":"boolean"},"reason":{"type":"string","maxLength":2000}},"required":["approved"]}
                    """),
                ExpiresAt = approval.ExpiresAt.ToString("O"),
                Metadata = TurnBridge.Element(metadata.ToJsonString())
            };
        }

        var decision = open.Decision!;
        var options = Options(decision.Data);
        var schema = new JsonObject {
            ["type"] = "object",
            ["properties"] = new JsonObject {
                ["option"] = options.Count > 0
                    ? new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. options.Select(static o => (JsonNode)o)]) }
                    : new JsonObject { ["type"] = "string" }
            },
            ["required"] = new JsonArray("option")
        };
        return new AGUIInterrupt {
            Id = open.Id, Reason = "elarion:decision", ToolCallId = decision.ToolCallId, Message = decision.Message,
            ResponseSchema = TurnBridge.Element(schema.ToJsonString()),
            Metadata = TurnBridge.Element(new JsonObject {
                ["elarion:operation"] = decision.Operation, ["elarion:code"] = decision.Code,
                ["elarion:arguments"] = decision.Arguments is { } decided ? JsonNode.Parse(decided.GetRawText()) : null,
                ["elarion:data"] = decision.Data is { } data ? JsonNode.Parse(data.GetRawText()) : null
            }.ToJsonString())
        };
    }

    // The decision's options, as the error's data lists them (an "options" array of names, or of objects with a name).
    private static List<string> Options(JsonElement? data) {
        var options = new List<string>();
        if (data is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("options", out var list) &&
            list.ValueKind is JsonValueKind.Array)
            foreach (var option in list.EnumerateArray())
                if (option.ValueKind is JsonValueKind.String)
                    options.Add(option.GetString()!);
                else if (option.ValueKind is JsonValueKind.Object && option.TryGetProperty("name", out var name))
                    options.Add(name.GetString()!);
        return options;
    }

    private async Task<IEnumerable<BaseEvent>> AnswerApprovalAsync(string sessionId, OpenInterrupt open, AGUIResume entry,
        CancellationToken ct) {
        var approve = entry.Status == "resolved" && entry.Payload is { ValueKind: JsonValueKind.Object } payload &&
                      payload.TryGetProperty("approved", out var approved) && approved.ValueKind is JsonValueKind.True;
        string? reason = entry.Payload is { ValueKind: JsonValueKind.Object } withReason &&
                         withReason.TryGetProperty("reason", out var text) && text.ValueKind is JsonValueKind.String
            ? text.GetString()
            : entry.Status == "cancelled" ? "The user dismissed the approval." : null;
        var answered = await sessions.AnswerApprovalAsync(sessionId, open.ToolCallId, approve, reason, ct);
        // The approval may have timed out between the interrupt and the resume: the turn already went on without it.
        return answered.IsSuccess
            ? []
            : [new CustomEvent { Name = "elarion.approvalNotFound", Value = TurnBridge.Element(
                new JsonObject { ["toolCallId"] = open.ToolCallId, ["message"] = answered.Error!.Message }.ToJsonString()) }];
    }

    // FR-009 under AG-UI: the decision is the person's, so the resume runs the operation itself with the person's
    // choice; the model never sees the options or answers them.
    private async Task<IEnumerable<BaseEvent>> DecideAsync(AgentSession session, OpenInterrupt open, AGUIResume entry,
        CancellationToken ct) {
        var decision = open.Decision!;
        if (entry.Status != "resolved" || entry.Payload is not { ValueKind: JsonValueKind.Object } payload ||
            !payload.TryGetProperty("option", out var option) || option.ValueKind is not JsonValueKind.String)
            return [];

        var tool = catalog.For(sessions.Agents.First(agent => agent.Name == session.Agent))
            .First(candidate => candidate.Operation == decision.Operation);
        var arguments = decision.Arguments is { } args ? JsonNode.Parse(args.GetRawText())!.AsObject() : new JsonObject();
        arguments["decisions"] = new JsonArray(new JsonObject { ["code"] = decision.Code, ["option"] = option.GetString() });
        var reply = await invoker.InvokeAsync(tool, TurnBridge.Element(arguments.ToJsonString()), caller.Principal,
            new AgentCall { SessionId = session.Id, ToolCallId = decision.ToolCallId + ":decision", Agent = session.Agent }, ct);
        return [
            new ToolCallResultEvent {
                MessageId = "decision-" + decision.ToolCallId, ToolCallId = decision.ToolCallId,
                Content = new AGUIContent(reply.Text), Role = "tool"
            }
        ];
    }

    private static string? LastUserText(RunAgentInput input) {
        // The server holds the history (the runtime's session): only the newest user message is new to it.
        if (input.Messages.LastOrDefault(static m => m is AGUIUserMessage) is not AGUIUserMessage last)
            return null;
        if (last.Content.IsText)
            return last.Content.Value as string;
        return string.Join("\n", last.Content.OfType<AGUITextInputContent>().Select(static part => part.Text));
    }

    private static JsonElement Error(string code, string message) =>
        TurnEventMapper.ToJson(new RunErrorEvent { Code = code, Message = message });
}
