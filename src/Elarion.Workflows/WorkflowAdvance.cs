using System.Runtime.ExceptionServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.Pipeline;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.StoredErrorJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Workflows;

/// <summary>
/// One advance of a workflow run (spec 0083): the dispatch of a message that makes the run go on. It reads the run and its
/// records, calls the method from its start with a <see cref="WorkflowRun"/>, and writes how the run goes on together with the
/// end of the message.
/// </summary>
/// <remarks>
/// <para>
/// <b>Replay.</b> Every advance calls the method from its start. A step of a name the run has a record of answers it; the
/// first step without a record runs its handler, is recorded, and the method goes on in the same advance: ending the
/// advance after a step would only add a claim and a replay per step. An advance of N new steps costs one claim.
/// </para>
/// <para>
/// <b>The fence (ADR-0325).</b> Every transaction the advance writes in locks the run's row, asks in the same statement whether
/// the message is still its own, and keeps the message until it commits (<see cref="WorkflowRunContext.HoldAsync"/>). So nobody
/// takes the message over between the two, the next advance reads whatever this one committed, and one whose node lost its lease
/// finds the message gone and rolls back. Nothing is written before the first step: <c>advances</c>, which counts the advances
/// for whoever looks at the run, is raised in the first of these transactions.
/// </para>
/// <para>
/// <b>Waiting (FR-012, FR-018, FR-021, FR-022).</b> A run that waits for a time ends the advance with a message due then. One
/// that waits for the job of a step, for a signal without a time, or for code that fits it has no message at all: what it
/// waits for sends one (<see cref="WorkflowRunStore.WakeAsync"/>).
/// </para>
/// <para>
/// <b>Ending.</b> A success ends the run as succeeded, an error as failed (FR-024). A step that suspends the run (a failure
/// that trying again may change, an exception, a rule of workflows broken) ends the advance where the method stands: the
/// method's task never completes, nothing keeps it, and the garbage collector takes its state machine. An exception of the
/// method is the message's failure, which the queue tries again; the last attempt ends the run as failed (FR-029).
/// </para>
/// <para>
/// <b>Stalling (FR-030 to FR-032).</b> A method that asks for something new while a record was not asked for, or meets a
/// recorded answer it cannot read, no longer fits its record: the run stalls. So does a run whose input this build cannot
/// read (spec 0161, FR-032). Its row keeps the reason and this node's
/// build (<see cref="WorkflowBuild"/>), without a failed attempt and without an undo. A node of another build makes it go on
/// when it starts (<see cref="WorkflowUpkeep"/>); an advance that fits clears the stall.
/// </para>
/// <para>
/// <b>The test host's check (FR-041).</b> On a test's drain the method is called a second time after the advance, against
/// the run's whole record, answered from the stored JSON alone: it must ask for exactly the recorded steps, in their order.
/// A difference fails the run with <see cref="WorkflowErrors.ReplayDiffers"/>, which the drain throws; on a drain a run
/// that no longer fits fails instead of stalling.
/// </para>
/// </remarks>
internal sealed class WorkflowAdvance(
    IServiceProvider services,
    ISqlSession session,
    MessageRun message,
    MessageHold hold,
    WorkflowRunStore runs,
    IElarionJsonSerialization json,
    TimeProvider time,
    ILogger<WorkflowAdvance>? logger = null) {
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    // How the advance ended, as its span and its count name it (FR-048).
    private string _outcome = WorkflowTelemetry.Waiting;

    // The run's error, which its method, a step or an undo answered: no failure of the advance.
    private AppError? _error;

    /// <summary>Advances the run, and answers the error the queue tries the message again for, or none.</summary>
    /// <remarks>
    /// FR-048: the advance is a span of the trace the run was started in, and is counted by its outcome; without a listener
    /// it runs as it is, with nothing of the instrumentation.
    /// </remarks>
    public async ValueTask<AppError?> RunAsync(WorkflowDescriptor workflow, Guid runId, CancellationToken ct) {
        var (run, records) = await ReadAsync(runId, ct).ConfigureAwait(false);
        // Ended by the advance before, by a cancel, or purged, or the message is another worker's: there is nothing to do.
        if (run is null) return null;

        if (!WorkflowTelemetry.Source.HasListeners() && !WorkflowTelemetry.Advances.Enabled)
            return await RunFencedAsync(workflow, run, records, ct).ConfigureAwait(false);

        using var activity = WorkflowTelemetry.StartAdvance(workflow.Name, runId, run.Advances, run.TraceParent);
        try {
            var error = await RunFencedAsync(workflow, run, records, ct).ConfigureAwait(false);
            WorkflowTelemetry.EndAdvance(activity, workflow.Name, _outcome, (error ?? _error)?.Message);
            return error;
        }
        catch (Exception ex) {
            WorkflowTelemetry.EndAdvance(activity, workflow.Name, WorkflowTelemetry.Error, ex.Message);
            throw;
        }
    }

    // Reads the run and what it did so far, in one round trip and without a write: the message keeps every other advance away, and
    // each transaction that writes asks for it again. The run is read first, so a record may be newer than the run, never older.
    private async ValueTask<(WorkflowRunRow?, List<WorkflowStepRow>)> ReadAsync(Guid runId, CancellationToken ct) {
        var batch = session.CreateBatch();
        var found = batch.QueryFirstOrDefault<WorkflowRunRow>(
            $"""
             SELECT {WorkflowRunRow.Columns} FROM elarion_workflow_runs
             WHERE id = {runId} AND state = {WorkflowRunStates.Running} AND {hold.Now}
             """);
        var records = batch.Query<WorkflowStepRow>(
            $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {runId} ORDER BY position");
        await batch.RunAsync(ct).ConfigureAwait(false);
        return found.Value is { } run ? (run with { Advances = run.Advances + 1 }, records.Value) : (null, []);
    }

    private async ValueTask<AppError?> RunFencedAsync(WorkflowDescriptor workflow, WorkflowRunRow run,
        List<WorkflowStepRow> records, CancellationToken ct) {
        try {
            return await RunCoreAsync(workflow, run, records, ct).ConfigureAwait(false);
        }
        catch (WorkflowTakenOverException ex) {
            // What it wrote last rolled back. The message ends, unless another worker has it, which the queue checks.
            _logger.LogDebug(ex, "An advance of the workflow run {RunId} ({Workflow}) was taken over.", run.Id, workflow.Name);
            _outcome = WorkflowTelemetry.Stopped;
            return null;
        }
    }

    private async ValueTask<AppError?> RunCoreAsync(WorkflowDescriptor workflow, WorkflowRunRow run,
        List<WorkflowStepRow> records, CancellationToken ct) {
        var runId = run.Id;
        var context = new WorkflowRunContext(services, session, message, hold, json, _logger, workflow, run, records, ct);

        // FR-028: a run cancelled without undo ends at its next advance, without its method.
        if (run.CancelMode == WorkflowCancelModes.End)
            return await EndCancelledAsync(context, undone: false, wasUndoing: false).ConfigureAwait(false);

        var mode = run.CancelMode == WorkflowCancelModes.Undo ? WorkflowRunMode.Cancel : WorkflowRunMode.Live;
        var live = new WorkflowRun(context, mode);
        object input = null!;
        WorkflowRunEnd? unreadable = null;
        try {
            input = workflow.DeserializeInput(run.Input, json.Options);
        }
        catch (Exception ex) {
            unreadable = WorkflowRunErrors.InputUnreadable(context, ex);
        }

        var end = unreadable ?? await DriveAsync(workflow, input, live).ConfigureAwait(false);
        // FR-026: an error the method returns takes the steps back, last first; so does a cancel with undo (FR-028). An
        // exception (FR-029), a broken rule of workflows and a run that no longer fits its record run no undo.
        if (Undoes(mode, end)) {
            if (live.HasUndos && !run.Undoing)
                await session.ExecuteAsync(
                        $"UPDATE elarion_workflow_runs SET undoing = {true} WHERE id = {runId} AND {hold.UntilCommit}", ct)
                    .ConfigureAwait(false);
            // Every undo done: a cancelled run ends as cancelled, any other with the method's error. An undo that failed
            // for good ends it with an error that names the undo, and the method's error too.
            var methodError = end.Kind == WorkflowRunEndKind.Completed && !end.Result.IsSuccess ? end.Result.Error : null;
            end = await live.RunUndosAsync().ConfigureAwait(false) switch {
                null => mode == WorkflowRunMode.Cancel ? WorkflowRunEnd.Cancelled : end,
                { Kind: WorkflowRunEndKind.UndoFailed, Error: { } undoError } when methodError is not null =>
                    WorkflowRunEnd.UndoFailed(AppError.Create(undoError.Kind,
                        $"{undoError.Message} The run failed with: {methodError.Message}", undoError.Code)),
                var undone => undone
            };
        }

        if (message.IsTestDrain && end.Kind is WorkflowRunEndKind.Completed or WorkflowRunEndKind.Retry or WorkflowRunEndKind.Thrown
                or WorkflowRunEndKind.Wait or WorkflowRunEndKind.Cancelled or WorkflowRunEndKind.UndoFailed) {
            var check = new WorkflowRun(context, WorkflowRunMode.Check);
            var checkEnd = await DriveAsync(workflow, input, check).ConfigureAwait(false);
            var complete = checkEnd.Kind == WorkflowRunEndKind.Completed;
            // The undo records follow the method's: the check asks for them as the live advance did, and the record is
            // complete when every undo answered from it.
            if (check.HasUndos && Undoes(mode, checkEnd)) {
                var undone = await check.RunUndosAsync().ConfigureAwait(false);
                complete = undone is null || undone.Kind == WorkflowRunEndKind.UndoFailed;
                if (undone is not null) checkEnd = undone;
            }

            if (complete && checkEnd.Kind != WorkflowRunEndKind.Differs && check.Asked < context.Records.Count)
                checkEnd = WorkflowRunErrors.Differs(context, check.Asked + 1, asked: null,
                    recorded: context.Records[check.Asked].Name);
            if (checkEnd.Kind == WorkflowRunEndKind.Differs) end = checkEnd;
        }

        // FR-030, FR-031: a run that no longer fits its record stalls, outside a test, whose drain fails it (FR-041). An
        // advance that fits clears an earlier stall; one that threw tells nothing about the fit.
        if (end.Kind == WorkflowRunEndKind.Differs && !message.IsTestDrain) {
            if (await StallAsync(context, end.Mismatch!).ConfigureAwait(false)) return null;

            end = WorkflowRunEnd.StopRequested;
        } else if (run.StalledOnUtc is not null && end.Kind != WorkflowRunEndKind.Thrown) {
            await ClearStallAsync(context).ConfigureAwait(false);
        }

        // A request to stop (FR-028) seen by a hold of the run, or the advance's token cancelled by it, which a step may
        // answer with an exception or a failure: the cancel's choice decides. Without one the node shuts down or lost its
        // lease, which the queue tells apart.
        if (end.Kind == WorkflowRunEndKind.StopRequested
            || (end.Kind is WorkflowRunEndKind.Thrown or WorkflowRunEndKind.Retry && ct.IsCancellationRequested)) {
            var cancel = await session.QueryValueOrDefaultAsync<string?>(
                    $"SELECT cancel_mode FROM elarion_workflow_runs WHERE id = {runId}", CancellationToken.None)
                .ConfigureAwait(false);
            if (cancel == WorkflowCancelModes.End)
                return await EndCancelledAsync(context, undone: false, wasUndoing: live.IsUndoing).ConfigureAwait(false);

            // The cancel sent the message whose advance runs the undos, with a token no request cancels.
            if (cancel == WorkflowCancelModes.Undo && mode == WorkflowRunMode.Live
                || end.Kind == WorkflowRunEndKind.StopRequested) {
                _outcome = WorkflowTelemetry.Stopped;
                return null;
            }
        }

        switch (end.Kind) {
            case WorkflowRunEndKind.Completed when end.Result.IsSuccess:
                return await EndAsync(context, WorkflowRunStates.Succeeded, null).ConfigureAwait(false);
            case WorkflowRunEndKind.Completed:
                // The method's decision: not tried again (FR-024).
                return await EndAsync(context, WorkflowRunStates.Failed, end.Result.Error).ConfigureAwait(false);
            case WorkflowRunEndKind.Cancelled:
                return await EndCancelledAsync(context, undone: live.HasUndos, wasUndoing: false).ConfigureAwait(false);
            case WorkflowRunEndKind.UndoFailed:
                // FR-027: the remaining undos do not run, and the run's state says that its undo is incomplete.
                return await EndAsync(context,
                    mode == WorkflowRunMode.Cancel ? WorkflowRunStates.Cancelled : WorkflowRunStates.Failed, end.Error,
                    undoIncomplete: true).ConfigureAwait(false);
            case WorkflowRunEndKind.Wait:
                // FR-022: the run waits, holding nothing, until its step's job ends, a signal arrives or its time comes.
                if (!await WaitAsync(context, end.Until).ConfigureAwait(false)) _outcome = WorkflowTelemetry.Stopped;
                return null;
            case WorkflowRunEndKind.Thrown:
                await FailedAttemptAsync(context, WorkflowRunErrors.OfException(end.Exception!.SourceException), ct)
                    .ConfigureAwait(false);
                if (_outcome == WorkflowTelemetry.Failed) return null;

                end.Exception.Throw();
                return null;
            case WorkflowRunEndKind.Retry:
                await FailedAttemptAsync(context, end.Error!, ct).ConfigureAwait(false);
                return _outcome == WorkflowTelemetry.Failed ? null : end.Error;
            default:
                await EndAsync(context, WorkflowRunStates.Failed, end.Error).ConfigureAwait(false);
                // The drain of a test reports the error, and throws it (FR-041).
                return message.IsTestDrain && end.Kind == WorkflowRunEndKind.Differs ? end.Error : null;
        }
    }

    // FR-029: the row says why the run did not go on while the queue waits to try again; the last attempt ends the run.
    private async ValueTask FailedAttemptAsync(WorkflowRunContext context, AppError error, CancellationToken ct) {
        _outcome = context.IsLastAttempt ? WorkflowTelemetry.Error : WorkflowTelemetry.Retry;
        // A shutdown is no failure of the run.
        if (ct.IsCancellationRequested) return;

        if (context.IsLastAttempt && !AppError.TryGetRetryAfter(error, out _)) {
            await EndAsync(context, WorkflowRunStates.Failed, error, undoIncomplete: context.Run.Undoing).ConfigureAwait(false);
            return;
        }

        await session.ExecuteAsync(
                $"""
                 UPDATE elarion_workflow_runs SET error = {StoredError.Write(error)}, advances = {context.Run.Advances}
                 WHERE id = {context.Run.Id} AND state = {WorkflowRunStates.Running} AND {hold.UntilCommit}
                 """,
                CancellationToken.None)
            .ConfigureAwait(false);
        Tell(context.Run, WorkflowRunState.Running);
    }

    private void Tell(WorkflowRunRow run, WorkflowRunState state) => runs.Tell(run.Id, run.Workflow, run.TenantId, state);

    // Ends the run and the message in one transaction. A cancel that came after the method returned finds the run ended.
    private async ValueTask<AppError?> EndAsync(WorkflowRunContext context, string state, AppError? error,
        bool undoIncomplete = false) {
        await using var scope = await BeginTransactionAsync().ConfigureAwait(false);
        await context.HoldAsync(CancellationToken.None).ConfigureAwait(false);
        await runs.EndAsync(context.Held!, state, error, undoIncomplete, CancellationToken.None).ConfigureAwait(false);
        await CommitAsync(scope).ConfigureAwait(false);
        _outcome = state;
        _error = error;
        return null;
    }

    // FR-028: the run ends as cancelled. An undo that had begun and is cut off by a cancel without undo did not complete.
    private ValueTask<AppError?> EndCancelledAsync(WorkflowRunContext context, bool undone, bool wasUndoing) {
        var name = $"The run {context.Run.Id} of the workflow '{context.Workflow.Name}'";
        return EndAsync(context, WorkflowRunStates.Cancelled,
            AppError.Conflict(undone ? $"{name} was cancelled; the undos of its steps ran." : $"{name} was cancelled.",
                WorkflowErrors.Cancelled), undoIncomplete: wasUndoing || !undone && context.Run.Undoing);
    }

    // The run waits until a time, or for what sends its next message; false when it was asked to stop meanwhile.
    private async ValueTask<bool> WaitAsync(WorkflowRunContext context, DateTimeOffset? until) {
        await using var scope = await BeginTransactionAsync().ConfigureAwait(false);
        // Whoever asked sent a message: the next advance does what the cancel says.
        if (await context.HoldAsync(CancellationToken.None).ConfigureAwait(false)) return false;

        if (until < WorkflowRunStore.Never)
            await runs.SendAsync(context.Held!, until.Value, CancellationToken.None).ConfigureAwait(false);
        if (context.Run.Error is not null) {
            await session.ExecuteAsync($"UPDATE elarion_workflow_runs SET error = NULL WHERE id = {context.Run.Id}",
                    CancellationToken.None)
                .ConfigureAwait(false);
            Tell(context.Run, WorkflowRunState.Running);
        }

        await CommitAsync(scope).ConfigureAwait(false);
        return true;
    }

    private ValueTask<IUnitOfWorkScope> BeginTransactionAsync() {
        return services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, CancellationToken.None);
    }

    // The message ends with what the advance wrote, or neither does when it belongs to another worker.
    private async ValueTask CommitAsync(IUnitOfWorkScope scope) {
        await ((IMessageContext)message).CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // FR-026, FR-028: the undos run when the method returned an error, and in a cancelled run when the method returned or
    // reached what the run has not done.
    internal static bool Undoes(WorkflowRunMode mode, WorkflowRunEnd end) {
        return end.Kind switch {
            WorkflowRunEndKind.Completed => mode == WorkflowRunMode.Cancel || !end.Result.IsSuccess,
            WorkflowRunEndKind.Stop => mode == WorkflowRunMode.Cancel,
            _ => false
        };
    }

    // FR-030 to FR-032: the run stalls. It does not fail, runs no undo and holds nothing: it has no message until a node of
    // another build (WorkflowUpkeep), a signal, its step's job or a cancel sends one. The row keeps the reason, the time it
    // first stalled for it, and this build. A stall for the reason the row has already is logged at debug only: a node of
    // the build that stalled the run, woken again, adds no warning. Answers false when the run was asked to stop instead.
    private async ValueTask<bool> StallAsync(WorkflowRunContext context, WorkflowMismatch mismatch) {
        var run = context.Run;
        var build = services.GetRequiredService<WorkflowBuild>().Id;
        // FR-044: where accepting the change deletes from. Records are found by name, so the record the method did not ask
        // for can come before the place where it asked for something new; the earlier of the two is the first that does
        // not fit.
        int? position = mismatch.Cause == WorkflowMismatchCause.InputUnreadable ? null : mismatch.Position;
        foreach (var record in context.Records)
            if (string.Equals(record.Name, mismatch.Recorded, StringComparison.Ordinal) && record.Position < position)
                position = record.Position;
        var again = string.Equals(run.StallReason, mismatch.Reason, StringComparison.Ordinal);
        var since = again && run.StalledOnUtc is { } stalled ? stalled : time.GetUtcNow();
        await using (var scope = await BeginTransactionAsync().ConfigureAwait(false)) {
            if (await context.HoldAsync(CancellationToken.None).ConfigureAwait(false)) return false;

            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_runs SET stalled_on_utc = {since}, stall_reason = {mismatch.Reason},
                         stall_build = {build}, stall_position = {position}
                     WHERE id = {run.Id}
                     """,
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (!again) Tell(run, WorkflowRunState.Stalled);
            await CommitAsync(scope).ConfigureAwait(false);
        }

        _outcome = WorkflowTelemetry.StalledOutcome;
        // FR-048: a run that stalls for a reason it had not stalled for counts once; a stall again for it counts nothing.
        if (again) {
            _logger.LogDebug("The workflow run {RunId} ({Workflow}) is still stalled on build {Build}: {Reason}", run.Id,
                context.Workflow.Name, build, mismatch.Reason);
            return true;
        }

        WorkflowTelemetry.RecordStalled(context.Workflow.Name);
        _logger.LogWarning(
            "The workflow run {RunId} ({Workflow}) stalled: its code no longer fits its record. {Reason} It waits, did "
            + "not fail and ran no undo, and goes on by itself when a node of a build that fits its record starts. Deploy "
            + "a version that reads what it stored and whose steps fit, or keep the old steps and give the new flow a new "
            + "workflow name.", run.Id,
            context.Workflow.Name, mismatch.Reason);
        return true;
    }

    // FR-032: the run fits its record again; its stall is over.
    private async ValueTask ClearStallAsync(WorkflowRunContext context) {
        await using (var scope = await BeginTransactionAsync().ConfigureAwait(false)) {
            await context.HoldAsync(CancellationToken.None).ConfigureAwait(false);
            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_runs
                     SET stalled_on_utc = NULL, stall_reason = NULL, stall_build = NULL, stall_position = NULL
                     WHERE id = {context.Run.Id}
                     """,
                    CancellationToken.None)
                .ConfigureAwait(false);
            Tell(context.Run, WorkflowRunState.Running);
            await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        _logger.LogInformation("The workflow run {RunId} fits its record again and goes on.", context.Run.Id);
    }

    // Calls the method until it returns or a step suspends the run. A suspended method awaits a task that never
    // completes and that nothing references: its state machine is left to the garbage collector.
    internal static async Task<WorkflowRunEnd> DriveAsync(WorkflowDescriptor workflow, object input, WorkflowRun run) {
        ValueTask<Result> pending;
        try {
            pending = workflow.RunAsync(input, run);
        }
        catch (Exception ex) {
            return run.Suspension ?? WorkflowRunEnd.Thrown(ex);
        }

        if (!pending.IsCompleted) {
            var task = pending.AsTask();
            await Task.WhenAny(task, run.Suspended).ConfigureAwait(false);
            if (run.Suspension is { } suspended) return suspended;

            pending = new ValueTask<Result>(task);
        }

        if (run.Suspension is { } stopped) return stopped;

        try {
            return WorkflowRunEnd.Completed(await pending.ConfigureAwait(false));
        }
        catch (Exception ex) {
            return run.Suspension ?? WorkflowRunEnd.Thrown(ex);
        }
    }
}

/// <summary>What one advance shares between its live pass and the test host's check: the run, its records, its services.</summary>
internal sealed class WorkflowRunContext {
    private readonly Dictionary<string, WorkflowStepRow> _byName = new(StringComparer.Ordinal);

    // Whether a transaction counted the advance, also one that rolled back since.
    private bool _counted;

    public WorkflowRunContext(IServiceProvider services, ISqlSession session, MessageRun message, MessageHold hold,
        IElarionJsonSerialization json, ILogger logger, WorkflowDescriptor workflow, WorkflowRunRow run,
        List<WorkflowStepRow> records, CancellationToken ct) {
        Services = services;
        Session = session;
        Message = message;
        Hold = hold;
        Json = json;
        Logger = logger;
        Workflow = workflow;
        Run = run;
        Records = records;
        Token = ct;
        foreach (var record in records) _byName[record.Name] = record;
        // FR-046: the starts and ends of the run's steps, told to the tenant the run belongs to.
        if (services.GetService<WorkflowChangeFeed>() is { IsActive: true } changes) {
            _changes = changes;
            _audience = WorkflowRunStore.AudienceOf(services, run.TenantId);
        }
    }

    private readonly WorkflowChangeFeed? _changes;
    private readonly (string? Tenant, bool NoTenant) _audience;

    public IServiceProvider Services { get; }

    public ISqlSession Session { get; }

    public MessageRun Message { get; }

    private MessageHold Hold { get; }

    /// <summary>The run as the last <see cref="HoldAsync"/> read it under its lock.</summary>
    public WorkflowRunHead? Held { get; private set; }

    /// <summary>Whether a failure of this advance is not tried again (FR-029).</summary>
    public bool IsLastAttempt => Message.Attempt >= WorkflowCatalog.MaxAttempts;

    public IElarionJsonSerialization Json { get; }

    public ILogger Logger { get; }

    public WorkflowDescriptor Workflow { get; }

    /// <summary>The run as the advance began, with the number of this advance.</summary>
    public WorkflowRunRow Run { get; }

    /// <summary>The records, in the order the steps ran; a step recorded in this advance is added.</summary>
    public List<WorkflowStepRow> Records { get; }

    public CancellationToken Token { get; }

    public IUnitOfWork UnitOfWork => Services.GetRequiredService<IUnitOfWork>();

    public IHandlerSender Sender => Services.GetRequiredService<IHandlerSender>();

    public AfterCommitWork? AfterCommit => Services.GetService<AfterCommitWork>();

    public TransactionOptions TransactionOptions => Services.GetService<TransactionOptions>() ?? TransactionOptions.Default;

    public IUnitOfWorkFailureTranslator[] Translators => [.. Services.GetServices<IUnitOfWorkFailureTranslator>()];

    public IConcurrencyFailureClassifier[] Classifiers => [.. Services.GetServices<IConcurrencyFailureClassifier>()];

    /// <summary>
    /// Locks the run in the open transaction and keeps the message, so what the advance writes in it commits only while the run
    /// is its own. Answers whether someone asked the run to stop since the advance began (FR-028).
    /// </summary>
    /// <exception cref="WorkflowTakenOverException">Another worker has the message, or the run ended.</exception>
    public async ValueTask<bool> HoldAsync(CancellationToken ct) {
        var runs = Services.GetRequiredService<WorkflowRunStore>();
        Held = _counted
            ? await runs.HoldAsync(Run.Id, Hold, ct).ConfigureAwait(false)
            : await runs.HoldAndCountAsync(Run.Id, Run.Advances, Hold, ct).ConfigureAwait(false);
        // The transaction that counted the advance rolled back.
        if (_counted && Held is { IsOpen: true } && Held.Advances < Run.Advances)
            Held = await runs.HoldAndCountAsync(Run.Id, Run.Advances, Hold, ct).ConfigureAwait(false);
        _counted = true;
        if (Held is not { IsOpen: true } held) throw new WorkflowTakenOverException(Run.Id);

        return held.CancelMode != Run.CancelMode;
    }

    public bool TryGetRecord(string name, out WorkflowStepRow record) {
        return _byName.TryGetValue(name, out record!);
    }

    /// <summary>A record the advance wrote and committed: the step began to wait, or ended (FR-046).</summary>
    public void Add(WorkflowStepRow record) {
        Records.Add(record);
        _byName[record.Name] = record;
        Changed(record.Name, record.Position, record.State);
    }

    /// <summary>
    /// Puts the answered record of a step that waited, for its job, a signal or a time, in the place of its waiting record
    /// (FR-012), once it committed: the step ended (FR-046).
    /// </summary>
    public void Replace(WorkflowStepRow record) {
        var index = Records.FindIndex(r => r.Name == record.Name);
        Records[index] = record;
        _byName[record.Name] = record;
        Changed(record.Name, record.Position, record.State);
    }

    /// <summary>A step whose handler runs in the advance starts (FR-046): told before the handler runs.</summary>
    public void Started(string name, int position) {
        Changed(name, position, state: null);
    }

    // A start is told at once: it is a hint that says nothing ended. An end is told once its record committed: at once
    // when the record's own unit of work committed it, or when the transaction it was written in commits; a rollback
    // tells nothing.
    private void Changed(string name, int position, string? state) {
        if (_changes is not { } changes) return;

        var change = new WorkflowChange(Run.Id, Run.Workflow, name, position,
            state is null ? null : WorkflowStepStates.Of(state), RunState: null, _audience.Tenant, _audience.NoTenant);
        if (state is null)
            changes.Changed(change);
        else
            WorkflowsCommitted.AfterCommit(Session, Services, changes, change);
    }
}

/// <summary>How an advance's call of the method ended.</summary>
internal enum WorkflowRunEndKind {
    /// <summary>The method returned.</summary>
    Completed,

    /// <summary>A step failed in a way trying again may change: the advance waits for its next attempt.</summary>
    Retry,

    /// <summary>The method, or a step's handler before the last attempt, threw; the worker tries the advance again.</summary>
    Thrown,

    /// <summary>The run broke a rule of workflows: it ends as failed.</summary>
    Fail,

    /// <summary>
    /// The method asked for steps that differ from the record, or met a recorded answer it cannot read: the run stalls
    /// (FR-030, FR-031), and a test's drain fails it (FR-041).
    /// </summary>
    Differs,

    /// <summary>
    /// The test host's check reached the end of the record; or a cancelled run's method reached what the run has not done
    /// (FR-028).
    /// </summary>
    Stop,

    /// <summary>A hold of the run found that someone asked it to stop (FR-028): no further step is sent.</summary>
    StopRequested,

    /// <summary>A cancelled run's undos completed (FR-028): the run ends as cancelled.</summary>
    Cancelled,

    /// <summary>An undo failed for good (FR-027): the remaining undos do not run, and the run ends with its undo incomplete.</summary>
    UndoFailed,

    /// <summary>
    /// A step runs as a job that has not ended (FR-012), a wait has no signal yet (FR-018), or a delay has not passed
    /// (FR-021): the run waits.
    /// </summary>
    Wait
}

/// <summary>The end of an advance's call of the method.</summary>
internal sealed record WorkflowRunEnd(WorkflowRunEndKind Kind, Result Result, AppError? Error, ExceptionDispatchInfo? Exception) {
    /// <summary>
    /// Until when the run waits, for <see cref="WorkflowRunEndKind.Wait"/>; <see langword="null"/> when only the end of its
    /// step's job makes it go on.
    /// </summary>
    public DateTimeOffset? Until { get; private init; }

    /// <summary>Where the code no longer fits the record, for <see cref="WorkflowRunEndKind.Differs"/>.</summary>
    public WorkflowMismatch? Mismatch { get; private init; }

    public static WorkflowRunEnd Completed(Result result) => new(WorkflowRunEndKind.Completed, result, null, null);

    public static WorkflowRunEnd Wait(DateTimeOffset? until) => new(WorkflowRunEndKind.Wait, default, null, null) { Until = until };

    public static WorkflowRunEnd Retry(AppError error) => new(WorkflowRunEndKind.Retry, default, error, null);

    public static WorkflowRunEnd Thrown(Exception exception) =>
        new(WorkflowRunEndKind.Thrown, default, null, ExceptionDispatchInfo.Capture(exception));

    public static WorkflowRunEnd Fail(AppError error) => new(WorkflowRunEndKind.Fail, default, error, null);

    public static WorkflowRunEnd Differs(AppError error, WorkflowMismatch mismatch) =>
        new(WorkflowRunEndKind.Differs, default, error, null) { Mismatch = mismatch };

    public static WorkflowRunEnd UndoFailed(AppError error) => new(WorkflowRunEndKind.UndoFailed, default, error, null);

    public static readonly WorkflowRunEnd Stop = new(WorkflowRunEndKind.Stop, default, null, null);

    public static readonly WorkflowRunEnd StopRequested = new(WorkflowRunEndKind.StopRequested, default, null, null);

    public static readonly WorkflowRunEnd Cancelled = new(WorkflowRunEndKind.Cancelled, default, null, null);
}
