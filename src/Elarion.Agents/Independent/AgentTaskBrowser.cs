using Elarion.Abstractions.Paging;
using Elarion.Agents.Independent.Operations;
using Elarion.AppPasswords;
using Elarion.Paging;
using Elarion.Sql;

namespace Elarion.Agents.Independent;

/// <summary>A task as the operations list it.</summary>
[SqlRecord("elarion_agent_tasks")]
internal sealed partial record AgentTaskListRow {
    /// <summary>The task.</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    public required Guid ServiceAccountId { get; init; }

    public required string WokenBy { get; init; }

    public string? RanBy { get; init; }

    public string? TaskKey { get; init; }

    public required string Texts { get; init; }

    public required int TextsLeftOut { get; init; }

    public Guid? FollowsFrom { get; init; }

    public required string State { get; init; }

    public required int Attempt { get; init; }

    public string? WaitsFor { get; init; }

    public DateTimeOffset? WaitsUntil { get; init; }

    public required DateTimeOffset GivenAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public string? Model { get; init; }

    public required long InputTokens { get; init; }

    public required long OutputTokens { get; init; }

    public required long RanMs { get; init; }

    /// <summary>The columns, for a <c>SELECT</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(AgentTaskListRowSqlMapper.Columns.All);
}

/// <summary>What only the read of one task needs.</summary>
[SqlRecord]
internal sealed partial record AgentTaskWords {
    /// <summary>The instructions it ran with.</summary>
    public string? Instructions { get; init; }

    /// <summary>What the agent reports.</summary>
    public string? Report { get; init; }
}

/// <summary>A call of a task as <c>elarion_agent_task_steps</c> keeps it.</summary>
[SqlRecord("elarion_agent_task_steps")]
internal sealed partial record AgentTaskStepRow {
    public required string Operation { get; init; }

    public required string Kind { get; init; }

    public required int Attempt { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? ErrorCode { get; init; }

    public required bool Refused { get; init; }

    /// <summary>The columns, for a <c>SELECT</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(AgentTaskStepRowSqlMapper.Columns.All);
}

/// <summary>What the operations read of the tasks (spec 0167, FR-051 to FR-054).</summary>
/// <remarks>Newest first is by id: a task's id is a version 7 GUID made when it was given.</remarks>
internal sealed class AgentTaskBrowser(ISqlSession session, IServiceAccounts accounts) {
    private static readonly SqlSortMap<AgentTaskListRow> NewestFirst = SqlSortMap<AgentTaskListRow>
        .CreateBuilder("newest", AgentTaskListRow.SortBy.Id, SortDirection.Descending)
        .Build();

    // FR-053: from the commands that succeeded, never from what the model says.
    private static readonly SqlStatement ASuccessfulCommand = new(
        $"s.kind = {AgentStepKinds.Command} AND s.ended_at IS NOT NULL AND s.error_code IS NULL AND NOT s.refused");

    /// <summary>One page of the tasks that match, newest first.</summary>
    /// <exception cref="MalformedCursorException">The request's cursor is not one of this list.</exception>
    public async ValueTask<AgentTaskPage> ListAsync(ListAgentTasks query, CancellationToken ct) {
        var where = new List<SqlStatement>();
        if (query.ServiceAccountId is { } agent) where.Add(new SqlStatement($" AND service_account_id = {agent}"));
        if (query.State is { } state) where.Add(new SqlStatement($" AND state = {AgentTaskStates.Of(state)}"));
        if (query.Key is { } key) where.Add(new SqlStatement($" AND task_key = {key}"));
        if (query.GivenFrom is { } from) where.Add(new SqlStatement($" AND given_at >= {from}"));
        if (query.GivenBefore is { } before) where.Add(new SqlStatement($" AND given_at < {before}"));
        if (query.Effect is { } effect) where.Add(Having(effect));
        var matching = where.Aggregate(SqlStatement.Empty, static (all, one) => new SqlStatement($"{all}{one}"));

        var page = await session.QueryKeysetPageAsync(
                $"SELECT {AgentTaskListRow.Columns} FROM elarion_agent_tasks WHERE true{matching}",
                query, NewestFirst, null, IndependentAgentsModule.MaxPageSize, ct)
            .ConfigureAwait(false);
        return new AgentTaskPage {
            Items = await SummariesAsync(page.Items, ct).ConfigureAwait(false), StartCursor = page.StartCursor,
            EndCursor = page.EndCursor, HasNext = page.HasNext, HasPrevious = page.HasPrevious
        };
    }

    /// <summary>One task with its calls, or <see langword="null"/>.</summary>
    public async ValueTask<AgentTaskView?> FindAsync(Guid id, CancellationToken ct) {
        var task = await session.QueryFirstOrDefaultAsync<AgentTaskListRow>(
            $"SELECT {AgentTaskListRow.Columns} FROM elarion_agent_tasks WHERE id = {id}", ct).ConfigureAwait(false);
        if (task is null) return null;

        var words = await session.QueryFirstOrDefaultAsync<AgentTaskWords>(
            $"SELECT instructions, report FROM elarion_agent_tasks WHERE id = {id}", ct).ConfigureAwait(false);
        var steps = await session.QueryAsync<AgentTaskStepRow>(
            $"SELECT {AgentTaskStepRow.Columns} FROM elarion_agent_task_steps WHERE task_id = {id} ORDER BY attempt, number", ct)
            .ConfigureAwait(false);
        return new AgentTaskView {
            Task = (await SummariesAsync([task], ct).ConfigureAwait(false))[0],
            Texts = [
                .. AgentTaskTexts.Read(task.Texts)
                    .Select(static text => new AgentTaskTextView { Occasion = text.Occasion, Text = text.Text, At = text.At })
            ],
            TextsLeftOut = task.TextsLeftOut, RanBy = task.RanBy, FollowsFrom = task.FollowsFrom, Attempts = task.Attempt,
            Instructions = words?.Instructions, Report = words?.Report, ErrorMessage = task.ErrorMessage, Model = task.Model,
            InputTokens = task.InputTokens, OutputTokens = task.OutputTokens, RanSeconds = task.RanMs / 1000d,
            Calls = [
                .. steps.Select(static step => new AgentTaskCallView {
                    Operation = step.Operation, Attempt = step.Attempt, StartedAt = step.StartedAt, EndedAt = step.EndedAt,
                    ErrorCode = step.ErrorCode, WasRefused = step.Refused,
                    Kind = step.Kind switch {
                        AgentStepKinds.Query => AgentTaskCallKind.Query, AgentStepKinds.Preview => AgentTaskCallKind.Preview,
                        _ => AgentTaskCallKind.Command
                    }
                })
            ]
        };
    }

    private static SqlStatement Having(AgentTaskEffect effect) {
        return effect switch {
            AgentTaskEffect.Changed => new SqlStatement(
                $" AND EXISTS (SELECT 1 FROM elarion_agent_task_steps s WHERE s.task_id = elarion_agent_tasks.id AND {ASuccessfulCommand})"),
            AgentTaskEffect.ChangedNothing => new SqlStatement(
                $" AND ended_at IS NOT NULL AND NOT EXISTS (SELECT 1 FROM elarion_agent_task_steps s WHERE s.task_id = elarion_agent_tasks.id AND {ASuccessfulCommand})"),
            _ => new SqlStatement(
                $" AND state IN {(string[])[AgentTaskStates.Failed, AgentTaskStates.Interrupted, AgentTaskStates.Expired]}")
        };
    }

    private async ValueTask<IReadOnlyList<AgentTaskSummary>> SummariesAsync(IReadOnlyList<AgentTaskListRow> tasks, CancellationToken ct) {
        if (tasks.Count == 0) return [];

        var ids = tasks.Select(static task => task.Id).ToArray();
        var changed = (await session.QueryValuesAsync<Guid>(
            $"SELECT DISTINCT s.task_id FROM elarion_agent_task_steps s WHERE s.task_id IN {ids} AND {ASuccessfulCommand}", ct)
            .ConfigureAwait(false)).ToHashSet();
        var reported = (await session.QueryValuesAsync<Guid>(
            $"SELECT id FROM elarion_agent_tasks WHERE id IN {ids} AND report <> ''", ct).ConfigureAwait(false)).ToHashSet();
        var names = (await accounts.ListAsync(ct).ConfigureAwait(false)).ToDictionary(static account => account.Id, static account => account.Name);
        return [
            .. tasks.Select(task => new AgentTaskSummary {
                Id = task.Id, ServiceAccountId = task.ServiceAccountId, AgentName = names.GetValueOrDefault(task.ServiceAccountId),
                WokenBy = task.WokenBy switch {
                    AgentWokenBy.Occasion => AgentTaskWaker.Occasion, AgentWokenBy.Schedule => AgentTaskWaker.Schedule,
                    _ => AgentTaskWaker.Person
                },
                Occasions = [.. AgentTaskTexts.Read(task.Texts).Select(static text => text.Occasion).OfType<string>().Distinct()],
                Key = task.TaskKey, State = AgentTaskStates.Of(task.State), ChangedSomething = changed.Contains(task.Id),
                GivenAt = task.GivenAt, StartedAt = task.StartedAt, EndedAt = task.EndedAt,
                WaitsFor = task.WaitsFor switch {
                    AgentTaskLimits.PerDay => AgentTaskLimit.TasksPerDay, AgentTaskLimits.PerKey => AgentTaskLimit.TasksPerKeyAndDay, _ => null
                },
                WaitsUntil = task.WaitsUntil, ErrorCode = task.ErrorCode, Tokens = task.InputTokens + task.OutputTokens,
                HasReport = reported.Contains(task.Id)
            })
        ];
    }
}
