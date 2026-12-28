using Elarion.Abstractions.Hosting;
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

    /// <summary>The columns, for a <c>SELECT</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(WorkflowRunListRowSqlMapper.Columns.All);

    /// <summary>Whether the run is stalled: a state of an open run (FR-030).</summary>
    public bool IsStalled => StalledOnUtc is not null && WorkflowRunStates.IsOpen(State);
}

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
    IServiceProvider services) {
    private static readonly SqlSortMap<WorkflowRunListRow> NewestFirst = SqlSortMap<WorkflowRunListRow>
        .CreateBuilder("newest", WorkflowRunListRow.SortBy.Id, SortDirection.Descending)
        .Build();

    /// <summary>One page of the runs that match <paramref name="filter"/>, newest first, and the waiting record of each.</summary>
    /// <exception cref="MalformedCursorException">The request's cursor is not one of this list.</exception>
    public async Task<(Page<WorkflowRunListRow> Page, IReadOnlyDictionary<Guid, WorkflowStepRow> Waiting)> ListAsync(
        WorkflowRunFilter? filter, IKeysetPageRequest request, int maxSize, CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        var page = await session.QueryKeysetPageAsync(
                $"""
                 SELECT {WorkflowRunListRow.Columns} FROM elarion_workflow_runs
                 WHERE {Matching(filter, tenant)}
                 """,
                request, NewestFirst, null, maxSize, ct)
            .ConfigureAwait(false);
        var waiting = new Dictionary<Guid, WorkflowStepRow>();
        var open = page.Items.Where(static run => WorkflowRunStates.IsOpen(run.State)).Select(static run => run.Id).ToArray();
        if (open.Length == 0) return (page, waiting);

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
        return (page, waiting);
    }

    /// <summary>The run with <paramref name="runId"/> if the caller sees it, its input, its records, and when its next advance is due.</summary>
    public async Task<(WorkflowRunListRow Run, string Input, List<WorkflowStepRow> Records, DateTimeOffset? DueAt)?> FindAsync(Guid runId,
        CancellationToken ct) {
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
        // One that an advance handles is due no more; another may wait behind it.
        var messages = WorkflowRunStates.IsOpen(run.State)
            ? await runs.FindMessagesAsync(run.Workflow, runId, ct).ConfigureAwait(false)
            : [];
        var due = messages.FirstOrDefault(static message => message.State != MessageState.Running);
        return (run, input, records, due?.DueAt);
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
    private SqlStatement Matching(WorkflowRunFilter? filter, string? tenant) {
        var where = new SqlStatement($"1 = 1{TenantLabel.Matches(tenant)}");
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
        return where;
    }
}
