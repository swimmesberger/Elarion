using Elarion.Abstractions.Identity;

namespace Elarion.Abstractions.Agents;

/// <summary>What the current caller says about the task of an independent agent (ADR-0328).</summary>
public static class AgentTaskCurrentUserExtensions {
    /// <summary>The claim that names the task an operation is called in.</summary>
    public const string AgentTaskClaimType = "elarion:agent_task";

    /// <summary>
    /// The task of the independent agent that called the operation, or <see langword="null"/> for every other caller. Keep it
    /// beside what the operation writes, so a person finds out why it exists; allow or refuse nothing by it.
    /// </summary>
    /// <param name="user">The caller.</param>
    /// <example>
    /// <code>
    /// draft.CreatedBy = user.UserId;                // the agent's service account, or a person
    /// draft.AgentTaskId = user.GetAgentTaskId();    // null for a person
    /// </code>
    /// </example>
    public static Guid? GetAgentTaskId(this ICurrentUser user) {
        ArgumentNullException.ThrowIfNull(user);
        return Guid.TryParse(user.GetClaimValues(AgentTaskClaimType).FirstOrDefault(), out var id) ? id : null;
    }
}
