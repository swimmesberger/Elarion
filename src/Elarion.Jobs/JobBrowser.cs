using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Jobs.Operations;
using Elarion.Paging;
using Elarion.Sql;

namespace Elarion.Jobs;

/// <summary>
/// The reads the Jobs module's operations make beyond <see cref="IJobs"/> (spec 0082): a page of the jobs that match a
/// filter, newest first; one job with its stored command and saved state; and the ids a change by filter goes through. Each sees what
/// <see cref="IJobs"/> sees for the caller (FR-012): the store <see cref="JobStores.OpenForCaller"/> opens, limited to
/// the caller's label with the condition <see cref="SqlJobs"/> adds (<see cref="TenantLabel.Matches"/>).
/// </summary>
/// <remarks>
/// <para>
/// Newest first is by id: a job's id is a version 7 GUID minted when it is enqueued, so its order is the order of the
/// enqueues, it is unique, and the primary key serves a list without a filter. A page continues after the last id of the
/// page before it (keyset paging), so the first page of a large table costs what it costs in a small one.
/// </para>
/// <para>
/// A filter by state is served by <c>ix_elarion_jobs_state</c> (state, id) in the same order; a job that succeeded is not in
/// that index, and most jobs did, so the primary key finds a page of them. Whether an open job waits or runs only the queue
/// knows: the filter takes the running ones from it, which are few. The other parts of a filter narrow the rows.
/// </para>
/// </remarks>
[UsesCapability(ElarionCapability.Jobs)]
internal sealed class JobBrowser(JobCatalog catalog, IServiceProvider services) {
    // Newest first, by the id alone: unique, so a keyset page visits every row once.
    private static readonly SqlSortMap<JobRow> NewestFirst = SqlSortMap<JobRow>
        .CreateBuilder("newest", JobRow.SortBy.Id, SortDirection.Descending)
        .Build();

    /// <summary>What a retry changes: <see cref="IJobs.RetryAsync"/> refuses every other job.</summary>
    public static readonly SqlStatement Retryable = SqlStatement.Verbatim(" AND state IN ('failed', 'interrupted', 'cancelled')");

    /// <summary>
    /// What a cancel changes: <see cref="IJobs.CancelAsync"/> answers every other job as already ended. Of the failed and
    /// interrupted jobs those that hold up the jobs behind them (spec 0104, FR-025).
    /// </summary>
    public static readonly SqlStatement Cancellable = SqlStatement.Verbatim(
        " AND (state = 'open' OR state IN ('failed', 'interrupted') AND holds_key)");

    /// <summary>One page of the jobs that match <paramref name="filter"/>, newest first.</summary>
    /// <exception cref="Elarion.Paging.MalformedCursorException">The request's cursor is not one of this list.</exception>
    public async Task<(Page<JobRow> Page, JobInfo[] Jobs)> ListAsync(JobFilter? filter, IKeysetPageRequest page, int maxSize,
        CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services);
        var where = await MatchingAsync(store, filter, ct).ConfigureAwait(false);
        var found = await store.Session.QueryKeysetPageAsync(
                $"SELECT {JobTables.Columns} FROM {store.Tables.Jobs} WHERE {where}", page, NewestFirst, null, maxSize, ct)
            .ConfigureAwait(false);
        return (found, await JobRecords.DescribeAsync(store, catalog, found.Items, ct).ConfigureAwait(false));
    }

    /// <summary>One job with its stored command and the state it saved, or <see langword="null"/> when the caller sees none.</summary>
    public async Task<(JobInfo Job, string Command, string? SavedState)?> FindAsync(Guid id, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services);
        if (await JobRecords.FindAsync(store, id, TenantLabel.Read(services), ct).ConfigureAwait(false) is not { } row)
            return null;

        var state = await store.Session.QueryValueOrDefaultAsync<string?>(
                $"SELECT saved_state FROM {store.Tables.Jobs} WHERE id = {id}", ct)
            .ConfigureAwait(false);
        return ((await JobRecords.DescribeAsync(store, catalog, [row], ct).ConfigureAwait(false))[0], row.Command, state);
    }

    /// <summary>
    /// The ids of the jobs that match <paramref name="filter"/> and that a change applies to, newest first, at most
    /// <paramref name="limit"/>, and whether more match.
    /// </summary>
    /// <param name="filter">Which jobs.</param>
    /// <param name="only">What the change applies to: <see cref="Retryable"/> or <see cref="Cancellable"/>.</param>
    /// <param name="after">The last id of the call before.</param>
    /// <param name="limit">The most ids to answer.</param>
    /// <param name="ct">Cancels the read.</param>
    public async Task<(IReadOnlyList<Guid> Ids, bool More)> MatchingAsync(JobFilter filter, SqlStatement only, Guid? after,
        int limit, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services);
        var where = await MatchingAsync(store, filter, ct).ConfigureAwait(false);
        var seek = after is { } last ? new SqlStatement($" AND id < {last}") : SqlStatement.Empty;
        var ids = await store.Session.QueryValuesAsync<Guid>(
                $"SELECT id FROM {store.Tables.Jobs} WHERE {where}{only}{seek} ORDER BY id DESC LIMIT {limit + 1}", ct)
            .ConfigureAwait(false);
        var more = ids.Count > limit;
        if (more) ids.RemoveRange(limit, ids.Count - limit);
        return (ids, more);
    }

    // The condition of a filter: the caller's label first, as every call of IJobs adds it (FR-012), then each part the
    // filter sets.
    private async Task<SqlStatement> MatchingAsync(JobStoreCall store, JobFilter? filter, CancellationToken ct) {
        var where = new SqlStatement($"1 = 1{TenantLabel.Matches(TenantLabel.Read(services))}");
        if (filter is null) return where;

        if (filter.State is { } state) {
            where += new SqlStatement($" AND state = {JobStates.Of(state)}");
            if (state is JobState.Waiting or JobState.Running) {
                Guid[] running = [
                    .. (await store.Queue.ListAsync(new MessageFilter {
                        NamePrefix = JobMessages.Prefix, States = [MessageState.Running], Limit = int.MaxValue
                    }, ct).ConfigureAwait(false)).Select(static message => message.Id)
                ];
                where += (state, running.Length) switch {
                    (JobState.Running, 0) => SqlStatement.Verbatim(" AND 1 = 0"),
                    (JobState.Running, _) => new SqlStatement($" AND id IN {running}"),
                    (_, 0) => SqlStatement.Empty,
                    _ => new SqlStatement($" AND id NOT IN {running}")
                };
            }
        }

        if (filter.Name is { } name) {
            // A job's name finds its jobs under its former names too, as ISchedules finds a schedule by either.
            catalog.TryGetByName(name, out var descriptor);
            var names = JobRecords.NamesOf(descriptor, name);
            where += names.Count == 1
                ? new SqlStatement($" AND name = {name}")
                : new SqlStatement($" AND name IN {names}");
        }

        if (filter.Queue is { } queue) where += new SqlStatement($" AND queue = {queue}");
        if (filter.Key is { } key) where += new SqlStatement($" AND job_key = {key}");
        if (filter.EnqueuedFrom is { } enqueuedFrom)
            where += new SqlStatement($" AND enqueued_on_utc >= {enqueuedFrom.ToUniversalTime()}");
        if (filter.EnqueuedBefore is { } enqueuedBefore)
            where += new SqlStatement($" AND enqueued_on_utc < {enqueuedBefore.ToUniversalTime()}");
        if (filter.TraceId is { } trace) where += new SqlStatement($" AND trace_id = {JobTraces.Parse(trace)}");
        if (filter.EndedFrom is { } endedFrom)
            where += new SqlStatement($" AND ended_on_utc >= {endedFrom.ToUniversalTime()}");
        if (filter.EndedBefore is { } endedBefore)
            where += new SqlStatement($" AND ended_on_utc < {endedBefore.ToUniversalTime()}");
        return where;
    }
}
