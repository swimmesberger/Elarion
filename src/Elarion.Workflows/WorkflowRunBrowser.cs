using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Workflows;
using Elarion.AmbientTenant;
using Elarion.Paging;
using Elarion.Sql;
using Elarion.Workflows.Operations;

namespace Elarion.Workflows;

/// <summary>A run as the operations on runs list and read it (spec 0083, FR-042, FR-043).</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowRunListRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string TenantId { get; init; }

    public required string Workflow { get; init; }

    public required string RunKey { get; init; }

    public required DateTimeOffset StartedOnUtc { get; init; }

    public required string State { get; init; }

    public required int Advances { get; init; }

    public string? Error { get; init; }

    public DateTimeOffset? EndedOnUtc { get; init; }

    public bool UndoIncomplete { get; init; }

    public DateTimeOffset? StalledOnUtc { get; init; }

    public string? StallReason { get; init; }

    public string? CancelMode { get; init; }

    public bool Undoing { get; init; }

    public int? StallPosition { get; init; }

    public string? TraceParent { get; init; }

    /// <summary>The columns, for a <c>SELECT</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(WorkflowRunListRowSqlMapper.Columns.All);

    /// <summary>Whether the run is stalled: a state of an open run (FR-030).</summary>
    public bool IsStalled => StalledOnUtc is not null && WorkflowRunStates.IsOpen(State);

    /// <summary>Whether the run is open, its last advance failed, and it is tried again (spec 0165, FR-014).</summary>
    public bool IsInTrouble => WorkflowRunStates.IsOpen(State) && StalledOnUtc is null && Error is not null;
}

/// <summary>How many runs are stored under a workflow's name (spec 0165, FR-012).</summary>
[SqlRecord]
internal sealed partial record WorkflowCountRow {
    public required string Workflow { get; init; }

    public required long Open { get; init; }

    public required long InTrouble { get; init; }

    public required long Stalled { get; init; }

    public required long Failed { get; init; }
}

/// <summary>A signal a run keeps for a wait that has not come, with when it was sent (spec 0165, FR-015).</summary>
[SqlRecord]
internal sealed partial record WorkflowKeptSignalRow {
    public required string Name { get; init; }

    public required string Value { get; init; }

    public required DateTimeOffset SentOnUtc { get; init; }
}

/// <summary>What the advance of a run in trouble has behind it, and when it is tried again; no time while it runs.</summary>
internal sealed record WorkflowRunAttempts(int Attempts, DateTimeOffset? NextAt);

/// <summary>A page of runs, with the waiting record of each that waits and the attempts of each in trouble.</summary>
internal sealed record WorkflowRunListing(
    Page<WorkflowRunListRow> Page,
    IReadOnlyDictionary<Guid, WorkflowStepRow> Waiting,
    IReadOnlyDictionary<Guid, WorkflowRunAttempts> InTrouble);

/// <summary>One run as its stored rows tell it.</summary>
internal sealed record WorkflowRunFound(
    WorkflowRunListRow Run,
    string Input,
    IReadOnlyList<WorkflowStepRow> Records,
    IReadOnlyDictionary<Guid, JobInfo> Jobs,
    IReadOnlyList<WorkflowKeptSignalRow> Signals,
    DateTimeOffset? DueAt,
    WorkflowRunAttempts? Attempts);

/// <summary>
/// The reads of the operations on runs beyond <see cref="IWorkflows"/> (spec 0083, FR-042, FR-043): a page of the runs
/// that match a filter, newest first, with what each waits for; one run with its input and its records; the latest run of
/// a key. Every read is of stored rows only: no workflow code runs. Each sees what <see cref="IWorkflows"/> sees for the
/// caller: in a tenant that tenant's runs, in no tenant every run of the store.
/// </summary>
/// <remarks>
/// Newest first is by id: a run's id is a version 7 GUID minted when it was started, so the primary key serves a
/// list without a filter and a page continues after the last id of the page before it.
/// </remarks>
[UsesCapability(ElarionCapability.Workflows)]
internal sealed class WorkflowRunBrowser(ISqlSession session, WorkflowCatalog catalog, WorkflowRunStore runs,
    IJobStore jobs, IServiceProvider services) {
    /// <summary>What <c>workflows.runs.retryMany</c> looks at: the runs that ended without success, and those in trouble.</summary>
    public static readonly SqlStatement Retryable = new(
        $" AND (state IN {(string[])[WorkflowRunStates.Failed, WorkflowRunStates.Cancelled]} OR (state = {WorkflowRunStates.Running} AND stalled_on_utc IS NULL AND error IS NOT NULL))");

    /// <summary>What <c>workflows.runs.acceptChangeMany</c> looks at: the stalled runs.</summary>
    public static readonly SqlStatement Stalled = new($" AND state = {WorkflowRunStates.Running} AND stalled_on_utc IS NOT NULL");

    /// <summary>What <c>workflows.runs.cancelMany</c> looks at: the runs that have not ended.</summary>
    public static readonly SqlStatement Open = new($" AND state = {WorkflowRunStates.Running}");

    private static readonly SqlSortMap<WorkflowRunListRow> NewestFirst = SqlSortMap<WorkflowRunListRow>
        .CreateBuilder("newest", WorkflowRunListRow.SortBy.Id, SortDirection.Descending)
        .Build();

    /// <summary>One page of the runs that match <paramref name="filter"/>, newest first, with what each waits for or fails at.</summary>
    /// <exception cref="MalformedCursorException">The request's cursor is not one of this list.</exception>
    public async Task<WorkflowRunListing> ListAsync(WorkflowRunFilter? filter, IKeysetPageRequest request, int maxSize,
        CancellationToken ct) {
        var page = await session.QueryKeysetPageAsync(
                $"""
                 SELECT {WorkflowRunListRow.Columns} FROM elarion_workflow_runs
                 WHERE {Matching(filter)}
                 """,
                request, NewestFirst, null, maxSize, ct)
            .ConfigureAwait(false);
        var waiting = new Dictionary<Guid, WorkflowStepRow>();
        var open = page.Items.Where(static run => WorkflowRunStates.IsOpen(run.State)).Select(static run => run.Id).ToArray();
        if (open.Length == 0) return new WorkflowRunListing(page, waiting, new Dictionary<Guid, WorkflowRunAttempts>());

        // A run sends one step at a time: it has at most one waiting record, the last.
        var records = await session.QueryAsync<WorkflowStepRow>(
                $"""
                 SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps
                 WHERE run_id IN {open} AND state = {WorkflowStepStates.Waiting}
                 ORDER BY position
                 """,
                ct)
            .ConfigureAwait(false);
        foreach (var record in records) waiting[record.RunId] = record;
        // One read per run in trouble, of which a page has few: the queue finds a message by its key.
        var attempts = new Dictionary<Guid, WorkflowRunAttempts>();
        foreach (var run in page.Items)
            if (run.IsInTrouble)
                attempts[run.Id] = AttemptsOf(await runs.FindMessagesAsync(run.Workflow, run.Id, ct).ConfigureAwait(false));
        return new WorkflowRunListing(page, waiting, attempts);
    }

    /// <summary>
    /// The ids of the runs that match <paramref name="filter"/> and that a change applies to, newest first, at most
    /// <paramref name="limit"/>, and whether more match.
    /// </summary>
    /// <param name="filter">Which runs.</param>
    /// <param name="only">What the change applies to: <see cref="Retryable"/>, <see cref="Stalled"/> or <see cref="Open"/>.</param>
    /// <param name="after">The last id of the call before.</param>
    /// <param name="limit">The most ids to answer.</param>
    /// <param name="ct">Cancels the read.</param>
    public async Task<(IReadOnlyList<Guid> Ids, bool More)> MatchingAsync(WorkflowRunFilter filter, SqlStatement only, Guid? after,
        int limit, CancellationToken ct) {
        var seek = after is { } last ? new SqlStatement($" AND id < {last}") : SqlStatement.Empty;
        var ids = await session.QueryValuesAsync<Guid>(
                $"SELECT id FROM elarion_workflow_runs WHERE {Matching(filter)}{only}{seek} ORDER BY id DESC LIMIT {limit + 1}", ct)
            .ConfigureAwait(false);
        var more = ids.Count > limit;
        if (more) ids.RemoveRange(limit, ids.Count - limit);
        return (ids, more);
    }

    /// <summary>
    /// The runs the caller sees, counted by the name they are stored under: every name that has one. A read of the whole
    /// table, 85 ms at a million runs.
    /// </summary>
    public Task<List<WorkflowCountRow>> CountAsync(CancellationToken ct) {
        return session.QueryAsync<WorkflowCountRow>(
            $"""
             SELECT workflow,
                 count(*) FILTER (WHERE state = {WorkflowRunStates.Running}) AS open,
                 count(*) FILTER (WHERE state = {WorkflowRunStates.Running} AND stalled_on_utc IS NULL AND error IS NOT NULL) AS in_trouble,
                 count(*) FILTER (WHERE state = {WorkflowRunStates.Running} AND stalled_on_utc IS NOT NULL) AS stalled,
                 count(*) FILTER (WHERE state = {WorkflowRunStates.Failed}) AS failed
             FROM elarion_workflow_runs
             WHERE 1 = 1{TenantLabel.Matches(TenantLabel.Read(services))}
             GROUP BY workflow
             """, ct);
    }

    /// <summary>
    /// The run with <paramref name="runId"/> if the caller sees it: its input, its records with the jobs steps ran as, the
    /// signals it keeps, and when its next advance is due.
    /// </summary>
    public async Task<WorkflowRunFound?> FindAsync(Guid runId, CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        var run = await session.QueryFirstOrDefaultAsync<WorkflowRunListRow>(
                $"""
                 SELECT {WorkflowRunListRow.Columns} FROM elarion_workflow_runs
                 WHERE id = {runId}{TenantLabel.Matches(tenant)}
                 """,
                ct)
            .ConfigureAwait(false);
        if (run is null) return null;

        var input = await session.QueryValueAsync<string>(
                $"SELECT input FROM elarion_workflow_runs WHERE id = {runId}", ct)
            .ConfigureAwait(false);
        var records = await session.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {runId} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        // A step's job has the step's id. The other steps ran in an advance, and no job has theirs.
        Guid[] steps = [
            .. records.Where(static record => WorkflowRecordNames.KindOf(record.Name) is WorkflowRecordKind.Step or WorkflowRecordKind.Undo)
                .Select(static record => record.StepId)
        ];
        var stepJobs = await jobs.FindAsync(steps, ct).ConfigureAwait(false);
        var signals = await session.QueryAsync<WorkflowKeptSignalRow>(
                $"SELECT name, value, sent_on_utc FROM elarion_workflow_signals WHERE run_id = {runId} ORDER BY id", ct)
            .ConfigureAwait(false);
        var messages = WorkflowRunStates.IsOpen(run.State)
            ? await runs.FindMessagesAsync(run.Workflow, runId, ct).ConfigureAwait(false)
            : [];
        return new WorkflowRunFound(run, input, records, stepJobs.ToDictionary(static job => job.Id), signals, DueAt(messages),
            run.IsInTrouble ? AttemptsOf(messages) : null);
    }

    // One that an advance handles is due no more; another may wait behind it.
    private static DateTimeOffset? DueAt(IReadOnlyList<MessageInfo> messages) {
        return messages.FirstOrDefault(static message => message.State != MessageState.Running)?.DueAt;
    }

    private static WorkflowRunAttempts AttemptsOf(IReadOnlyList<MessageInfo> messages) {
        return new WorkflowRunAttempts(messages.Count == 0 ? 0 : messages.Max(static message => message.Attempts), DueAt(messages));
    }

    /// <summary>The name the run <paramref name="runId"/> is stored under, if the caller sees it.</summary>
    public async Task<string?> WorkflowOfAsync(Guid runId, CancellationToken ct) {
        return await session.QueryValueOrDefaultAsync<string?>(
                $"""
                 SELECT workflow FROM elarion_workflow_runs
                 WHERE id = {runId}{TenantLabel.Matches(TenantLabel.Read(services))}
                 """,
                ct)
            .ConfigureAwait(false);
    }

    // The condition of a filter: the caller's tenant first, as every read of IWorkflows adds it (FR-007), then each part the
    // filter sets. A workflow's name finds its runs stored under its former names too.
    private SqlStatement Matching(WorkflowRunFilter? filter) {
        var where = new SqlStatement($"1 = 1{TenantLabel.Matches(TenantLabel.Read(services))}");
        if (filter is null) return where;

        if (filter.Workflow is { } name) {
            string[] names = catalog.TryGetByName(name, out var workflow) ? [workflow.Name, .. workflow.Aliases] : [name];
            where += names.Length == 1
                ? new SqlStatement($" AND workflow = {name}")
                : new SqlStatement($" AND workflow IN {names}");
        }

        if (filter.Key is { } key) where += new SqlStatement($" AND run_key = {key}");
        if (filter.State is { } state)
            where += state switch {
                WorkflowRunState.Running => new SqlStatement(
                    $" AND state = {WorkflowRunStates.Running} AND stalled_on_utc IS NULL"),
                WorkflowRunState.Stalled => new SqlStatement(
                    $" AND state = {WorkflowRunStates.Running} AND stalled_on_utc IS NOT NULL"),
                WorkflowRunState.Succeeded => new SqlStatement($" AND state = {WorkflowRunStates.Succeeded}"),
                WorkflowRunState.Cancelled => new SqlStatement($" AND state = {WorkflowRunStates.Cancelled}"),
                _ => new SqlStatement($" AND state = {WorkflowRunStates.Failed}")
            };
        if (filter.InTrouble)
            where += new SqlStatement($" AND state = {WorkflowRunStates.Running} AND stalled_on_utc IS NULL AND error IS NOT NULL");
        if (filter.StartedFrom is { } startedFrom) where += new SqlStatement($" AND started_on_utc >= {startedFrom.ToUniversalTime()}");
        if (filter.StartedBefore is { } startedBefore) where += new SqlStatement($" AND started_on_utc < {startedBefore.ToUniversalTime()}");
        if (filter.EndedFrom is { } endedFrom) where += new SqlStatement($" AND ended_on_utc >= {endedFrom.ToUniversalTime()}");
        if (filter.EndedBefore is { } endedBefore) where += new SqlStatement($" AND ended_on_utc < {endedBefore.ToUniversalTime()}");
        // 00-{trace id}-{span id}-{flags}
        if (filter.TraceId is { } trace) where += new SqlStatement($" AND substr(trace_parent, 4, 32) = {trace.ToLowerInvariant()}");
        return where;
    }
}
