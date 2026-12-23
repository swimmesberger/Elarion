using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Paging;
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
/// A filter by state is served by <c>ix_elarion_jobs_state</c> (state, id), version 4 of the job stream, in the same
/// order. The other parts of a filter narrow the rows that index or the primary key gives.
/// </para>
/// </remarks>
internal sealed class JobBrowser(ISqlSession session, ISqlDatabase database, JobCatalog catalog, IServiceProvider services) {
    // Newest first, by the id alone: unique, so a keyset page visits every row once.
    private static readonly SqlSortMap<JobRow> NewestFirst = SqlSortMap<JobRow>
        .CreateBuilder("newest", JobRow.SortBy.Id, SortDirection.Descending)
        .Build();

    /// <summary>The states a retry changes: <see cref="IJobs.RetryAsync"/> refuses every other.</summary>
    public static readonly string[] Retryable = [JobStates.Failed, JobStates.Interrupted, JobStates.Cancelled];

    /// <summary>
    /// The states a cancel changes: <see cref="IJobs.CancelAsync"/> answers every other as already ended, and of a failed or
    /// interrupted job every one that does not hold up the jobs behind it (<see cref="CancellableOnly"/>).
    /// </summary>
    public static readonly string[] Cancellable =
        [JobStates.Waiting, JobStates.Running, JobStates.Failed, JobStates.Interrupted];

    /// <summary>
    /// Of the <see cref="Cancellable"/> states' jobs those a cancel changes, as more of a <c>WHERE</c> (spec 0104, FR-025).
    /// </summary>
    public static readonly SqlStatement CancellableOnly = SqlStatement.Verbatim(
        " AND (state NOT IN ('failed', 'interrupted') OR order_no > 0)");

    /// <summary>One page of the jobs that match <paramref name="filter"/>, newest first.</summary>
    /// <exception cref="Elarion.Paging.MalformedCursorException">The request's cursor is not one of this list.</exception>
    public async Task<Page<JobRow>> ListAsync(JobFilter? filter, IKeysetPageRequest page, int maxSize, CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        await using var store = JobStores.OpenForCaller(services, session, database);
        return await store.Session.QueryKeysetPageAsync(
                $"SELECT {JobStatements.Columns} FROM {store.Tables.Jobs} WHERE {Matching(filter, tenant, null)}",
                page, NewestFirst, null, maxSize, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The job with <paramref name="id"/>, with its stored command, if the caller sees it, and the state it saved (spec
    /// 0082), read by a second statement by the primary key: the record leaves the state out, so no list reads it.
    /// </summary>
    public async Task<(JobRow Row, string? SavedState)?> FindAsync(Guid id, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services, session, database);
        if (await SqlJobs.FindAsync(store, id, TenantLabel.Read(services), ct).ConfigureAwait(false) is not { } row)
            return null;

        var state = await store.Session.QueryValueOrDefaultAsync<string?>(
                $"SELECT saved_state FROM {store.Tables.Jobs} WHERE id = {id}", ct)
            .ConfigureAwait(false);
        return (row, state);
    }

    /// <summary>
    /// The ids of at most <paramref name="limit"/> jobs that match <paramref name="filter"/> and are in one of
    /// <paramref name="states"/> and meet <paramref name="only"/>, newest first, after <paramref name="after"/> when it is set; and whether more match.
    /// </summary>
    public async Task<(IReadOnlyList<Guid> Ids, bool More)> MatchingAsync(JobFilter filter, string[] states, Guid? after,
        int limit, CancellationToken ct, SqlStatement? only = null) {
        var tenant = TenantLabel.Read(services);
        await using var store = JobStores.OpenForCaller(services, session, database);
        var seek = after is { } last ? new SqlStatement($" AND id < {last}") : SqlStatement.Empty;
        var ids = await store.Session.QueryValuesAsync<Guid>(
                $"""
                 SELECT id FROM {store.Tables.Jobs}
                 WHERE {Matching(filter, tenant, states)}{only ?? SqlStatement.Empty}{seek}
                 ORDER BY id DESC
                 LIMIT {limit + 1}
                 """,
                ct)
            .ConfigureAwait(false);
        var more = ids.Count > limit;
        if (more) ids.RemoveRange(limit, ids.Count - limit);
        return (ids, more);
    }

    // The condition of a filter: the caller's label first, as every call of IJobs adds it (FR-012), then each part the
    // filter sets. A state outside the states a change takes matches nothing.
    private SqlStatement Matching(JobFilter? filter, string? tenant, string[]? states) {
        var where = new SqlStatement($"1 = 1{TenantLabel.Matches(tenant)}");
        if (states is not null) {
            string[] taken = filter?.State is { } only
                ? states.Contains(JobStates.Of(only)) ? [JobStates.Of(only)] : []
                : states;
            where += taken.Length == 0
                ? SqlStatement.Verbatim(" AND 1 = 0")
                : taken.Length == 1
                    ? new SqlStatement($" AND state = {taken[0]}")
                    : new SqlStatement($" AND state IN {taken}");
        }
        else if (filter?.State is { } state) {
            where += new SqlStatement($" AND state = {JobStates.Of(state)}");
        }

        if (filter is null) return where;

        if (filter.Name is { } name) {
            // A job's name finds its jobs under its former names too, as ISchedules finds a schedule by either.
            catalog.TryGetByName(name, out var descriptor);
            var names = JobStatements.NamesOf(descriptor, name);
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
        if (filter.EndedFrom is { } endedFrom)
            where += new SqlStatement($" AND ended_on_utc >= {endedFrom.ToUniversalTime()}");
        if (filter.EndedBefore is { } endedBefore)
            where += new SqlStatement($" AND ended_on_utc < {endedBefore.ToUniversalTime()}");
        return where;
    }
}
