using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Stores;

namespace Elarion.Jobs;

/// <summary>
/// The application's <see cref="IJobs"/> on the scope's SQL session (ADR-0221, ADR-0145): an enqueue, a cancel and a
/// retry inside a unit of work run in its transaction and take effect when it commits, whether the handler's other
/// writes went through the session or an EF Core context on it; outside one each is stored when the call returns.
/// </summary>
/// <remarks>
/// <para>
/// <c>Add</c> inserts. <c>Keep</c> and <c>Replace</c> are one <c>INSERT … ON CONFLICT</c> on the unique index of waiting
/// rows, so two enqueues for one tenant, name and key leave one waiting job whatever their order; jobs of two tenants
/// of one database never meet under the rule. A job with former names first keeps or replaces a job that waits under
/// one of them, in one statement more. <c>Merge</c> reads the waiting row, under any of the job's names, with a row lock,
/// merges in code and updates, or inserts and starts over when another enqueue inserted first; outside a unit of work it
/// opens a transaction of its own for that.
/// </para>
/// <para>
/// The node's own worker is woken after the commit; an enqueue on another node is found by its next poll.
/// </para>
/// <para>
/// A call in a tenant finds only jobs of that tenant's label (FR-051): <c>GetAsync</c>, <c>CancelAsync</c> and
/// <c>RetryAsync</c> add it to their condition, so a job of another tenant is neither read nor written. A call without a
/// label, in no tenant or in the system scope, adds nothing.
/// </para>
/// </remarks>
internal sealed class SqlJobs(
    ISqlSession session,
    ISqlDatabase database,
    JobCatalog catalog,
    IElarionJsonSerialization json,
    TimeProvider time,
    JobWakeUp wakeUp,
    IServiceProvider services) : IJobs {
    private const int MergeRounds = 5;

    /// <inheritdoc />
    public ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, CancellationToken ct = default)
        where TCommand : class, ICommand {
        return EnqueueAsync(command, new JobOptions(), ct);
    }

    /// <inheritdoc />
    public async ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, JobOptions options,
        CancellationToken ct = default) where TCommand : class, ICommand {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(options);
        if (options is { DueAt: not null, Delay: not null })
            throw new ArgumentException(
                "A job is due at a time or after a delay, not both: set JobOptions.DueAt or JobOptions.Delay.",
                nameof(options));

        var descriptor = catalog.For(typeof(TCommand));
        var now = time.GetUtcNow();
        var due = options.DueAt?.ToUniversalTime() ?? now + (options.Delay ?? TimeSpan.Zero);
        var row = NewRow(descriptor, command, json.Options, now, due,
            services.GetService(typeof(ICurrentUser)) is ICurrentUser { IsAuthenticated: true } user ? user.UserId : null,
            // The run enters the tenant of the enqueue; one of the system scope or of no tenant names none (ADR-0190).
            CallerTenant());

        var enqueued = descriptor.WhenWaiting switch {
            WhenWaiting.Keep or WhenWaiting.Replace => await UpsertAsync(row, descriptor, ct).ConfigureAwait(false),
            WhenWaiting.Merge => await MergeAsync(row, descriptor, command, ct).ConfigureAwait(false),
            _ => await InsertAsync(row, ct).ConfigureAwait(false)
        };
        WakeAfterCommit();
        return enqueued;
    }

    /// <inheritdoc />
    public async ValueTask<JobInfo?> GetAsync(Guid id, CancellationToken ct = default) {
        var row = await FindAsync(id, CallerTenant(), ct).ConfigureAwait(false);
        return row?.ToInfo();
    }

    /// <inheritdoc />
    public async ValueTask<JobCancelOutcome> CancelAsync(Guid id, CancellationToken ct = default) {
        var now = time.GetUtcNow();
        var tenant = CallerTenant();
        var ofCaller = OfTenant(tenant);
        var cancelled = await session.ExecuteAsync(
                $"""
                 UPDATE {JobRow.Table} SET state = {JobStates.Cancelled}, ended_on_utc = {now}
                 WHERE id = {id} AND state = {JobStates.Waiting}{ofCaller}
                 """,
                ct)
            .ConfigureAwait(false);
        if (cancelled == 1) {
            if (JobTelemetry.Ended.Enabled) await CountCancelledAsync(id, ct).ConfigureAwait(false);
            return JobCancelOutcome.Cancelled;
        }

        // The cancel request is the one write to the row of a running job besides its end. A transactional job under
        // repeatable read or serializable then fails to finish and runs again, or stops for the request (ADR-0147).
        var requested = await session.ExecuteAsync(
                $"""
                 UPDATE {JobRow.Table} SET cancel_requested = {true}
                 WHERE id = {id} AND state = {JobStates.Running}{ofCaller}
                 """,
                ct)
            .ConfigureAwait(false);
        if (requested == 1) {
            WakeAfterCommit();
            return JobCancelOutcome.StopRequested;
        }

        return await FindAsync(id, tenant, ct).ConfigureAwait(false) is null
            ? JobCancelOutcome.NotFound
            : JobCancelOutcome.AlreadyEnded;
    }

    /// <inheritdoc />
    public async ValueTask<JobRetryOutcome> RetryAsync(Guid id, CancellationToken ct = default) {
        // A job of another tenant is not found, so nothing else of it is read; its tenant never changes, so the write
        // below needs no condition of its own.
        var row = await FindAsync(id, CallerTenant(), ct).ConfigureAwait(false);
        if (row is null) return JobRetryOutcome.NotFound;

        if (row.State is not (JobStates.Failed or JobStates.Interrupted or JobStates.Cancelled))
            return JobRetryOutcome.NotRetryable;

        var provider = await JobStatements.ProviderOfAsync(session, ct).ConfigureAwait(false);
        catalog.TryGetByName(row.Name, out var descriptor);
        if (row.SingleWaiting
            && await JobStatements.SingleWaitingAsync(session, provider, row.TenantId,
                    JobStatements.NamesOf(descriptor, row.Name), row.JobKey, row.Id, ct)
                .ConfigureAwait(false) is not null)
            return JobRetryOutcome.NewerWaits;

        var now = time.GetUtcNow();
        var updated = 0;
        // Under its current name, as a job that waits again after a run (JobRules.EndAsync says why).
        var waitsAs = row.SingleWaiting && descriptor is not null ? descriptor.Name : row.Name;
        // A newer job that an enqueue inserted since the check is the unique index's to say.
        var written = await JobStatements.TryUniqueAsync(session, async token => updated = await session.ExecuteAsync(
                $"""
                 UPDATE {JobRow.Table}
                 SET state = {JobStates.Waiting}, due_on_utc = {now}, failures = 0, losses = 0, error = NULL,
                     ended_on_utc = NULL, cancel_requested = {false}, worker_id = NULL, name = {waitsAs}
                 WHERE id = {id} AND state = {row.State}
                 """,
                token).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        if (!written) return JobRetryOutcome.NewerWaits;

        if (updated == 0) return JobRetryOutcome.NotRetryable;

        WakeAfterCommit();
        return JobRetryOutcome.Waiting;
    }

    // The caller's label (ADR-0224, FR-051): the tenant the scope is in, which an enqueue writes on the job and which
    // limits what a call finds; none in the system scope, in no tenant, or without tenancy.
    private string? CallerTenant() {
        return services.GetService(typeof(ITenantContext)) is ITenantContext { IsSystemScope: false } tenant
            ? tenant.TenantId
            : null;
    }

    // The condition that limits a statement to the jobs of the caller's label: none without one, which sees every job of
    // the store.
    private static SqlStatement OfTenant(string? tenant) {
        return tenant is null ? SqlStatement.Empty : new SqlStatement($" AND tenant_id = {tenant}");
    }

    // The job with the id, if the caller sees it (FR-051): a job of another label, or of none, does not exist for a
    // caller with a label. One statement either way.
    private async Task<JobRow?> FindAsync(Guid id, string? tenant, CancellationToken ct) {
        if (tenant is null) return await session.FindAsync(JobRow.ByKey(id), ct).ConfigureAwait(false);

        return await session.QueryFirstOrDefaultAsync<JobRow>(
                $"SELECT {JobStatements.Columns} FROM {JobRow.Table} WHERE id = {id} AND tenant_id = {tenant}", ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The row of a new job of <paramref name="descriptor"/>: what every enqueue writes, by a caller or by a schedule.
    /// </summary>
    internal static JobRow NewRow(JobDescriptor descriptor, object command, System.Text.Json.JsonSerializerOptions json,
        DateTimeOffset now, DateTimeOffset due, string? enqueuedBy, string? tenantId, DateTimeOffset? plannedFor = null,
        string? scheduleName = null) {
        return new JobRow {
            Id = Guid.CreateVersion7(),
            Name = descriptor.Name,
            JobKey = descriptor.Key?.Invoke(command),
            Queue = descriptor.Queue,
            Command = descriptor.Serialize(command, json),
            State = JobStates.Waiting,
            SingleWaiting = descriptor.WhenWaiting != WhenWaiting.Add,
            DueOnUtc = due,
            Attempt = 0,
            Failures = 0,
            Losses = 0,
            CancelRequested = false,
            EnqueuedOnUtc = now,
            TraceParent = Activity.Current?.Id,
            EnqueuedBy = enqueuedBy,
            TenantId = tenantId,
            PlannedFor = plannedFor,
            ScheduleName = scheduleName
        };
    }

    /// <summary>
    /// Enqueues <paramref name="row"/> by its job's <c>WhenWaiting</c> rule on <paramref name="on"/>, an open
    /// transaction: the enqueue of a schedule, inside the claim (spec 0069), through the code of every enqueue.
    /// </summary>
    internal static async Task<EnqueuedJob> EnqueueInTransactionAsync(ISqlStatementSession on, JobRow row,
        JobDescriptor descriptor, object command, System.Text.Json.JsonSerializerOptions json, CancellationToken ct) {
        switch (descriptor.WhenWaiting) {
            case WhenWaiting.Keep or WhenWaiting.Replace:
                return await UpsertAsync(on, row, descriptor, ct).ConfigureAwait(false);
            case WhenWaiting.Merge:
                return await MergeAsync(on, row, descriptor, command, json, ct).ConfigureAwait(false);
            default:
                await on.InsertAsync(row, ct).ConfigureAwait(false);
                return new EnqueuedJob { Id = row.Id, Outcome = EnqueueOutcome.Created };
        }
    }

    private async Task<EnqueuedJob> InsertAsync(JobRow row, CancellationToken ct) {
        await session.InsertAsync(row, ct).ConfigureAwait(false);
        return new EnqueuedJob { Id = row.Id, Outcome = EnqueueOutcome.Created };
    }

    // One statement on the unique index of waiting rows: whoever inserts first creates, the other keeps or replaces. A
    // renamed job first looks for a job that waits under a former name.
    private async Task<EnqueuedJob> UpsertAsync(JobRow row, JobDescriptor descriptor, CancellationToken ct) {
        if (session.CurrentTransaction is not null
            || await JobStatements.ProviderOfAsync(session, ct).ConfigureAwait(false) != StoreProvider.Sqlite)
            return await UpsertAsync(session, row, descriptor, ct).ConfigureAwait(false);

        // Microsoft.Data.Sqlite waits for a busy database while it begins a transaction, but not while it reads the rows
        // of a statement that returns some: outside a unit of work the upsert runs in a write transaction of its own.
        await using var transaction = await database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var answer = await UpsertAsync(transaction, row, descriptor, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return answer;
    }

    private static async Task<EnqueuedJob> UpsertAsync(ISqlStatementSession on, JobRow row, JobDescriptor descriptor,
        CancellationToken ct) {
        var rule = descriptor.WhenWaiting;
        if (descriptor.Aliases.Count > 0
            && await UpdateUnderFormerNameAsync(on, row, rule, descriptor.Aliases, ct).ConfigureAwait(false) is { } former)
            return new EnqueuedJob {
                Id = former, Outcome = rule == WhenWaiting.Keep ? EnqueueOutcome.Kept : EnqueueOutcome.Replaced
            };

        var update = rule == WhenWaiting.Keep
            ? SqlStatement.Verbatim(
                "due_on_utc = CASE WHEN excluded.due_on_utc < elarion_jobs.due_on_utc THEN excluded.due_on_utc "
                + "ELSE elarion_jobs.due_on_utc END")
            : SqlStatement.Verbatim(
                "command = excluded.command, due_on_utc = excluded.due_on_utc, failures = 0, losses = 0, error = NULL, "
                + "trace_parent = excluded.trace_parent, enqueued_by = excluded.enqueued_by");
        var id = await on.QueryValueAsync<Guid>(
                $"""
                 {Insert(row)}
                 {JobStatements.SingleWaitingConflict}
                 DO UPDATE SET {update}
                 RETURNING id
                 """,
                ct)
            .ConfigureAwait(false);
        return new EnqueuedJob {
            Id = id,
            Outcome = id == row.Id ? EnqueueOutcome.Created
                : rule == WhenWaiting.Keep ? EnqueueOutcome.Kept
                : EnqueueOutcome.Replaced
        };
    }

    // FR-014 across a rename: keeps or replaces a job that waits under one of the former names, and answers its id; null
    // when none waits. One statement: the row lock decides between enqueues of nodes that know the new name, which all
    // find the row here. The row keeps the name it is stored under, so a node of the former version, which does not know
    // the new name and leaves its jobs alone (FR-020), still runs it. A job that starts to wait takes the current name
    // instead (JobRules.EndAsync says why).
    private static async Task<Guid?> UpdateUnderFormerNameAsync(ISqlStatementSession on, JobRow row, WhenWaiting rule,
        IReadOnlyList<string> aliases, CancellationToken ct) {
        var tenantText = row.TenantId ?? "";
        var keyText = row.JobKey ?? "";
        var update = rule == WhenWaiting.Keep
            ? new SqlStatement(
                $"due_on_utc = CASE WHEN {row.DueOnUtc} < due_on_utc THEN {row.DueOnUtc} ELSE due_on_utc END")
            : new SqlStatement(
                $"""
                 command = {row.Command}, due_on_utc = {row.DueOnUtc}, failures = 0, losses = 0, error = NULL,
                 trace_parent = {row.TraceParent}, enqueued_by = {row.EnqueuedBy}
                 """);
        return await on.QueryValueOrDefaultAsync<Guid?>(
                $"""
                 UPDATE {JobRow.Table} SET {update}
                 WHERE id = (
                     SELECT id FROM {JobRow.Table}
                     WHERE coalesce(tenant_id, '') = {tenantText} AND name IN {aliases}
                       AND coalesce(job_key, '') = {keyText} AND state = {JobStates.Waiting} AND single_waiting = {true}
                     LIMIT 1)
                   AND state = {JobStates.Waiting}
                 RETURNING id
                 """,
                ct)
            .ConfigureAwait(false);
    }

    private async Task<EnqueuedJob> MergeAsync(JobRow row, JobDescriptor descriptor, object command,
        CancellationToken ct) {
        if (session.CurrentTransaction is not null)
            return await MergeAsync(session, row, descriptor, command, json.Options, ct).ConfigureAwait(false);

        // The read, the merge and the write commit together, or two merges outside a unit of work could lose one.
        await using var transaction = await database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var merged = await MergeAsync(transaction, row, descriptor, command, json.Options, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return merged;
    }

    private static async Task<EnqueuedJob> MergeAsync(ISqlStatementSession on, JobRow row, JobDescriptor descriptor,
        object command, System.Text.Json.JsonSerializerOptions json, CancellationToken ct) {
        var provider = await JobStatements.ProviderOfAsync(on, ct).ConfigureAwait(false);
        // A job that waits under a former name is merged into and keeps that name (UpdateUnderFormerNameAsync says why).
        var names = JobStatements.NamesOf(descriptor, row.Name);
        for (var round = 0; round < MergeRounds; round++) {
            var waiting = await JobStatements.SingleWaitingAsync(on, provider, row.TenantId, names, row.JobKey, null, ct)
                .ConfigureAwait(false);
            if (waiting is not null) {
                var merged = descriptor.Merge!(descriptor.Deserialize(waiting.Command, json), command);
                var text = descriptor.Serialize(merged, json);
                var updated = await on.ExecuteAsync(
                        $"""
                         UPDATE {JobRow.Table}
                         SET command = {text}, due_on_utc = {row.DueOnUtc}, failures = 0, losses = 0, error = NULL,
                             trace_parent = {row.TraceParent}, enqueued_by = {row.EnqueuedBy}
                         WHERE id = {waiting.Id} AND state = {JobStates.Waiting}
                         """,
                        ct)
                    .ConfigureAwait(false);
                if (updated == 1) return new EnqueuedJob { Id = waiting.Id, Outcome = EnqueueOutcome.Merged };

                continue;
            }

            // Another enqueue may insert first; then its row is the waiting one, and the next round merges into it.
            var inserted = await on.QueryValueOrDefaultAsync<Guid?>(
                    $"""
                     {Insert(row)}
                     {JobStatements.SingleWaitingConflict} DO NOTHING
                     RETURNING id
                     """,
                    ct)
                .ConfigureAwait(false);
            if (inserted is not null) return new EnqueuedJob { Id = row.Id, Outcome = EnqueueOutcome.Created };
        }

        throw new InvalidOperationException(
            $"The job '{row.Name}' could not be merged into its waiting job: concurrent enqueues kept changing it.");
    }

    private static SqlStatement Insert(JobRow row) {
        return new SqlStatement(
            $"""
             INSERT INTO {JobRow.Table} (id, name, job_key, queue, command, state, single_waiting, due_on_utc, attempt,
                 failures, losses, worker_id, cancel_requested, enqueued_on_utc, started_on_utc, ended_on_utc, error,
                 trace_parent, enqueued_by, tenant_id, planned_for, schedule_name)
             VALUES ({row.Id}, {row.Name}, {row.JobKey}, {row.Queue}, {row.Command}, {row.State}, {row.SingleWaiting},
                 {row.DueOnUtc}, 0, 0, 0, NULL, {false}, {row.EnqueuedOnUtc}, NULL, NULL, NULL, {row.TraceParent},
                 {row.EnqueuedBy}, {row.TenantId}, {row.PlannedFor}, {row.ScheduleName})
             """);
    }

    // FR-048: the end of a waiting job is counted once it committed: after the caller's commit, at once without a
    // transaction, and not at all in a transaction whose commit the store cannot follow, such as a test scope's.
    private async Task CountCancelledAsync(Guid id, CancellationToken ct) {
        if (await session.FindAsync(JobRow.ByKey(id), ct).ConfigureAwait(false) is not { } row) return;

        var name = JobTelemetry.NameOf(catalog, row.Name);
        var queue = row.Queue;
        if (session.CurrentTransaction is null) {
            JobTelemetry.RecordWritten(name, queue, JobStates.Cancelled, failedAttempt: false);
            return;
        }

        if (services.GetService(typeof(IAfterCommit)) is AfterCommitWork afterCommit && afterCommit.OwnFrame() is not null)
            afterCommit.Enqueue(_ => {
                JobTelemetry.RecordWritten(name, queue, JobStates.Cancelled, failedAttempt: false);
                return ValueTask.CompletedTask;
            });
    }

    // After the commit when a handler's unit of work holds the write, at once otherwise: a worker that is woken before
    // the commit would not see the job.
    private void WakeAfterCommit() {
        WakeAfterCommit(session, services, wakeUp);
    }

    /// <summary>Wakes this node's worker once the caller's transaction committed, or now outside one.</summary>
    internal static void WakeAfterCommit(ISqlSession session, IServiceProvider services, JobWakeUp wakeUp) {
        if (session.CurrentTransaction is not null
            && services.GetService(typeof(IAfterCommit)) is AfterCommitWork afterCommit
            && afterCommit.OwnFrame() is not null) {
            afterCommit.Enqueue(_ => {
                wakeUp.Signal();
                return ValueTask.CompletedTask;
            });
            return;
        }

        wakeUp.Signal();
    }
}

/// <summary>Wakes this node's worker: after an enqueue committed, or a run ended and freed a place.</summary>
internal sealed class JobWakeUp {
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Signal() {
        if (_signal.CurrentCount == 0) {
            try {
                _signal.Release();
            }
            catch (SemaphoreFullException) {
                // Another signal got in first; one wake-up is enough.
            }
        }
    }

    /// <summary>Waits for a signal or <paramref name="timeout"/>.</summary>
    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) {
        return _signal.WaitAsync(timeout, ct);
    }
}
