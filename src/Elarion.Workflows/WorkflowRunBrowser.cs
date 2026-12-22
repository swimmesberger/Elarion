// ELMOD035: the statements join the Jobs module's own jobs table, which JobTables picks at run time from its two sets.
#pragma warning disable ELMOD035

using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Workflows;
using Elarion.AmbientTenant;
using Elarion.Jobs;
using Elarion.Paging;
using Elarion.Sql;
using Elarion.Workflows.Operations;

namespace Elarion.Workflows;

/// <summary>A run joined with its job, as the operations on runs list and read it (spec 0083, FR-042, FR-043).</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowRunListRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string Workflow { get; init; }

    public required string RunKey { get; init; }

    public required DateTimeOffset StartedOnUtc { get; init; }

    /// <summary>The job's state.</summary>
    public required string State { get; init; }

    /// <summary>The job's attempts: the advances a worker started.</summary>
    public required int Attempt { get; init; }

    /// <summary>The job's last error.</summary>
    public string? Error { get; init; }

    /// <summary>When the job ended.</summary>
    public DateTimeOffset? EndedOnUtc { get; init; }

    /// <summary>When the job is due: the run's next advance.</summary>
    public required DateTimeOffset DueOnUtc { get; init; }

    public bool UndoIncomplete { get; init; }

    public DateTimeOffset? StalledOnUtc { get; init; }

    public string? StallReason { get; init; }

    public string? CancelMode { get; init; }

    public bool Undoing { get; init; }

    /// <summary>The columns of a select from the runs (<c>r</c>) joined with their jobs (<c>j</c>), in the record's order.</summary>
    public static readonly SqlStatement JoinedColumns = SqlStatement.Verbatim(
        "r.id, r.workflow, r.run_key, r.started_on_utc, j.state, j.attempt, j.error, j.ended_on_utc, j.due_on_utc, "
        + "r.undo_incomplete, r.stalled_on_utc, r.stall_reason, r.cancel_mode, r.undoing");

    /// <summary>Whether the run is stalled: a state of an open run (FR-030).</summary>
    public bool IsStalled => StalledOnUtc is not null && WorkflowStates.IsOpen(State);
}

/// <summary>
/// The reads of the operations on runs beyond <see cref="IWorkflows"/> (spec 0083, FR-042, FR-043): a page of the runs
/// that match a filter, newest first, with what each waits for; one run with its input and its records; the latest run of
/// a key. Every read is of stored rows only: no workflow code runs. Each sees what <see cref="IWorkflows"/> sees for the
/// caller: in a tenant that tenant's runs, in no tenant every run of the store.
/// </summary>
/// <remarks>
/// Newest first is by id: a run's id is its job's, a version 7 GUID minted when it was started, so the primary key serves a
/// list without a filter and a page continues after the last id of the page before it.
/// </remarks>
internal sealed class WorkflowRunBrowser(ISqlSession session, ISqlDatabase database, WorkflowCatalog catalog,
    IServiceProvider services) {
    private static readonly SqlSortMap<WorkflowRunListRow> NewestFirst = SqlSortMap<WorkflowRunListRow>
        .CreateBuilder("newest", WorkflowRunListRow.SortBy.Id, SortDirection.Descending)
        .Build();

    /// <summary>One page of the runs that match <paramref name="filter"/>, newest first, and the waiting record of each.</summary>
    /// <exception cref="MalformedCursorException">The request's cursor is not one of this list.</exception>
    public async Task<(Page<WorkflowRunListRow> Page, IReadOnlyDictionary<Guid, WorkflowStepRow> Waiting)> ListAsync(
        WorkflowRunFilter? filter, IKeysetPageRequest request, int maxSize, CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        var page = await store.Session.QueryKeysetPageAsync(
                $"""
                 SELECT {WorkflowRunListRow.JoinedColumns}
                 FROM elarion_workflow_runs r JOIN {store.Tables.Jobs} j ON j.id = r.id
                 WHERE {Matching(filter, tenant)}
                 """,
                request, NewestFirst, null, maxSize, ct)
            .ConfigureAwait(false);
        var waiting = new Dictionary<Guid, WorkflowStepRow>();
        var open = page.Items.Where(static run => WorkflowStates.IsOpen(run.State)).Select(static run => run.Id).ToArray();
        if (open.Length == 0) return (page, waiting);

        // A run sends one step at a time: it has at most one waiting record, the last.
        var records = await store.Session.QueryAsync<WorkflowStepRow>(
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

    /// <summary>The run with <paramref name="runId"/> if the caller sees it, its input as its job stores it, and its records.</summary>
    public async Task<(WorkflowRunListRow Run, string Input, List<WorkflowStepRow> Records)?> FindAsync(Guid runId,
        CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        var run = await store.Session.QueryFirstOrDefaultAsync<WorkflowRunListRow>(
                $"""
                 SELECT {WorkflowRunListRow.JoinedColumns}
                 FROM elarion_workflow_runs r JOIN {store.Tables.Jobs} j ON j.id = r.id
                 WHERE r.id = {runId}{OfTenant(tenant)}
                 """,
                ct)
            .ConfigureAwait(false);
        if (run is null) return null;

        var input = await store.Session.QueryValueAsync<string>(
                $"SELECT command FROM {store.Tables.Jobs} WHERE id = {runId}", ct)
            .ConfigureAwait(false);
        var records = await store.Session.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {runId} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        return (run, input, records);
    }

    /// <summary>
    /// The run a signal by <paramref name="runId"/> goes to, with the workflow's name it is stored under, if the caller sees
    /// it.
    /// </summary>
    public async Task<WorkflowSignalTarget?> TargetAsync(Guid runId, CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        return await store.Session.QueryFirstOrDefaultAsync<WorkflowSignalTarget>(
                $"""
                 SELECT r.id, r.workflow, j.state FROM elarion_workflow_runs r LEFT JOIN {store.Tables.Jobs} j ON j.id = r.id
                 WHERE r.id = {runId}{OfTenant(tenant)}
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The latest run of <paramref name="workflow"/> and <paramref name="key"/> in the caller's tenant, under every name of
    /// the workflow, as a start and a signal find it; an open one before an ended one.
    /// </summary>
    public async Task<WorkflowSignalTarget?> LatestAsync(WorkflowDescriptor workflow, string key, CancellationToken ct) {
        var tenantId = TenantLabel.Read(services) ?? "";
        string[] names = [workflow.Name, .. workflow.Aliases];
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        var latest = await store.Session.QueryAsync<WorkflowSignalTarget>(
                $"""
                 SELECT r.id, r.workflow, j.state FROM elarion_workflow_runs r LEFT JOIN {store.Tables.Jobs} j ON j.id = r.id
                 WHERE r.tenant_id = {tenantId} AND r.workflow IN {names} AND r.run_key = {key} AND r.latest
                 """,
                ct)
            .ConfigureAwait(false);
        return latest.OrderByDescending(static run => WorkflowStates.IsOpen(run.State)).FirstOrDefault();
    }

    // The condition of a filter: the caller's tenant first, as every read of IWorkflows adds it (FR-007), then each part the
    // filter sets. A workflow's name finds its runs stored under its former names too.
    private SqlStatement Matching(WorkflowRunFilter? filter, string? tenant) {
        var where = new SqlStatement($"1 = 1{OfTenant(tenant)}");
        if (filter is null) return where;

        if (filter.Workflow is { } name) {
            string[] names = catalog.TryGetByName(name, out var workflow) ? [workflow.Name, .. workflow.Aliases] : [name];
            where += names.Length == 1
                ? new SqlStatement($" AND r.workflow = {name}")
                : new SqlStatement($" AND r.workflow IN {names}");
        }

        if (filter.Key is { } key) where += new SqlStatement($" AND r.run_key = {key}");
        if (filter.State is { } state)
            where += state switch {
                WorkflowRunState.Running => new SqlStatement(
                    $" AND j.state IN {Open} AND r.stalled_on_utc IS NULL"),
                WorkflowRunState.Stalled => new SqlStatement(
                    $" AND j.state IN {Open} AND r.stalled_on_utc IS NOT NULL"),
                WorkflowRunState.Succeeded => new SqlStatement($" AND j.state = {JobStates.Succeeded}"),
                WorkflowRunState.Cancelled => new SqlStatement($" AND j.state = {JobStates.Cancelled}"),
                _ => new SqlStatement($" AND j.state IN {Failed}")
            };
        return where;
    }

    // The job states of an open run, and of a run that ended without its method's success (WorkflowStates.Of).
    private static readonly string[] Open = [JobStates.Waiting, JobStates.Running];
    private static readonly string[] Failed = [JobStates.Failed, JobStates.Interrupted, JobStates.Superseded];

    // FR-007: a caller in a tenant sees that tenant's runs only; one in no tenant or in the system scope every run.
    private static SqlStatement OfTenant(string? tenant) {
        return tenant is null ? SqlStatement.Empty : new SqlStatement($" AND r.tenant_id = {tenant}");
    }
}
