using System.Text.Json.Nodes;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;

namespace Elarion.Agents.Independent;

/// <summary><see cref="IAgentOccasions"/> on the tables of the independent agents, in the caller's transaction (ADR-0328).</summary>
/// <remarks>
/// It writes to a task of each agent that hears the occasion in the order of the agents' ids, so two announcements for one key
/// never wait for each other in a circle (FR-015).
/// </remarks>
internal sealed class SqlAgentOccasions(
    ISqlSession session,
    IUnitOfWork unitOfWork,
    AgentsOptions options,
    AgentAccounts accounts,
    AgentTaskMessages messages,
    TimeProvider time) : IAgentOccasions {
    /// <summary>How many texts a task keeps, the latest ones (FR-014).</summary>
    public const int MaxTexts = 20;

    /// <inheritdoc />
    public async ValueTask<OccasionAnnouncement> AnnounceAsync(string occasion, string key, string text,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(occasion);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(text);
        if (options.Independent?.Occasion(occasion) is not { } declared)
            throw new ArgumentException(
                $"The host declares no occasion '{occasion}': add it with IndependentAgents(independent => independent.Occasion(…)).",
                nameof(occasion));
        if (key.Length is 0 or > IAgentOccasions.MaxKeyLength)
            throw new ArgumentException(
                $"A key names what the occasion is about, with 1 to {IAgentOccasions.MaxKeyLength} characters; this one has {key.Length}.",
                nameof(key));
        if (text.Length > IAgentOccasions.MaxTextLength)
            throw new ArgumentException(
                $"A text has up to {IAgentOccasions.MaxTextLength} characters; this one has {text.Length}.", nameof(text));
        if (!accounts.Enabled) return OccasionAnnouncement.Unheard;

        var agents = await session.QueryAsync<IndependentAgentRow>(
                $"""
                 SELECT {IndependentAgentRow.Columns} FROM elarion_independent_agents
                 WHERE is_on AND NOT ({occasion} = ANY(muted_occasions))
                 ORDER BY service_account_id
                 """, ct)
            .ConfigureAwait(false);
        if (agents.Count == 0) return OccasionAnnouncement.Unheard;

        var hearing = new List<IndependentAgentRow>();
        foreach (var agent in agents)
            if (await accounts.SignInAsync(agent.ServiceAccountId, null, ct).ConfigureAwait(false) is { } principal
                && await accounts.AskAsync(principal, checker => checker.Holds(declared.Permission)).ConfigureAwait(false))
                hearing.Add(agent);
        if (hearing.Count == 0) return OccasionAnnouncement.Unheard;

        // FR-024: no agent hears of what follows from a task of its own, also through tasks of others.
        var cause = AgentTaskTelemetry.PossibleTask() is { } possible
            ? await session.QueryFirstOrDefaultAsync<AgentTaskCause>(
                $"SELECT {AgentTaskCause.Columns} FROM elarion_agent_tasks WHERE id = {possible}", ct).ConfigureAwait(false)
            : null;
        Guid[] causedBy = cause?.Chain ?? [];
        var themselves = hearing.Select(static agent => agent.ServiceAccountId).Where(id => causedBy.Contains(id)).ToArray();
        hearing.RemoveAll(agent => themselves.Contains(agent.ServiceAccountId));
        if (hearing.Count == 0) return new OccasionAnnouncement { CausedByThemselves = themselves };

        var now = time.GetUtcNow();
        var added = AgentTaskTexts.Write([new AgentTaskText(occasion, text, now)]);
        var tasks = new List<AnnouncedAgentTask>(hearing.Count);
        await using var unit = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        foreach (var agent in hearing) {
            var id = Guid.CreateVersion7(now);
            Guid[] chain = [agent.ServiceAccountId, .. causedBy];
            var written = await session.QueryFirstOrDefaultAsync<AgentTaskId>(
                    $"""
                     INSERT INTO elarion_agent_tasks AS t (id, service_account_id, woken_by, task_key, texts, texts_left_out,
                         follows_from, chain, times_turned_off, state, attempt, stop_asked, given_at, input_tokens, output_tokens, ran_ms)
                     VALUES ({id}, {agent.ServiceAccountId}, {AgentWokenBy.Occasion}, {key}, {added}::jsonb, 0,
                         {cause?.Id}, {SqlArray.Of(chain)}, {agent.TimesTurnedOff}, {AgentTaskStates.Waiting}, 0, false, {now}, 0, 0, 0)
                     ON CONFLICT (service_account_id, woken_by, task_key) WHERE state = 'waiting' AND woken_by <> 'person'
                     DO UPDATE SET
                         texts = (SELECT jsonb_agg(kept.one ORDER BY kept.place) FROM (
                             SELECT one, place FROM jsonb_array_elements(t.texts || excluded.texts) WITH ORDINALITY AS e (one, place)
                             ORDER BY place DESC LIMIT {MaxTexts}) AS kept),
                         texts_left_out = t.texts_left_out + greatest(jsonb_array_length(t.texts) + 1 - {MaxTexts}, 0),
                         follows_from = coalesce(t.follows_from, excluded.follows_from),
                         chain = ARRAY(SELECT unnest(t.chain) INTERSECT SELECT unnest(excluded.chain))
                     RETURNING id
                     """, ct)
                .ConfigureAwait(false);
            // Sent also for a task that waits already: it may wait without a message for the task before it.
            await messages.SendAsync(written!.Id, now, ct).ConfigureAwait(false);
            tasks.Add(new AnnouncedAgentTask(agent.ServiceAccountId, written.Id, written.Id == id));
        }

        await unit.CommitAsync(ct).ConfigureAwait(false);
        return new OccasionAnnouncement { Tasks = tasks, CausedByThemselves = themselves };
    }
}

/// <summary>The JSON of <c>elarion_agent_tasks.texts</c>.</summary>
internal static class AgentTaskTexts {
    /// <summary>Writes the texts.</summary>
    public static string Write(IEnumerable<AgentTaskText> texts) {
        var array = new JsonArray();
        foreach (var text in texts)
            array.Add((JsonNode)new JsonObject {
                ["occasion"] = text.Occasion, ["text"] = text.Text, ["at"] = text.At.ToString("O")
            });
        return array.ToJsonString();
    }

    /// <summary>Reads the texts, in the order they came.</summary>
    public static IReadOnlyList<AgentTaskText> Read(string json) {
        return JsonNode.Parse(json)!.AsArray().Select(static node => new AgentTaskText(
            (string?)node!["occasion"], (string)node["text"]!,
            DateTimeOffset.Parse((string)node["at"]!, System.Globalization.CultureInfo.InvariantCulture))).ToArray();
    }
}
