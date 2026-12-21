// ELMOD035: the statements join the Jobs module's own jobs table, which JobTables picks at run time from its two sets.
#pragma warning disable ELMOD035

using System.Globalization;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Workflows;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Jobs;
using Elarion.Sql;

namespace Elarion.Workflows;

/// <summary>
/// <see cref="IWorkflows"/> on the job store (spec 0083): a start writes the run's row and its job's row in one
/// transaction, the caller's when it has one (FR-005), and the reads join the run with its job.
/// </summary>
/// <remarks>
/// One open run per workflow, tenant and key (FR-006) rests on the unique index of latest runs: a start inserts its run as
/// the latest with <c>ON CONFLICT DO NOTHING</c>. On PostgreSQL a second start of the key waits at the index for the
/// first one's commit and then finds its run; a start that finds the latest run ended takes the mark from it with a
/// guarded update, which a concurrent start of the key waits for and then finds done. SQLite has one writer. A run
/// started under a former name of the workflow is found too, by every name of the workflow.
/// <para>
/// Where the host keeps a store per tenant, a run is kept in the store of the tenant it was started in, with its job, as
/// every job is that is not of the application's own store (spec 0070). The application's own store, the tenant catalog,
/// has no workflow tables: a start, a read or a find in no tenant or in the system scope is refused, naming why, before
/// a statement is sent.
/// </para>
/// </remarks>
internal sealed class SqlWorkflows(
    ISqlSession session,
    ISqlDatabase database,
    WorkflowCatalog catalog,
    IElarionJsonSerialization json,
    TimeProvider time,
    IServiceProvider services) : IWorkflows {
    /// <summary>The longest key of a run, in characters.</summary>
    public const int MaxKeyLength = 256;

    // A start loses a round only to a start of the same key that committed in between; a few rounds settle any race.
    private const int StartRounds = 5;

    /// <inheritdoc />
    public ValueTask<WorkflowStart> StartAsync<TWorkflow, TInput>(TInput input, string key,
        CancellationToken ct = default)
        where TWorkflow : class, IWorkflow<TInput>
        where TInput : class {
        ArgumentNullException.ThrowIfNull(input);
        return StartAsync(typeof(TWorkflow), input, key, ct);
    }

    /// <summary>
    /// Starts a run of the workflow class <paramref name="workflowType"/> with an input of its input type: what
    /// <see cref="StartAsync{TWorkflow, TInput}"/> does, and what the job of a workflow's schedule calls with the input the
    /// schedule created (FR-047).
    /// </summary>
    internal async ValueTask<WorkflowStart> StartAsync(Type workflowType, object input, string key, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length is 0 or > MaxKeyLength)
            throw new ArgumentException(
                $"A run's key names what the run is about (\"stack:7\"), from 1 to {MaxKeyLength} characters; this one has "
                + $"{key.Length}.", nameof(key));

        var (workflow, job) = catalog.For(workflowType);
        RefuseOutsideTenant($"The workflow '{workflow.Name}' cannot be started");
        var now = time.GetUtcNow();
        var tenant = TenantLabel.Read(services);
        var row = SqlJobs.NewRow(job, input, json.Options, now, now,
            services.GetService(typeof(ICurrentUser)) is ICurrentUser { IsAuthenticated: true } user ? user.UserId : null,
            tenant);

        await using var store = JobStores.Open(services, session, database, ownStore: false, refuseIn: job);
        WorkflowStart start;
        if (store.Session.CurrentTransaction is not null) {
            start = await StartInAsync(store.Session, store.Tables, workflow, row, key, tenant, now, ct).ConfigureAwait(false);
        } else {
            await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            start = await StartInAsync(transaction, store.Tables, workflow, row, key, tenant, now, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        if (start.Outcome == WorkflowStartOutcome.Started) {
            // The run's first advance is due now: the same wake-up and client event as a new job, after the commit.
            SqlJobs.EnqueuedAfterCommit(store.Session, store.Services, store.Key, row.Queue, row.DueOnUtc);
            JobChangeFeed.AfterCommit(store.Session, store.Services, JobChange.Of(row, store.Key));
            // FR-048: counted once it committed.
            if (WorkflowTelemetry.Started.Enabled)
                WorkflowsCommitted.AfterCommit(store.Session, store.Services, new WorkflowCount(workflow.Name, null));
        }

        return start;
    }

    private static async Task<WorkflowStart> StartInAsync(ISqlStatementSession on, JobTables tables,
        WorkflowDescriptor workflow, JobRow row, string key, string? tenant, DateTimeOffset now, CancellationToken ct) {
        var tenantId = tenant ?? "";
        string[] names = [workflow.Name, .. workflow.Aliases];
        for (var round = 1; round <= StartRounds; round++) {
            // The latest run of the key under every name of the workflow: one that is open answers the start; one that
            // ended gives up the mark, guarded, so of two starts that read it ended, one takes it and the other finds the
            // new run in its next round.
            var latest = await on.QueryAsync<WorkflowLatestRun>(
                    $"""
                     SELECT r.id, j.state FROM elarion_workflow_runs r LEFT JOIN {tables.Jobs} j ON j.id = r.id
                     WHERE r.tenant_id = {tenantId} AND r.workflow IN {names} AND r.run_key = {key} AND r.latest
                     """,
                    ct)
                .ConfigureAwait(false);
            if (latest.FirstOrDefault(static run => WorkflowStates.IsOpen(run.State)) is { } open)
                return new WorkflowStart { RunId = open.Id, Outcome = WorkflowStartOutcome.AlreadyRunning };

            foreach (var ended in latest)
                await on.ExecuteAsync(
                        $"UPDATE elarion_workflow_runs SET latest = {false} WHERE id = {ended.Id} AND latest",
                        ct)
                    .ConfigureAwait(false);

            // A start of the key that has not committed holds its index entry: this insert waits for it, and adds nothing
            // once it committed. The job's row follows; its reference from the run is checked at the commit.
            var inserted = await on.QueryValueOrDefaultAsync<Guid?>(
                    $"""
                     INSERT INTO elarion_workflow_runs (id, tenant_id, workflow, run_key, latest, started_on_utc)
                     VALUES ({row.Id}, {tenantId}, {workflow.Name}, {key}, {true}, {now})
                     ON CONFLICT (tenant_id, workflow, run_key) WHERE latest DO NOTHING
                     RETURNING id
                     """,
                    ct)
                .ConfigureAwait(false);
            if (inserted is null) continue;

            await tables.InsertAsync(on, row, ct).ConfigureAwait(false);
            return new WorkflowStart { RunId = row.Id, Outcome = WorkflowStartOutcome.Started };
        }

        throw new InvalidOperationException(
            $"The run of the workflow '{workflow.Name}' with the key '{key}' could not be started: other starts of the key "
            + $"ended and began runs {StartRounds} times while this one read them. Try again.");
    }

    /// <inheritdoc />
    public async ValueTask<WorkflowRunInfo?> GetAsync(Guid runId, CancellationToken ct = default) {
        RefuseOutsideTenant($"The run {runId} cannot be read");
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        var tenant = TenantLabel.Read(services);
        var run = await store.Session.QueryFirstOrDefaultAsync<WorkflowRunView>(
                $"""
                 SELECT {WorkflowRunView.JoinedColumns} FROM elarion_workflow_runs r JOIN {store.Tables.Jobs} j ON j.id = r.id
                 WHERE r.id = {runId}{OfTenant(tenant)}
                 """,
                ct)
            .ConfigureAwait(false);
        return run is null ? null : run.ToInfo(await StepsAsync(store.Session, run.Id, ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async ValueTask<WorkflowRunInfo?> FindAsync<TWorkflow>(string key, CancellationToken ct = default)
        where TWorkflow : class {
        ArgumentNullException.ThrowIfNull(key);
        var (workflow, _) = catalog.For(typeof(TWorkflow));
        RefuseOutsideTenant($"The runs of the workflow '{workflow.Name}' cannot be found");
        string[] names = [workflow.Name, .. workflow.Aliases];
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        var tenant = TenantLabel.Read(services);
        var run = await store.Session.QueryFirstOrDefaultAsync<WorkflowRunView>(
                $"""
                 SELECT {WorkflowRunView.JoinedColumns} FROM elarion_workflow_runs r JOIN {store.Tables.Jobs} j ON j.id = r.id
                 WHERE r.workflow IN {names} AND r.run_key = {key} AND r.latest{OfTenant(tenant)}
                 ORDER BY r.started_on_utc DESC, r.id DESC
                 LIMIT 1
                 """,
                ct)
            .ConfigureAwait(false);
        return run is null ? null : run.ToInfo(await StepsAsync(store.Session, run.Id, ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public ValueTask<WorkflowSignalOutcome> SignalAsync<T>(Signal<T> signal, string key, T value,
        CancellationToken ct = default) where T : class {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var (workflow, _) = catalog.ForSignal(signal);
        RefuseOutsideTenant($"The signal '{signal.Name}' of the workflow '{workflow.Name}' cannot be sent");
        return SignalStoredAsync(workflow, signal, Serialize(signal, value), key, ct);
    }

    /// <summary>
    /// Sends a signal whose value is serialized already, as the store keeps it, to the latest run of
    /// <paramref name="key"/>: what <see cref="SignalAsync{T}(Signal{T}, string, T, CancellationToken)"/> does after it
    /// serialized the value, and what the operation <c>workflows.runs.signal</c> calls with the value it read.
    /// </summary>
    internal ValueTask<WorkflowSignalOutcome> SignalStoredAsync(WorkflowDescriptor workflow, Signal signal, string stored,
        string key, CancellationToken ct) {
        string[] names = [workflow.Name, .. workflow.Aliases];
        var tenantId = TenantLabel.Read(services) ?? "";
        // The latest run of the key, under every name of the workflow, as a start finds it.
        return SendAsync(signal, stored, async (on, tables, token) => (await on.QueryAsync<WorkflowLatestRun>(
                    $"""
                     SELECT r.id, j.state FROM elarion_workflow_runs r LEFT JOIN {tables.Jobs} j ON j.id = r.id
                     WHERE r.tenant_id = {tenantId} AND r.workflow IN {names} AND r.run_key = {key} AND r.latest
                     """,
                    token)
                .ConfigureAwait(false))
            .OrderByDescending(static run => WorkflowStates.IsOpen(run.State))
            .FirstOrDefault(), ct);
    }

    /// <inheritdoc />
    public ValueTask<WorkflowSignalOutcome> SignalAsync<T>(Signal<T> signal, Guid runId, T value,
        CancellationToken ct = default) where T : class {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(value);
        var (workflow, _) = catalog.ForSignal(signal);
        RefuseOutsideTenant($"The signal '{signal.Name}' cannot be sent to the run {runId}");
        return SignalStoredAsync(workflow, signal, Serialize(signal, value), runId, ct);
    }

    /// <summary>
    /// Sends a signal whose value is serialized already, as the store keeps it, to the run <paramref name="runId"/>: what
    /// <see cref="SignalAsync{T}(Signal{T}, Guid, T, CancellationToken)"/> does after it serialized the value, and what the
    /// operation <c>workflows.runs.signal</c> calls with the value it read.
    /// </summary>
    internal ValueTask<WorkflowSignalOutcome> SignalStoredAsync(WorkflowDescriptor workflow, Signal signal, string stored,
        Guid runId, CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        return SendAsync(signal, stored, async (on, tables, token) => {
            var run = await on.QueryFirstOrDefaultAsync<WorkflowSignalTarget>(
                    $"""
                     SELECT r.id, r.workflow, j.state FROM elarion_workflow_runs r LEFT JOIN {tables.Jobs} j ON j.id = r.id
                     WHERE r.id = {runId}{OfTenant(tenant)}
                     """,
                    token)
                .ConfigureAwait(false);
            if (run is null) return null;

            // A signal is the declaration of one workflow (FR-017): sent to a run of another, no wait would answer it.
            if (!catalog.TryGetByName(run.Workflow, out var owner) || !ReferenceEquals(owner, workflow))
                throw new ArgumentException(
                    $"The signal '{signal.Name}' belongs to the workflow '{workflow.Name}', and the run {runId} is a run of "
                    + $"'{run.Workflow}': send a signal that its own workflow declares.", nameof(signal));

            return new WorkflowLatestRun { Id = run.Id, State = run.State };
        }, ct);
    }

    // FR-020: the signal is written in the caller's transaction when there is one, after the run's job row was locked
    // (an update lock on PostgreSQL, the one writer on SQLite), and a run that waits is made due in the same transaction.
    // A run that is advancing gets the signal at its next wait; if its advance ends waiting first, that end locks the row
    // after this transaction committed and finds the signal (SignalWait), so it is never lost in between. The update lock,
    // not a share lock, puts two senders to one run in a row: each would otherwise wait for the other's share lock to
    // make the run due, a deadlock; and the signals of a run get their order from the order the senders held the row.
    private async ValueTask<WorkflowSignalOutcome> SendAsync(Signal signal, string stored,
        Func<ISqlStatementSession, JobTables, CancellationToken, Task<WorkflowLatestRun?>> find, CancellationToken ct) {
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        var now = time.GetUtcNow();
        (WorkflowSignalOutcome Outcome, string? Queue) sent;
        if (store.Session.CurrentTransaction is not null) {
            sent = await SendInAsync(store.Session, store.Tables, signal, stored, find, now, ct).ConfigureAwait(false);
        } else {
            await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            sent = await SendInAsync(transaction, store.Tables, signal, stored, find, now, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        // The same wake-up as a job that became due, after the commit: the worker of this node looks at once.
        if (sent.Queue is { } queue) SqlJobs.EnqueuedAfterCommit(store.Session, store.Services, store.Key, queue, now);
        return sent.Outcome;
    }

    private static async Task<(WorkflowSignalOutcome Outcome, string? Queue)> SendInAsync(ISqlStatementSession on,
        JobTables tables, Signal signal, string stored,
        Func<ISqlStatementSession, JobTables, CancellationToken, Task<WorkflowLatestRun?>> find, DateTimeOffset now,
        CancellationToken ct) {
        var run = await find(on, tables, ct).ConfigureAwait(false);
        if (run is null) return (WorkflowSignalOutcome.NoSuchRun, null);
        if (!WorkflowStates.IsOpen(run.State)) return (WorkflowSignalOutcome.Finished, null);

        var provider = await JobStatements.ProviderOfAsync(on, ct).ConfigureAwait(false);
        var job = await on.QueryFirstOrDefaultAsync<WorkflowRunJob>(
                $"SELECT id, state, queue FROM {tables.Jobs} WHERE id = {run.Id}{JobStatements.ForUpdate(provider)}", ct)
            .ConfigureAwait(false);
        // The run ended between the two reads: nothing is kept, as for a run that had ended before.
        if (job is null || !WorkflowStates.IsOpen(job.State)) return (WorkflowSignalOutcome.Finished, null);

        await on.ExecuteAsync(
                $"""
                 INSERT INTO elarion_workflow_signals (run_id, name, value, sent_on_utc)
                 VALUES ({run.Id}, {signal.Name}, {stored}, {now})
                 """,
                ct)
            .ConfigureAwait(false);
        var woken = await on.ExecuteAsync(
                $"""
                 UPDATE {tables.Jobs} SET due_on_utc = {now}
                 WHERE id = {run.Id} AND state = {JobStates.Waiting} AND due_on_utc > {now}
                 """,
                ct)
            .ConfigureAwait(false);
        return (WorkflowSignalOutcome.Accepted, woken > 0 ? job.Queue : null);
    }

    /// <inheritdoc />
    public ValueTask<WorkflowCancelOutcome> CancelAsync(Guid runId, bool undo, CancellationToken ct = default) {
        RefuseOutsideTenant($"The run {runId} cannot be cancelled");
        var tenant = TenantLabel.Read(services);
        return CancelAsync(undo, async (on, tables, token) => await on.QueryFirstOrDefaultAsync<WorkflowLatestRun>(
                $"""
                 SELECT r.id, j.state FROM elarion_workflow_runs r LEFT JOIN {tables.Jobs} j ON j.id = r.id
                 WHERE r.id = {runId}{OfTenant(tenant)}
                 """,
                token)
            .ConfigureAwait(false), ct);
    }

    /// <inheritdoc />
    public ValueTask<WorkflowCancelOutcome> CancelAsync<TWorkflow>(string key, bool undo, CancellationToken ct = default)
        where TWorkflow : class {
        ArgumentNullException.ThrowIfNull(key);
        var (workflow, _) = catalog.For(typeof(TWorkflow));
        RefuseOutsideTenant($"The run of the workflow '{workflow.Name}' with the key '{key}' cannot be cancelled");
        string[] names = [workflow.Name, .. workflow.Aliases];
        var tenantId = TenantLabel.Read(services) ?? "";
        // The latest run of the key, under every name of the workflow, as a start and a signal find it.
        return CancelAsync(undo, async (on, tables, token) => (await on.QueryAsync<WorkflowLatestRun>(
                    $"""
                     SELECT r.id, j.state FROM elarion_workflow_runs r LEFT JOIN {tables.Jobs} j ON j.id = r.id
                     WHERE r.tenant_id = {tenantId} AND r.workflow IN {names} AND r.run_key = {key} AND r.latest
                     """,
                    token)
                .ConfigureAwait(false))
            .OrderByDescending(static run => WorkflowStates.IsOpen(run.State))
            .FirstOrDefault(), ct);
    }

    // FR-028: written in the caller's transaction when there is one. The job a step runs as is cancelled, or asked to stop,
    // first: its end wakes the run through the trigger on the jobs table, which locks the job's row before the run's, and
    // this statement keeps that order. Then the run's job row is locked as a signal locks it, and the cancel's choice is
    // written to the run's row: an advance reads it when it starts, and the end of an advance that waits reads it under
    // the same lock (WorkflowWait), so a cancel racing that end is seen by it, or waits for it and finds the run waiting.
    private async ValueTask<WorkflowCancelOutcome> CancelAsync(bool undo,
        Func<ISqlStatementSession, JobTables, CancellationToken, Task<WorkflowLatestRun?>> find, CancellationToken ct) {
        await using var store = JobStores.Open(services, session, database, ownStore: false);
        var now = time.GetUtcNow();
        Cancel cancel;
        if (store.Session.CurrentTransaction is not null) {
            cancel = await CancelInAsync(store.Session, store.Tables, undo, find, now, ct).ConfigureAwait(false);
        } else {
            await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            cancel = await CancelInAsync(transaction, store.Tables, undo, find, now, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        // The client events of what ended, and the wake-ups, once the caller committed.
        foreach (var row in cancel.Ended) JobChangeFeed.AfterCommit(store.Session, store.Services, JobChange.Of(row, store.Key));
        // FR-048: a run that ended at once is counted once that committed, as the job store counts the ends it writes.
        if (cancel.EndedRun is { } ended && WorkflowTelemetry.Ended.Enabled)
            WorkflowsCommitted.AfterCommit(store.Session, store.Services, new WorkflowCount(
                catalog.TryGetByName(ended.Name, out var workflow) ? workflow.Name : ended.Name, JobTelemetry.Cancelled));
        if (cancel.DueQueue is { } queue) SqlJobs.EnqueuedAfterCommit(store.Session, store.Services, store.Key, queue, now);
        if (cancel.StopAsked && store.Services.GetService(typeof(JobWakeUp)) is JobWakeUp wakeUp)
            SqlJobs.WakeAfterCommit(store.Session, store.Services, wakeUp);
        return cancel.Outcome;
    }

    private static async Task<Cancel> CancelInAsync(ISqlStatementSession on, JobTables tables, bool undo,
        Func<ISqlStatementSession, JobTables, CancellationToken, Task<WorkflowLatestRun?>> find, DateTimeOffset now,
        CancellationToken ct) {
        var run = await find(on, tables, ct).ConfigureAwait(false);
        if (run is null) return new Cancel(WorkflowCancelOutcome.NotFound);
        if (!WorkflowStates.IsOpen(run.State)) return new Cancel(WorkflowCancelOutcome.AlreadyEnded);

        // The job a step runs as, or an undo: it never runs when it waits, and is asked to stop when it runs.
        var ended = await on.QueryAsync<JobChangeRow>(
                $"""
                 UPDATE {tables.Jobs} SET state = {JobStates.Cancelled}, ended_on_utc = {now}
                 WHERE parent_id = {run.Id} AND state = {JobStates.Waiting}
                 RETURNING {JobChangeRow.Columns}
                 """,
                ct)
            .ConfigureAwait(false);
        var stepStopAsked = await on.ExecuteAsync(
                $"""
                 UPDATE {tables.Jobs} SET cancel_requested = {true}
                 WHERE parent_id = {run.Id} AND state = {JobStates.Running}
                 """,
                ct)
            .ConfigureAwait(false) > 0;

        var provider = await JobStatements.ProviderOfAsync(on, ct).ConfigureAwait(false);
        var job = await on.QueryFirstOrDefaultAsync<WorkflowRunJob>(
                $"SELECT id, state, queue FROM {tables.Jobs} WHERE id = {run.Id}{JobStatements.ForUpdate(provider)}", ct)
            .ConfigureAwait(false);
        // The run ended between the two reads.
        if (job is null || !WorkflowStates.IsOpen(job.State))
            return new Cancel(WorkflowCancelOutcome.AlreadyEnded, ended, StopAsked: stepStopAsked);

        var mode = undo ? WorkflowCancelModes.Undo : WorkflowCancelModes.End;
        if (job.State == JobStates.Waiting && !undo) {
            // Ended at once: an undo that had begun did not complete.
            await on.ExecuteAsync(
                    $"UPDATE elarion_workflow_runs SET cancel_mode = {mode}, undo_incomplete = undoing WHERE id = {run.Id}",
                    ct)
                .ConfigureAwait(false);
            var cancelled = await on.QueryAsync<JobChangeRow>(
                    $"""
                     UPDATE {tables.Jobs} SET state = {JobStates.Cancelled}, ended_on_utc = {now}
                     WHERE id = {run.Id} AND state = {JobStates.Waiting}
                     RETURNING {JobChangeRow.Columns}
                     """,
                    ct)
                .ConfigureAwait(false);
            return new Cancel(WorkflowCancelOutcome.Cancelled, [.. ended, .. cancelled], StopAsked: stepStopAsked) {
                EndedRun = cancelled.FirstOrDefault()
            };
        }

        await on.ExecuteAsync($"UPDATE elarion_workflow_runs SET cancel_mode = {mode} WHERE id = {run.Id}", ct)
            .ConfigureAwait(false);
        if (job.State == JobStates.Waiting) {
            // Due at once: the next advance runs the undos and ends the run as cancelled.
            var due = await on.ExecuteAsync(
                    $"""
                     UPDATE {tables.Jobs} SET due_on_utc = {now}
                     WHERE id = {run.Id} AND state = {JobStates.Waiting} AND due_on_utc > {now}
                     """,
                    ct)
                .ConfigureAwait(false);
            return new Cancel(WorkflowCancelOutcome.Undoing, ended, due > 0 ? job.Queue : null, stepStopAsked);
        }

        // An advance runs: the same request to stop as IJobs.CancelAsync writes, which the worker's lease renewal turns
        // into the cancellation of the advance's token, and which the advance's next hold of its job row sees.
        await on.ExecuteAsync(
                $"UPDATE {tables.Jobs} SET cancel_requested = {true} WHERE id = {run.Id} AND state = {JobStates.Running}",
                ct)
            .ConfigureAwait(false);
        return new Cancel(WorkflowCancelOutcome.StopRequested, ended, StopAsked: true);
    }

    // What a cancel did, and what it tells others after the commit.
    private sealed record Cancel(
        WorkflowCancelOutcome Outcome,
        IReadOnlyList<JobChangeRow>? EndedJobs = null,
        string? DueQueue = null,
        bool StopAsked = false) {
        public IReadOnlyList<JobChangeRow> Ended => EndedJobs ?? [];

        /// <summary>The run's job, when the cancel ended it at once.</summary>
        public JobChangeRow? EndedRun { get; init; }
    }

    // The value as the store keeps it, with the metadata of the composed host, at most 1 MB like a recorded answer.
    private string Serialize<T>(Signal<T> signal, T value) where T : class {
        byte[] bytes;
        try {
            bytes = JsonSerializer.SerializeToUtf8Bytes(value, json.GetTypeInfo<T>());
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or JsonException) {
            throw new InvalidOperationException(
                $"The value of the signal '{signal.Name}' cannot be stored as '{typeof(T).FullName}': {ex.Message} A "
                + "signal's value type needs JSON metadata in the composed host: declare it in the workflow's module.", ex);
        }

        if (bytes.Length > IWorkflowRun.MaxAnswerBytes)
            throw new ArgumentException(
                $"The value of the signal '{signal.Name}' is {bytes.Length.ToString("N0", CultureInfo.InvariantCulture)} "
                + $"bytes as JSON, over the limit of {IWorkflowRun.MaxAnswerBytes.ToString("N0", CultureInfo.InvariantCulture)} "
                + "bytes (1 MB) a recorded value has. Put a large value into blob storage, and send its reference.",
                nameof(value));

        return Encoding.UTF8.GetString(bytes);
    }

    // FR-007 under a store per tenant: the runs are in the tenants' stores only, so a call in no tenant or in the system
    // scope has no store with workflow tables. It is refused here, before the scope's session would send a statement to the
    // tenant catalog and fail on a table that is not there.
    private void RefuseOutsideTenant(string what) {
        if (!JobStores.ReadsOwnStore(services)) return;

        throw new InvalidOperationException(
            what + " in no tenant or in the system scope: where the host keeps a store per tenant, workflows run only "
            + "inside a tenant. A run is kept in the store of the tenant it was started in, with its job, and the "
            + "application's own store (the tenant catalog) has no workflow tables. Enter the tenant first "
            + "(ITenantContext.Scope, or the scope ITenantLoop hands out).");
    }

    // FR-007: a caller in a tenant sees that tenant's runs only; one in no tenant or in the system scope every run.
    private static SqlStatement OfTenant(string? tenant) {
        return tenant is null ? SqlStatement.Empty : new SqlStatement($" AND r.tenant_id = {tenant}");
    }

    private static async Task<IReadOnlyList<WorkflowStepInfo>> StepsAsync(ISqlStatementSession on, Guid runId,
        CancellationToken ct) {
        var steps = await on.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {runId} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        return [.. steps.Select(static step => step.ToInfo())];
    }
}
