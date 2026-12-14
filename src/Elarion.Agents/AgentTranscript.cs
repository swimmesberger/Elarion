using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AGUI.Abstractions;
using Elarion.Abstractions.Agents;

namespace Elarion.Agents;

/// <summary>
/// An agent session's transcript (ADR-0211): the conversation as the user saw it, AG-UI messages appended one per line
/// to <see cref="Path"/> among the session's files as a run streams, read back when the session is read.
/// </summary>
/// <remarks>
/// The file is outside the roots the runtime addresses, so the runtime neither reads nor writes it. It is what the user
/// saw, not what the model reads after compaction.
/// </remarks>
internal static class AgentTranscript {
    /// <summary>The transcript's path among the session's files.</summary>
    public const string Path = "elarion/transcript.jsonl";

    public static async ValueTask AppendAsync(IAgentSessionStore store, string sessionId,
        IReadOnlyCollection<AGUIMessage> messages, CancellationToken ct) {
        if (messages.Count == 0)
            return;

        var lines = new StringBuilder();
        foreach (var message in messages)
            lines.Append(JsonSerializer.Serialize(message, AGUIJsonSerializerContext.Default.AGUIMessage)).Append('\n');
        await store.WriteFileAsync(sessionId, Path, lines.ToString(), append: true, ct).ConfigureAwait(false);
    }

    /// <summary>The transcript's messages, in AG-UI's JSON; empty for a session without one.</summary>
    public static async ValueTask<IReadOnlyList<JsonElement>> ReadAsync(IAgentSessionStore store, string sessionId,
        CancellationToken ct) {
        var file = await store.GetFileAsync(sessionId, Path, ct).ConfigureAwait(false);
        if (file is not { IsDirectory: false, Content: { } content })
            return [];

        var messages = new List<JsonElement>();
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            using var document = JsonDocument.Parse(line);
            messages.Add(document.RootElement.Clone());
        }

        return messages;
    }

    /// <summary>
    /// Records the tool calls a cancelled turn left open as not run, so a reloaded thread shows each call with an
    /// outcome and the next run starts from a closed conversation.
    /// </summary>
    public static ValueTask RecordNotRunAsync(IAgentSessionStore store, string sessionId,
        IReadOnlyList<AgentInterruptOpened> open, string code, IReadOnlySet<string> finished, CancellationToken ct) {
        var calls = open.Select(static interrupt => interrupt.ToolCallId).OfType<string>()
            .Where(id => !finished.Contains(id)).Distinct(StringComparer.Ordinal).ToArray();
        var content = new JsonObject {
            ["error"] = new JsonObject {
                ["code"] = code,
                ["message"] = code == AgentRuns.InterruptExpired
                    ? "Nobody answered in time; the turn was cancelled and nothing ran."
                    : "The turn was cancelled; nothing ran."
            }
        }.ToJsonString();
        return AppendAsync(store, sessionId, calls.Select(id => (AGUIMessage)new AGUIToolMessage {
            Id = AgentRunEvents.ResultMessageId(id), ToolCallId = id, Content = new AGUIContent(content), Error = code
        }).ToArray(), ct);
    }
}
