using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.AmbientTenant;
using Elarion.Sql;

namespace Elarion.Workflows;

/// <summary>
/// <see cref="IWorkflows"/> on the run and step tables and the queue (spec 0083): a start writes the run's row and the
/// message of its first advance in one transaction, the caller's when it has one (FR-005).
/// </summary>
/// <remarks>
/// One open run per workflow, tenant and key (FR-006) rests on the unique index of latest runs: a start inserts its run as
/// the latest with <c>ON CONFLICT DO NOTHING</c>. On PostgreSQL a second start of the key waits at the index for the
/// first one's commit and then finds its run; a start that finds the latest run ended takes the mark from it with a
/// guarded update, which a concurrent start of the key waits for and then finds done. SQLite has one writer. A run
/// started under a former name of the workflow is found too, by every name of the workflow.
/// <para>
/// Where the host keeps a store per tenant, a run is kept in the store of the tenant it was started in, and its
/// messages with it. The application's own store, the tenant catalog,
/// has no workflow tables: a start, a read or a find in no tenant or in the system scope is refused, naming why, before
/// a statement is sent.
/// </para>
/// </remarks>
internal sealed class SqlWorkflows(
    ISqlSession session,
    IUnitOfWork unitOfWork,
    WorkflowCatalog catalog,
    WorkflowRunStore runs,
    IQueueStore queue,
    IJobs jobs,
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

        var workflow = catalog.For(workflowType);
        RefuseOutsideTenant($"The workflow '{workflow.Name}' cannot be started");
        var stored = workflow.SerializeInput(input, json.Options);
        var tenantId = TenantLabel.Read(services) ?? "";
        string[] names = [workflow.Name, .. workflow.Aliases];
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        for (var round = 1; round <= StartRounds; round++) {
            // The latest run of the key under every name of the workflow: one that is open answers the start; one that
            // ended gives up the mark, guarded, so of two starts that read it ended, one takes it and the other finds the
            // new run in its next round.
            var latest = await LatestAsync(tenantId, names, key, ct).ConfigureAwait(false);
            if (latest.FirstOrDefault(static run => run.IsOpen) is { } open) {
                await scope.CommitAsync(ct).ConfigureAwait(false);
                return new WorkflowStart { RunId = open.Id, Outcome = WorkflowStartOutcome.AlreadyRunning };
            }

            foreach (var ended in latest)
                await session.ExecuteAsync(
                        $"UPDATE elarion_workflow_runs SET latest = {false} WHERE id = {ended.Id} AND latest",
                        ct)
                    .ConfigureAwait(false);

            // A start of the key that has not committed holds its index entry: this insert waits for it, and adds nothing
            // once it committed.
            var now = time.GetUtcNow();
            var started = await session.QueryFirstOrDefaultAsync<WorkflowRunHead>(
                    $"""
                     INSERT INTO elarion_workflow_runs
                         (id, tenant_id, workflow, run_key, latest, started_on_utc, input, state, advances, trace_parent)
                     VALUES ({Guid.CreateVersion7(now)}, {tenantId}, {workflow.Name}, {key}, {true}, {now}, {stored},
                         {WorkflowRunStates.Running}, {0}, {Activity.Current?.Id})
                     ON CONFLICT (tenant_id, workflow, run_key) WHERE latest DO NOTHING
                     RETURNING {WorkflowRunHead.Columns}
                     """,
                    ct)
                .ConfigureAwait(false);
            if (started is null) continue;

            await runs.WakeAsync(started, ct).ConfigureAwait(false);
            runs.Tell(started, started.ShownState);
            // FR-048: counted once it committed.
            if (WorkflowTelemetry.Started.Enabled)
                WorkflowsCommitted.AfterCommit(session, services, new WorkflowCount(workflow.Name, null));
            await scope.CommitAsync(ct).ConfigureAwait(false);
            return new WorkflowStart { RunId = started.Id, Outcome = WorkflowStartOutcome.Started };
        }

        throw new InvalidOperationException(
            $"The run of the workflow '{workflow.Name}' with the key '{key}' could not be started: other starts of the key "
            + $"ended and began runs {StartRounds} times while this one read them. Try again.");
    }

    /// <inheritdoc />
    public async ValueTask<WorkflowRunInfo?> GetAsync(Guid runId, CancellationToken ct = default) {
        RefuseOutsideTenant($"The run {runId} cannot be read");
        var tenant = TenantLabel.Read(services);
        var run = await session.QueryFirstOrDefaultAsync<WorkflowRunView>(
                $"""
                 SELECT {WorkflowRunView.Columns} FROM elarion_workflow_runs
                 WHERE id = {runId}{TenantLabel.Matches(tenant)}
                 """,
                ct)
            .ConfigureAwait(false);
        return run is null ? null : run.ToInfo(await StepsAsync(run.Id, ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async ValueTask<WorkflowRunInfo?> FindAsync<TWorkflow>(string key, CancellationToken ct = default)
        where TWorkflow : class {
        ArgumentNullException.ThrowIfNull(key);
        var workflow = catalog.For(typeof(TWorkflow));
        RefuseOutsideTenant($"The runs of the workflow '{workflow.Name}' cannot be found");
        string[] names = [workflow.Name, .. workflow.Aliases];
        var tenant = TenantLabel.Read(services);
        var run = await session.QueryFirstOrDefaultAsync<WorkflowRunView>(
                $"""
                 SELECT {WorkflowRunView.Columns} FROM elarion_workflow_runs
                 WHERE workflow IN {names} AND run_key = {key} AND latest{TenantLabel.Matches(tenant)}
                 ORDER BY started_on_utc DESC, id DESC
                 LIMIT 1
                 """,
                ct)
            .ConfigureAwait(false);
        return run is null ? null : run.ToInfo(await StepsAsync(run.Id, ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public ValueTask<WorkflowSignalOutcome> SignalAsync<T>(Signal<T> signal, string key, T value,
        CancellationToken ct = default) where T : class {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var workflow = catalog.ForSignal(signal);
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
        return SendAsync(signal, stored, token => LatestAsync(workflow, key, token), ct);
    }

    /// <inheritdoc />
    public ValueTask<WorkflowSignalOutcome> SignalAsync<T>(Signal<T> signal, Guid runId, T value,
        CancellationToken ct = default) where T : class {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(value);
        var workflow = catalog.ForSignal(signal);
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
        return SendAsync(signal, stored, async token => {
            if (await ByIdAsync(runId, token).ConfigureAwait(false) is not { } run) return null;

            // A signal is the declaration of one workflow (FR-017): sent to a run of another, no wait would answer it.
            if (!catalog.TryGetByName(run.Workflow, out var owner) || !ReferenceEquals(owner, workflow))
                throw new ArgumentException(
                    $"The signal '{signal.Name}' belongs to the workflow '{workflow.Name}', and the run {runId} is a run of "
                    + $"'{run.Workflow}': send a signal that its own workflow declares.", nameof(signal));

            return run;
        }, ct);
    }

    // FR-020: the signal is written in the caller's transaction when there is one, under the lock of the run's row, and
    // the run is made to go on in the same transaction. An advance that runs meanwhile takes the signal at its next wait,
    // or the advance after it does. The lock also gives the signals of a run their order.
    private async ValueTask<WorkflowSignalOutcome> SendAsync(Signal signal, string stored,
        Func<CancellationToken, ValueTask<WorkflowRunHead?>> find, CancellationToken ct) {
        await TenantLabel.SaveCallersRowsAsync(services, ct).ConfigureAwait(false);
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var outcome = await SendInAsync(signal, stored, find, ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return outcome;
    }

    private async ValueTask<WorkflowSignalOutcome> SendInAsync(Signal signal, string stored,
        Func<CancellationToken, ValueTask<WorkflowRunHead?>> find, CancellationToken ct) {
        if (await find(ct).ConfigureAwait(false) is not { } found) return WorkflowSignalOutcome.NoSuchRun;

        // The run may have ended between the two reads: nothing is kept, as for a run that had ended before.
        if (await runs.LockAsync(found.Id, ct).ConfigureAwait(false) is not { IsOpen: true } run)
            return WorkflowSignalOutcome.Finished;

        await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_workflow_signals (run_id, name, value, sent_on_utc)
                 VALUES ({run.Id}, {signal.Name}, {stored}, {time.GetUtcNow()})
                 """,
                ct)
            .ConfigureAwait(false);
        await runs.WakeAsync(run, ct).ConfigureAwait(false);
        runs.Tell(run, run.ShownState);
        return WorkflowSignalOutcome.Accepted;
    }

    /// <inheritdoc />
    public ValueTask<WorkflowCancelOutcome> CancelAsync(Guid runId, bool undo, CancellationToken ct = default) {
        RefuseOutsideTenant($"The run {runId} cannot be cancelled");
        return CancelAsync(undo, token => ByIdAsync(runId, token), ct);
    }

    /// <inheritdoc />
    public ValueTask<WorkflowCancelOutcome> CancelAsync<TWorkflow>(string key, bool undo, CancellationToken ct = default)
        where TWorkflow : class {
        ArgumentNullException.ThrowIfNull(key);
        var workflow = catalog.For(typeof(TWorkflow));
        RefuseOutsideTenant($"The run of the workflow '{workflow.Name}' with the key '{key}' cannot be cancelled");
        return CancelAsync(undo, token => LatestAsync(workflow, key, token), ct);
    }

    private async ValueTask<WorkflowCancelOutcome> CancelAsync(bool undo,
        Func<CancellationToken, ValueTask<WorkflowRunHead?>> find, CancellationToken ct) {
        await TenantLabel.SaveCallersRowsAsync(services, ct).ConfigureAwait(false);
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var outcome = await CancelInAsync(undo, find, ct).ConfigureAwait(false);
        await scope.CommitAsync(ct).ConfigureAwait(false);
        return outcome;
    }

    // FR-028: written in the caller's transaction when there is one, under the lock of the run's row and of its messages. An advance
    // that runs reads the choice whenever it locks the row, so a cancel that races one is seen by it or by the next; none begins
    // before the cancel commits.
    private async ValueTask<WorkflowCancelOutcome> CancelInAsync(bool undo,
        Func<CancellationToken, ValueTask<WorkflowRunHead?>> find, CancellationToken ct) {
        if (await find(ct).ConfigureAwait(false) is not { } found) return WorkflowCancelOutcome.NotFound;
        if (!found.IsOpen) return WorkflowCancelOutcome.AlreadyEnded;

        // Before the run's row is locked: the end of a job locks the job first and the run after it (WorkflowStepJobs).
        var cancelledJob = await CancelStepJobAsync(found.Id, null, ct).ConfigureAwait(false);
        if (await runs.LockAsync(found.Id, ct).ConfigureAwait(false) is not { IsOpen: true } run)
            return WorkflowCancelOutcome.AlreadyEnded;

        // An advance may have sent a step as a job before the lock. Its end cannot be under way for long yet, and should the
        // two still wait for each other, the database ends one of them.
        await CancelStepJobAsync(run.Id, cancelledJob, ct).ConfigureAwait(false);

        var messages = await runs.LockMessagesAsync(run, ct).ConfigureAwait(false);
        var advancing = messages.Where(static message => message.State == MessageState.Running).ToList();
        var mode = undo ? WorkflowCancelModes.Undo : WorkflowCancelModes.End;
        await session.ExecuteAsync($"UPDATE elarion_workflow_runs SET cancel_mode = {mode} WHERE id = {run.Id}", ct)
            .ConfigureAwait(false);
        if (advancing.Count == 0 && !undo) {
            foreach (var message in messages) await queue.CancelAsync(message.Id, ct).ConfigureAwait(false);
            // An undo that had begun did not complete.
            await runs.EndAsync(run, WorkflowRunStates.Cancelled,
                AppError.Conflict($"The run {run.Id} of the workflow '{catalog.CurrentName(run.Workflow)}' was cancelled.",
                    WorkflowErrors.Cancelled), undoIncomplete: run.Undoing, ct).ConfigureAwait(false);
            return WorkflowCancelOutcome.Cancelled;
        }

        // The next advance does what the cancel says, also when the one that runs does not notice it any more.
        await runs.WakeAsync(run, ct).ConfigureAwait(false);
        runs.Tell(run, run.ShownState);
        foreach (var message in advancing) await queue.CancelAsync(message.Id, ct).ConfigureAwait(false);
        return advancing.Count == 0 ? WorkflowCancelOutcome.Undoing : WorkflowCancelOutcome.StopRequested;
    }

    // The job a step or an undo runs as: one that waits never runs, and one that runs is asked to stop. A record that waits
    // for a signal or a time has a deadline; one that waits for a job has none.
    private async ValueTask<Guid?> CancelStepJobAsync(Guid runId, Guid? except, CancellationToken ct) {
        var stepId = await session.QueryValueOrDefaultAsync<Guid?>(
                $"""
                 SELECT step_id FROM elarion_workflow_steps
                 WHERE run_id = {runId} AND state = {WorkflowStepStates.Waiting} AND until_on_utc IS NULL
                 """,
                ct)
            .ConfigureAwait(false);
        if (stepId is { } id && id != except) await jobs.CancelAsync(id, ct).ConfigureAwait(false);
        return stepId;
    }

    // The run by its id, if the caller sees it (FR-007).
    private async ValueTask<WorkflowRunHead?> ByIdAsync(Guid runId, CancellationToken ct) {
        return await session.QueryFirstOrDefaultAsync<WorkflowRunHead>(
                $"""
                 SELECT {WorkflowRunHead.Columns} FROM elarion_workflow_runs
                 WHERE id = {runId}{TenantLabel.Matches(TenantLabel.Read(services))}
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The latest run of <paramref name="key"/> in the caller's tenant, under every name of the workflow, as a start finds
    /// it; an open one before an ended one.
    /// </summary>
    internal async ValueTask<WorkflowRunHead?> LatestAsync(WorkflowDescriptor workflow, string key, CancellationToken ct) {
        var latest = await LatestAsync(TenantLabel.Read(services) ?? "", [workflow.Name, .. workflow.Aliases], key, ct)
            .ConfigureAwait(false);
        return latest.OrderByDescending(static run => run.IsOpen).FirstOrDefault();
    }

    private Task<List<WorkflowRunHead>> LatestAsync(string tenantId, string[] names, string key, CancellationToken ct) {
        return session.QueryAsync<WorkflowRunHead>(
            $"""
             SELECT {WorkflowRunHead.Columns} FROM elarion_workflow_runs
             WHERE tenant_id = {tenantId} AND workflow IN {names} AND run_key = {key} AND latest
             """,
            ct);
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
        if (!WorkflowRunStore.IsOutsideTenant(services)) return;

        throw new InvalidOperationException(
            what + " in no tenant or in the system scope: where the host keeps a store per tenant, workflows run only "
            + "inside a tenant. A run is kept in the store of the tenant it was started in, and the "
            + "application's own store (the tenant catalog) has no workflow tables. Enter the tenant first "
            + "(ITenantContext.Scope, or the scope ITenantLoop hands out).");
    }

    private async Task<IReadOnlyList<WorkflowStepInfo>> StepsAsync(Guid runId, CancellationToken ct) {
        var steps = await session.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {runId} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        return [.. steps.Select(static step => step.ToInfo())];
    }
}
