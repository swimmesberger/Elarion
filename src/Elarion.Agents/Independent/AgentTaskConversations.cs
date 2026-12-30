using Elarion.Abstractions.Agents;
using Microsoft.Extensions.Logging;

namespace Elarion.Agents.Independent;

/// <summary>What the runtime keeps of the attempts of a task, which nobody reads after them (FR-031, FR-058).</summary>
internal sealed class AgentTaskConversations(AgentTurnHost host, IAgentSessionStore sessions,
    ILogger<AgentTaskConversations> logger) {
    /// <summary>The id of the conversation of an attempt.</summary>
    public static string IdOf(Guid taskId, int attempt) => $"{taskId:N}-{attempt}";

    /// <summary>
    /// Deletes the conversations of the attempts up to <paramref name="attempts"/>, those of one whose process died included. It
    /// answers whether nothing is left.
    /// </summary>
    public async ValueTask<bool> ForgetAsync(Guid taskId, int attempts, string? store) {
        var kept = store is null ? sessions : sessions.InStore(store);
        try {
            for (var attempt = 1; attempt <= attempts; attempt++) {
                await host.Runtime.ForgetSessionAsync(IdOf(taskId, attempt), CancellationToken.None).ConfigureAwait(false);
                await kept.DeleteAsync(IdOf(taskId, attempt), CancellationToken.None).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex) {
            logger.LogWarning(ex, "A conversation of the agent task {TaskId} could not be deleted; the upkeep tries it again.", taskId);
            return false;
        }
    }
}
