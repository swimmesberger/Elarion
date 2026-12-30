using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Messaging;
using Elarion.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents.Independent;

/// <summary>What a turn leaves for the row of its task.</summary>
internal sealed record AgentTaskOutcome(string State, AppError? Error = null, string? Report = null, string? Model = null,
    long InputTokens = 0, long OutputTokens = 0, TimeSpan Ran = default, bool ConversationIsGone = false);

/// <summary>A limit a task waits for (FR-036).</summary>
internal sealed record AgentTaskWait(string Limit, DateTimeOffset Until);

/// <summary>
/// The statements that decide about a task (plan 0167). Every call runs in the open transaction of the scope's session. The
/// order of the locks is always: agent, then task.
/// </summary>
internal sealed class AgentTaskStore(
    ISqlSession session,
    AgentTaskMessages messages,
    TimeProvider time,
    IServiceProvider services) {
    /// <summary>Reads a task without a lock.</summary>
    public Task<AgentTaskRow?> FindAsync(Guid taskId, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<AgentTaskRow>(
            $"SELECT {AgentTaskRow.Columns} FROM elarion_agent_tasks WHERE id = {taskId}", ct);
    }

    /// <summary>Locks the row of an agent, which every start, switch and change of the agent locks first.</summary>
    public Task<IndependentAgentRow?> LockAgentAsync(Guid serviceAccountId, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
            $"""
             SELECT {IndependentAgentRow.Columns} FROM elarion_independent_agents
             WHERE service_account_id = {serviceAccountId} FOR UPDATE
             """, ct);
    }

    /// <summary>
    /// Whether another task of the agent for the same key, or without one as this one, has started and not ended (FR-016). It
    /// waits for the end of that task when it is being written, and then sees it.
    /// </summary>
    public async ValueTask<bool> IsKeyBusyAsync(AgentTaskRow task, CancellationToken ct) {
        return await session.QueryFirstOrDefaultAsync<AgentTaskId>(
                $"""
                 SELECT id FROM elarion_agent_tasks
                 WHERE service_account_id = {task.ServiceAccountId} AND task_key IS NOT DISTINCT FROM {task.TaskKey}::text
                     AND state = {AgentTaskStates.Running} AND id <> {task.Id}
                 FOR UPDATE
                 """, ct)
            .ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// Locks a task without waiting; <see langword="null"/> when somebody else has it, such as an announcement whose transaction
    /// is open.
    /// </summary>
    public Task<AgentTaskRow?> TryLockAsync(Guid taskId, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<AgentTaskRow>(
            $"SELECT {AgentTaskRow.Columns} FROM elarion_agent_tasks WHERE id = {taskId} FOR UPDATE SKIP LOCKED", ct);
    }

    /// <summary>
    /// Raises the attempt, after which the one before cannot record a call any more (FR-034); <see langword="null"/> when the
    /// message is another worker's now.
    /// </summary>
    public Task<AgentTaskRow?> BeginAttemptAsync(AgentTaskRow task, string sessionId, string instructions,
        IReadOnlyList<AgentTaskText> texts, MessageHold hold, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<AgentTaskRow>(
            $"""
             UPDATE elarion_agent_tasks
             SET state = {AgentTaskStates.Running}, attempt = attempt + 1, started_at = coalesce(started_at, {time.GetUtcNow()}),
                 waits_for = NULL, waits_until = NULL, session_id = {sessionId}, instructions = {instructions}, texts = {AgentTaskTexts.Write(texts)}::jsonb
             WHERE id = {task.Id} AND {hold.UntilCommit}
             RETURNING {AgentTaskRow.Columns}
             """, ct);
    }

    /// <summary>The task the current work follows from, or <see langword="null"/> (FR-024, FR-025).</summary>
    public async ValueTask<AgentTaskCause?> FindCauseAsync(CancellationToken ct) {
        return AgentTaskTelemetry.PossibleTask() is { } possible
            ? await session.QueryFirstOrDefaultAsync<AgentTaskCause>(
                $"SELECT {AgentTaskCause.Columns} FROM elarion_agent_tasks WHERE id = {possible}", ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>Gives an agent the task of its schedule, unless one waits, and sends its message (FR-021).</summary>
    public async ValueTask AddScheduledAsync(Guid serviceAccountId, CancellationToken ct) {
        var last = await session.QueryValuesAsync<DateTimeOffset>(
                $"""
                 SELECT started_at FROM elarion_agent_tasks
                 WHERE service_account_id = {serviceAccountId} AND woken_by = {AgentWokenBy.Schedule}
                     AND state = {AgentTaskStates.Completed}
                 ORDER BY started_at DESC LIMIT 1
                 """, ct)
            .ConfigureAwait(false);
        await AddAsync(serviceAccountId, AgentWokenBy.Schedule, null, null, [
            new AgentTaskText(null, last is [var started]
                ? $"Your schedule woke you. The last time it did and you came to an end, you started at {started.ToUniversalTime():u}."
                : "Your schedule woke you, for the first time that is known.", time.GetUtcNow())
        ], 0, null, ct).ConfigureAwait(false);
    }

    /// <summary>Gives an agent a task that no occasion led to; <see langword="null"/> when one of its schedule waits already.</summary>
    public async ValueTask<Guid?> AddAsync(Guid serviceAccountId, string wokenBy, string? ranBy, string? key,
        IReadOnlyList<AgentTaskText> texts, int textsLeftOut, AgentTaskCause? cause, CancellationToken ct) {
        var now = time.GetUtcNow();
        var id = Guid.CreateVersion7(now);
        Guid[] chain = [serviceAccountId, .. cause?.Chain ?? []];
        var written = await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_agent_tasks (id, service_account_id, woken_by, ran_by, task_key, texts, texts_left_out, follows_from,
                     chain, times_turned_off, state, attempt, stop_asked, given_at, input_tokens, output_tokens, ran_ms)
                 SELECT {id}, service_account_id, {wokenBy}, {ranBy}, {key}, {AgentTaskTexts.Write(texts)}::jsonb,
                     {textsLeftOut}, {cause?.Id}, {SqlArray.Of(chain)}, times_turned_off, {AgentTaskStates.Waiting}, 0, false, {now}, 0, 0, 0
                 FROM elarion_independent_agents WHERE service_account_id = {serviceAccountId}
                 ON CONFLICT (service_account_id, woken_by, task_key) WHERE state = 'waiting' AND woken_by <> 'person' DO NOTHING
                 """, ct)
            .ConfigureAwait(false);
        if (written == 0) return null;

        await messages.SendAsync(id, now, ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>Writes the next time of an agent's schedule.</summary>
    public async ValueTask SetNextAsync(Guid serviceAccountId, DateTimeOffset? next, CancellationToken ct) {
        await session.ExecuteAsync(
            $"UPDATE elarion_independent_agents SET next_at = {next} WHERE service_account_id = {serviceAccountId}", ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The limit a task has to wait for, under the lock of its agent's row, so two starts never take one place (FR-035, FR-036).
    /// </summary>
    public async ValueTask<AgentTaskWait?> FindLimitAsync(AgentTaskRow task, IndependentAgentLimits limits, CancellationToken ct) {
        var ofDay = await FindLimitAsync(task, AgentTaskLimits.PerDay, limits.TasksPerDay, SqlStatement.Empty, ct).ConfigureAwait(false);
        var ofKey = task.TaskKey is { } key
            ? await FindLimitAsync(task, AgentTaskLimits.PerKey, limits.TasksPerKeyAndDay, new SqlStatement($" AND task_key = {key}"), ct)
                .ConfigureAwait(false)
            : null;
        return ofKey is null || ofDay?.Until > ofKey.Until ? ofDay : ofKey;
    }

    private async ValueTask<AgentTaskWait?> FindLimitAsync(AgentTaskRow task, string limit, int most, SqlStatement also,
        CancellationToken ct) {
        var window = TimeSpan.FromDays(1);
        var starts = await session.QueryValuesAsync<DateTimeOffset>(
                $"""
                 SELECT started_at FROM elarion_agent_tasks
                 WHERE service_account_id = {task.ServiceAccountId} AND started_at > {time.GetUtcNow() - window}{also}
                 ORDER BY started_at DESC LIMIT {most}
                 """, ct)
            .ConfigureAwait(false);
        if (starts.Count < most) return null;

        // Its place in the line: each task ahead of it takes one place that comes free, the oldest first.
        var ahead = await session.QueryValueAsync<long>(
                $"""
                 SELECT count(*) FROM elarion_agent_tasks
                 WHERE service_account_id = {task.ServiceAccountId} AND state = {AgentTaskStates.Waiting} AND waits_for = {limit}
                     AND (given_at, id) < ({task.GivenAt}, {task.Id}){also}
                 """, ct)
            .ConfigureAwait(false);
        return new AgentTaskWait(limit, starts[(int)Math.Max(0, most - 1 - ahead)] + window);
    }

    /// <summary>Lets a task wait for a limit, or for its expiry when that is first, and says for which until when.</summary>
    public async ValueTask WaitAsync(AgentTaskRow task, AgentTaskWait wait, DateTimeOffset expires, CancellationToken ct) {
        await session.ExecuteAsync(
            $"UPDATE elarion_agent_tasks SET waits_for = {wait.Limit}, waits_until = {wait.Until} WHERE id = {task.Id}", ct)
            .ConfigureAwait(false);
        await messages.SendAsync(task.Id, wait.Until < expires ? wait.Until : expires, ct).ConfigureAwait(false);
    }

    /// <summary>Keeps what a failed attempt used of a task that is tried again.</summary>
    public async ValueTask KeepUsageAsync(AgentTaskRow task, AgentTaskOutcome outcome, MessageHold hold, CancellationToken ct) {
        await session.ExecuteAsync(
                $"""
                 UPDATE elarion_agent_tasks
                 SET input_tokens = input_tokens + {outcome.InputTokens}, output_tokens = output_tokens + {outcome.OutputTokens},
                     ran_ms = ran_ms + {(long)outcome.Ran.TotalMilliseconds},
                     session_id = CASE WHEN {outcome.ConversationIsGone} THEN NULL ELSE session_id END
                 WHERE id = {task.Id} AND attempt = {task.Attempt} AND {hold.UntilCommit}
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Whether an attempt of the task began a command that was not refused, so it must not run again (FR-033).</summary>
    public async ValueTask<bool> HasBegunCommandAsync(Guid taskId, CancellationToken ct) {
        return await session.QueryValueAsync<bool>(
                $"""
                 SELECT EXISTS (SELECT 1 FROM elarion_agent_task_steps
                     WHERE task_id = {taskId} AND kind = {AgentStepKinds.Command} AND NOT refused)
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Ends an open task, tells of its end (FR-056), and makes the task go on that waits for its key. It answers whether the task
    /// was open.
    /// </summary>
    /// <param name="task">The task.</param>
    /// <param name="outcome">How it ended.</param>
    /// <param name="also">A further condition, such as that the message is still this worker's.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<bool> EndAsync(AgentTaskRow task, AgentTaskOutcome outcome, SqlStatement also, CancellationToken ct) {
        var ended = await session.ExecuteAsync(
                $"""
                 UPDATE elarion_agent_tasks
                 SET state = {outcome.State}, ended_at = {time.GetUtcNow()}, report = {outcome.Report},
                     error_code = {outcome.Error?.Code}, error_message = {outcome.Error?.Message}, model = {outcome.Model},
                     input_tokens = input_tokens + {outcome.InputTokens}, output_tokens = output_tokens + {outcome.OutputTokens},
                     ran_ms = ran_ms + {(long)outcome.Ran.TotalMilliseconds}, waits_for = NULL, waits_until = NULL,
                     session_id = CASE WHEN {outcome.ConversationIsGone} THEN NULL ELSE session_id END
                 WHERE id = {task.Id} AND ended_at IS NULL{also}
                 """, ct)
            .ConfigureAwait(false);
        if (ended == 0) return false;

        if (services.GetService<IIntegrationEventBus>() is { } events) {
            // What a consumer of the end does follows from the task, whichever way it ended.
            using var trace = AgentTaskTelemetry.Enter(AgentTaskTelemetry.TraceOf(task.Id));
            await events.PublishAsync(new AgentTaskEnded {
                ServiceAccountId = task.ServiceAccountId, TaskId = task.Id, State = AgentTaskStates.Of(outcome.State),
                ErrorCode = outcome.Error?.Code,
                ResponsibleUserId = await session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                    $"""
                     SELECT {IndependentAgentRow.Columns} FROM elarion_independent_agents
                     WHERE service_account_id = {task.ServiceAccountId}
                     """, ct).ConfigureAwait(false) is { } agent ? agent.ResponsibleUserId : null
            }, ct).ConfigureAwait(false);
        }

        // After the row is written: a start of the next one locked this row first and saw it open, or sees it ended.
        var next = await session.QueryFirstOrDefaultAsync<AgentTaskId>(
                $"""
                 SELECT id FROM elarion_agent_tasks
                 WHERE service_account_id = {task.ServiceAccountId} AND task_key IS NOT DISTINCT FROM {task.TaskKey}::text
                     AND state = {AgentTaskStates.Waiting}
                 ORDER BY given_at, id LIMIT 1
                 """, ct)
            .ConfigureAwait(false);
        if (next is not null) await messages.SendAsync(next.Id, time.GetUtcNow(), ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Ends what waits of an agent and asks what runs to stop, under the lock of the agent's row (FR-043, FR-044).
    /// </summary>
    public async ValueTask StopAllAsync(Guid serviceAccountId, CancellationToken ct) {
        // An attempt that records a call holds the row until it did, so none is recorded after this.
        await session.ExecuteAsync(
                $"""
                 UPDATE elarion_agent_tasks SET stop_asked = true
                 WHERE service_account_id = {serviceAccountId} AND state = {AgentTaskStates.Running} AND NOT stop_asked
                 """, ct)
            .ConfigureAwait(false);
        var waiting = await session.QueryAsync<AgentTaskRow>(
                $"""
                 SELECT {AgentTaskRow.Columns} FROM elarion_agent_tasks
                 WHERE service_account_id = {serviceAccountId} AND state = {AgentTaskStates.Waiting}
                 ORDER BY id FOR UPDATE
                 """, ct)
            .ConfigureAwait(false);
        foreach (var task in waiting)
            await EndAsync(task, new AgentTaskOutcome(AgentTaskStates.Cancelled, AgentTaskErrors.Cancelled("The agent was turned off.")),
                SqlStatement.Empty, ct).ConfigureAwait(false);
    }

    /// <summary>Ends one task that waits, or asks it to stop when it runs, under the lock of its agent's row (FR-043).</summary>
    public async ValueTask StopAsync(Guid taskId, CancellationToken ct) {
        var task = await session.QueryFirstOrDefaultAsync<AgentTaskRow>(
            $"SELECT {AgentTaskRow.Columns} FROM elarion_agent_tasks WHERE id = {taskId} FOR UPDATE", ct).ConfigureAwait(false);
        if (task is not { IsOpen: true }) return;

        if (task.State == AgentTaskStates.Running)
            await session.ExecuteAsync($"UPDATE elarion_agent_tasks SET stop_asked = true WHERE id = {taskId}", ct).ConfigureAwait(false);
        else
            await EndAsync(task, new AgentTaskOutcome(AgentTaskStates.Cancelled, AgentTaskErrors.Cancelled("Somebody cancelled the task.")),
                SqlStatement.Empty, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The end of a message that no start saw to its end: its worker was lost too often, or each start threw. The task ends with
    /// it, so no key falls silent.
    /// </summary>
    public async ValueTask MessageEndedAsync(Abstractions.Queues.MessageEnd end, CancellationToken ct) {
        if (end.Outcome is not (Abstractions.Queues.MessageOutcome.Dead or Abstractions.Queues.MessageOutcome.WorkerLost)) return;
        if (await FindAsync(Guid.Parse(end.Key!), ct).ConfigureAwait(false) is not { IsOpen: true } task) return;

        var begun = await HasBegunCommandAsync(task.Id, ct).ConfigureAwait(false);
        await EndAsync(task, begun
            ? new AgentTaskOutcome(AgentTaskStates.Interrupted, AgentTaskErrors.WasInterrupted)
            : new AgentTaskOutcome(AgentTaskStates.Failed,
                AppError.Internal(end.Error?.Message ?? "The task could not be started.", AgentTaskErrors.NotStarted)),
            SqlStatement.Empty, ct).ConfigureAwait(false);
    }
}

/// <summary>The kinds of a call as <c>elarion_agent_task_steps.kind</c> keeps them.</summary>
internal static class AgentStepKinds {
    public const string Query = "query";
    public const string Preview = "preview";
    public const string Command = "command";

    public static string Of(AgentCallKind kind) {
        return kind switch { AgentCallKind.Query => Query, AgentCallKind.Preview => Preview, _ => Command };
    }
}

/// <summary>The limits as <c>elarion_agent_tasks.waits_for</c> keeps them.</summary>
internal static class AgentTaskLimits {
    public const string PerDay = "tasks_per_day";
    public const string PerKey = "tasks_per_key";
}

/// <summary>The errors a task ends with, and what the model reads of a call that did not run.</summary>
internal static class AgentTaskErrors {
    public const string NotStarted = "agents.task_not_started";
    public const string TurnFailed = "agents.turn_failed";
    public const string Interrupted = "agents.interrupted";
    public const string NeedsPerson = "agents.needs_person";
    public const string Stopped = "agents.stopped";
    public const string Expired = "agents.expired";
    public const string TokenLimit = "agents.token_limit";
    public const string TimeLimit = "agents.time_limit";

    public static readonly AppError WasInterrupted = AppError.Internal(
        "The process went away after the agent began a command, so nobody knows how far that came. Look at what the task did "
        + "before you repeat it.", Interrupted);

    public static AppError Cancelled(string reason) => AppError.Conflict(reason, Stopped);
}
