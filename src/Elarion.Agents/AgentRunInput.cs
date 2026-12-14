using System.Text.Json;
using AGUI.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;

namespace Elarion.Agents;

/// <summary>
/// The codes an agent run ends with when the client misuses the protocol (ADR-0211), each on <c>RUN_ERROR</c>. Other
/// failures keep the <c>agents.*</c> and <c>agent.*</c> codes.
/// </summary>
public static class AgentRunErrors {
    /// <summary>The body is not an AG-UI <c>RunAgentInput</c> with a thread id; refused before the stream.</summary>
    public const string InvalidInput = "agui.invalid_input";

    /// <summary>A run that resumes nothing carries no user message.</summary>
    public const string NoUserMessage = "agui.no_user_message";

    /// <summary>The user message carries a part other than text (an image, audio, a document).</summary>
    public const string UnsupportedContent = "agui.unsupported_content";

    /// <summary>A message was sent while the thread waits for answers to its interrupts.</summary>
    public const string InterruptsPending = "agui.interrupts_pending";

    /// <summary>A resume was sent while nothing waits.</summary>
    public const string NothingToResume = "agui.nothing_to_resume";

    /// <summary>A resume names an interrupt that is not open.</summary>
    public const string UnknownInterrupt = "agui.unknown_interrupt";

    /// <summary>A resume leaves an open interrupt unanswered.</summary>
    public const string ResumeIncomplete = "agui.resume_incomplete";

    /// <summary>A resume entry's status or payload does not answer its interrupt.</summary>
    public const string InvalidResume = "agui.invalid_resume";

    /// <summary>An approval's resume carries <c>editedArgs</c>, which Elarion does not take.</summary>
    public const string EditedArgumentsUnsupported = "agui.edited_arguments_unsupported";

    /// <summary>Another run already reads the thread's turn.</summary>
    public const string RunAttached = "agui.run_attached";
}

/// <summary>The checked session read: the session, its transcript and the interrupts its turn waits on.</summary>
public sealed record AgentSessionThread {
    /// <summary>The session.</summary>
    public required AgentSession Session { get; init; }

    /// <summary>The transcript, AG-UI messages in AG-UI's JSON.</summary>
    public required IReadOnlyList<JsonElement> Messages { get; init; }

    /// <summary>The open interrupts, in AG-UI's JSON; a run's resume must answer each of them.</summary>
    public required IReadOnlyList<JsonElement> Interrupts { get; init; }
}

/// <summary>What a run reads of its <see cref="RunAgentInput"/> (FR-024, FR-025, FR-026).</summary>
internal static class AgentRunInput {
    /// <summary>
    /// The newest user message's text and id. Every other message (whatever its role), the client's tools,
    /// <c>context</c>, <c>state</c> and <c>forwardedProps</c> are ignored: the server owns the conversation, and clients
    /// send their copy of it on every run.
    /// </summary>
    public static Result<(string Text, string MessageId)> Message(RunAgentInput input) {
        if (input.Messages.LastOrDefault(static m => m is AGUIUserMessage) is not AGUIUserMessage last)
            return AppError.Validation("The run carries no user message to send.", AgentRunErrors.NoUserMessage);

        string text;
        if (last.Content.IsText)
            text = last.Content.Value as string ?? "";
        else {
            var parts = last.Content.ToArray();
            if (parts.FirstOrDefault(static part => part is not AGUITextInputContent) is { } other)
                return AppError.Validation($"The user message carries a '{other.Type}' part; only text is taken.",
                    AgentRunErrors.UnsupportedContent);
            text = string.Join("\n", parts.OfType<AGUITextInputContent>().Select(static part => part.Text));
        }

        if (text.Length == 0)
            return AppError.Validation("The user message is empty.", AgentRunErrors.NoUserMessage);
        return (text, last.Id is { Length: > 0 } id ? id : Guid.CreateVersion7().ToString("N"));
    }

    /// <summary>
    /// Checks a resume against the open interrupts, whole: every open interrupt answered, no other named, each entry's
    /// status and payload fit for its interrupt, none expired. Nothing acts unless all of it holds.
    /// </summary>
    public static Result<IReadOnlyList<(AgentInterruptOpened Interrupt, AgentResumeAnswer Answer)>> CheckResume(
        IReadOnlyList<AgentInterruptOpened> open, IList<AGUIResume> resume, DateTimeOffset now) {
        var byId = open.ToDictionary(static o => o.InterruptId, StringComparer.Ordinal);
        var answers = new List<(AgentInterruptOpened, AgentResumeAnswer)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in resume) {
            if (!byId.TryGetValue(entry.InterruptId, out var interrupt))
                return AppError.Validation($"The resume names '{entry.InterruptId}', which is not an open interrupt.",
                    AgentRunErrors.UnknownInterrupt);
            if (!seen.Add(entry.InterruptId))
                return AppError.Validation($"The resume answers '{entry.InterruptId}' twice.", AgentRunErrors.InvalidResume);
            if (interrupt.ExpiresAt <= now)
                return AppError.Conflict($"The interrupt '{entry.InterruptId}' expired; the turn was cancelled.",
                    AgentRuns.InterruptExpired);

            var answer = Check(interrupt, entry);
            if (!answer.IsSuccess)
                return answer.Error;
            answers.Add((interrupt, answer.Value));
        }

        if (open.FirstOrDefault(o => !seen.Contains(o.InterruptId)) is { } missing)
            return AppError.Validation($"The resume does not answer the interrupt '{missing.InterruptId}'.",
                AgentRunErrors.ResumeIncomplete);
        return answers;
    }

    private static Result<AgentResumeAnswer> Check(AgentInterruptOpened interrupt, AGUIResume entry) {
        if (entry.Status == ResumeStatus.Cancelled)
            return new AgentResumeAnswer(false, null);
        if (entry.Status != ResumeStatus.Resolved)
            return Invalid(entry, $"its status '{entry.Status}' is neither resolved nor cancelled");
        if (entry.Payload is not { ValueKind: JsonValueKind.Object } payload)
            return Invalid(entry, "a resolved entry needs an object payload");

        switch (interrupt) {
            case AgentApprovalRequested:
                if (Has(payload, "editedArgs"))
                    return AppError.Validation(
                        $"The resume of '{entry.InterruptId}' edits the call's arguments; approve or decline the call " +
                        "as the model made it.", AgentRunErrors.EditedArgumentsUnsupported);
                if (!payload.TryGetProperty("approved", out var approved) ||
                    approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Invalid(entry, "an approval needs a boolean 'approved'");
                if (payload.TryGetProperty("reason", out var reason) && reason.ValueKind is not JsonValueKind.Null &&
                    (reason.ValueKind is not JsonValueKind.String || reason.GetString()!.Length > AgentRunEvents.MaxReasonLength))
                    return Invalid(entry, $"'reason' must be a string of at most {AgentRunEvents.MaxReasonLength} characters");
                break;
            case AgentDecisionRequired decision:
                if (decision.PerItem) {
                    if (!payload.TryGetProperty("answers", out var list) || list.ValueKind is not JsonValueKind.Array ||
                        list.GetArrayLength() == 0)
                        return Invalid(entry, "a per-item decision needs a non-empty 'answers' array");
                    foreach (var item in list.EnumerateArray())
                        if (item.ValueKind is not JsonValueKind.Object ||
                            !item.TryGetProperty("item", out var key) || key.ValueKind is not JsonValueKind.String ||
                            !IsOption(decision, item))
                            return Invalid(entry, "each answer needs an 'item' and one of the declared options");
                }
                else if (!IsOption(decision, payload))
                    return Invalid(entry, $"'option' must be one of: {string.Join(", ", decision.Options)}");

                break;
            case AgentQuestionAsked question:
                if (question.ResponseSchema.ValueKind is JsonValueKind.Object &&
                    question.ResponseSchema.TryGetProperty("required", out var required) &&
                    required.ValueKind is JsonValueKind.Array)
                    foreach (var name in required.EnumerateArray())
                        if (name.ValueKind is JsonValueKind.String && !Has(payload, name.GetString()!))
                            return Invalid(entry, $"the answer lacks '{name.GetString()}'");
                break;
        }

        return new AgentResumeAnswer(true, payload.Clone());
    }

    private static bool IsOption(AgentDecisionRequired decision, JsonElement value) {
        return value.TryGetProperty("option", out var option) && option.ValueKind is JsonValueKind.String &&
               decision.Options.Contains(option.GetString()!, StringComparer.Ordinal);
    }

    private static bool Has(JsonElement payload, string name) {
        return payload.TryGetProperty(name, out var value) && value.ValueKind is not JsonValueKind.Undefined;
    }

    private static AppError Invalid(AGUIResume entry, string why) {
        return AppError.Validation($"The resume entry for '{entry.InterruptId}' is not an answer: {why}.",
            AgentRunErrors.InvalidResume);
    }
}
