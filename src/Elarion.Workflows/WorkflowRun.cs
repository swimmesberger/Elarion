using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Workflows;
using Elarion.AmbientTenant;
using Elarion.Jobs;
using Elarion.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Workflows;

/// <summary>Whether a <see cref="WorkflowRun"/> sends steps or only checks the method against the record.</summary>
internal enum WorkflowRunMode {
    /// <summary>An advance: recorded steps answer their record, the first new one runs.</summary>
    Live,

    /// <summary>The test host's check (FR-041): every step answers its record, in order, and none runs.</summary>
    Check,

    /// <summary>
    /// An advance of a run cancelled with undo (FR-028): recorded steps answer their record, a step whose job ended records
    /// its answer, and the first step, wait or delay the run has not done ends the method there; its undos then run.
    /// </summary>
    Cancel
}

/// <summary>
/// The <see cref="IWorkflowRun"/> of one call of a workflow's method (spec 0083): it finds a step's record by its name,
/// runs a new step through its handler's whole pipeline and records its answer, and suspends the run when the advance must
/// end before the method does.
/// </summary>
/// <param name="context">The run, its record and its services.</param>
/// <param name="mode">Whether the call sends steps, checks the record in order, or takes a cancelled run's steps back.</param>
/// <param name="dry">
/// <c>workflows check</c> (FR-033): the call answers records as <paramref name="mode"/> does, and stops where it would send a
/// step, write a record, take a signal or wait; it sends nothing and writes nothing. A method that no longer fits its
/// record ends it as an advance would stall.
/// </param>
internal sealed class WorkflowRun(WorkflowRunContext context, WorkflowRunMode mode, bool dry = false) : IWorkflowRun {
    /// <summary>The first character of the records of waits, delays and undos, which a step's name cannot start with.</summary>
    public const char RecordMark = '@';

    /// <summary>The beginning of the name of an undo's record, which the step's name follows (FR-026).</summary>
    public const string UndoMark = "@undo:";

    /// <summary>The start of the name of a wait for a signal's record: <c>@signal:approval#1</c> (FR-016).</summary>
    public const string SignalMark = "@signal:";

    /// <summary>The start of the name of a delay's record: <c>@delay#1</c> (FR-019).</summary>
    public const string DelayMark = "@delay#";

    /// <summary>The signal a wait's record names: <c>approval</c> of <c>@signal:approval#1</c>.</summary>
    public static string SignalOf(string record) {
        var end = record.LastIndexOf('#');
        return record[SignalMark.Length..(end > SignalMark.Length ? end : record.Length)];
    }

    // The undos of the steps the method asked for with one, in the order the steps ran (FR-025).
    private readonly List<PendingUndo> _undos = [];
    // Whether the undos run: their records are new records of a cancelled run too.
    private bool _undoing;

    private readonly HashSet<string> _asked = new(StringComparer.Ordinal);
    // The waits for each signal and the delays the method asked for in this call: a wait's record is named by its place.
    private readonly Dictionary<string, int> _waits = new(StringComparer.Ordinal);
    private int _delays;
    private readonly TaskCompletionSource _suspended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _answered;
    private bool _busy;

    /// <inheritdoc />
    public Guid RunId => context.Run.Id;

    /// <inheritdoc />
    public string Key => context.Run.RunKey;

    /// <inheritdoc />
    public DateTimeOffset StartedAt => context.Run.StartedOnUtc;

    /// <summary>How the call ended early, or <see langword="null"/> while it runs or when the method returned.</summary>
    public WorkflowRunEnd? Suspension { get; private set; }

    /// <summary>Completes when a step suspended the run.</summary>
    public Task Suspended => _suspended.Task;

    /// <summary>How many records the method and its undos asked for.</summary>
    public int Asked => _asked.Count;

    /// <summary>Whether the method asked for a step with an undo.</summary>
    public bool HasUndos => _undos.Count > 0;

    /// <summary>Whether the undos began to run in this call.</summary>
    public bool IsUndoing => _undoing;

    /// <inheritdoc />
    public ValueTask<Result<TResponse>> StepAsync<TRequest, TResponse>(string name, TRequest request)
        where TRequest : notnull {
        return StepAsync<TRequest, TResponse>(name, request, undoOf: null);
    }

    /// <inheritdoc />
    public ValueTask<Result<TResponse>> StepAsync<TRequest, TResponse, TUndo, TUndoResponse>(string name, TRequest request,
        Func<TResponse?, TUndo> undo)
        where TRequest : notnull
        where TUndo : notnull {
        ArgumentNullException.ThrowIfNull(undo);
        // FR-025: the undo is made when it runs, from the recorded answer, or from nothing for a step that failed.
        return StepAsync<TRequest, TResponse>(name, request, result => new PendingUndo(name,
            static (run, step, command) => run.UndoAsync<TUndo, TUndoResponse>(step, (TUndo)command),
            () => undo(result.IsSuccess ? result.Value : default)));
    }

    private async ValueTask<Result<TResponse>> StepAsync<TRequest, TResponse>(string name, TRequest request,
        Func<Result<TResponse>, PendingUndo>? undoOf) where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(request);
        if (name.Length is 0 or > IWorkflowRun.MaxStepNameLength)
            throw new ArgumentException(
                $"A step's name is stable across deployments and unique in the run, from 1 to "
                + $"{IWorkflowRun.MaxStepNameLength} characters; this one has {name.Length}.", nameof(name));

        if (name[0] == RecordMark)
            throw new ArgumentException(
                $"The step name '{name}' starts with '{RecordMark}', which marks the records of the run's waits, delays "
                + "and undos (\"@signal:approval#1\", \"@delay#1\", \"@undo:deploy\"). Name the step without it.", nameof(name));

        // After a suspension nothing more runs: the method is left where it stands.
        if (Suspension is not null) return await Never<Result<TResponse>>().ConfigureAwait(false);

        Enter($"The step '{name}'");
        StepAnswer<TResponse> answer;
        try {
            answer = await StepCoreAsync<TRequest, TResponse>(name, request).ConfigureAwait(false);
        }
        finally {
            _busy = false;
        }

        if (answer.End is not { } end) {
            // A step that answered has a record, which its undo takes back (FR-026).
            if (undoOf is not null) _undos.Add(undoOf(answer.Result));
            return answer.Result;
        }

        return await SuspendAsync<Result<TResponse>>(end).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the undos of the steps the method asked for with one, the last step's first, each as a record of its own named
    /// <c>@undo:{step}</c> (FR-026): a recorded undo answers its record, a new one runs as a step does, and one whose
    /// handler is a <c>[Job]</c> runs as that job. Answers <see langword="null"/> when every undo succeeded; the end of an
    /// undo that failed for good (FR-027), which names the undos that did not run; or how the advance ends instead.
    /// </summary>
    public async Task<WorkflowRunEnd?> RunUndosAsync() {
        _undoing = true;
        for (var i = _undos.Count - 1; i >= 0; i--) {
            var undo = _undos[i];
            StepAnswer<Unit> answer;
            try {
                answer = await undo.RunAsync(this, undo.Step, undo.Make()).ConfigureAwait(false);
            }
            catch (Exception ex) {
                // The method's undo function threw: a bug, tried again as an exception of the method is (FR-029).
                return WorkflowRunEnd.Thrown(ex);
            }

            if (answer.End is { } end) return end;
            if (answer.Result.IsSuccess) continue;

            var error = answer.Result.Error;
            var left = _undos.Take(i).Reverse().Select(static u => $"'{u.Step}'").ToList();
            var rest = left.Count == 0 ? "No undo was left." : $"The undos of {string.Join(", ", left)} did not run.";
            return WorkflowRunEnd.UndoFailed(AppError.Create(error.Kind,
                $"The undo '{UndoMark}{undo.Step}' of the step '{undo.Step}' of the workflow run {RunId} failed: "
                + $"{error.Message} {rest}", WorkflowErrors.UndoFailed));
        }

        return null;
    }

    // One undo as a step of its own, recorded under the undo mark and the step's name.
    private async ValueTask<StepAnswer<Unit>> UndoAsync<TUndo, TUndoResponse>(string step, TUndo command)
        where TUndo : notnull {
        var answer = await StepCoreAsync<TUndo, TUndoResponse>(UndoMark + step, command).ConfigureAwait(false);
        if (answer.End is { } end) return end;

        return answer.Result.IsSuccess ? Result<Unit>.Success(Unit.Value) : Result<Unit>.Failure(answer.Result.Error);
    }

    // One step, wait or delay at a time: the method awaits each before it asks for the next.
    private void Enter(string what) {
        if (_busy)
            throw new InvalidOperationException(
                $"{what} was asked for while another step of the run had not ended: a run sends one step at a time, so "
                + "await each step, wait and delay before the next.");

        _busy = true;
    }

    // Ends the call where the method stands: the driver sees the suspension, and the method awaits a task forever.
    private async Task<T> SuspendAsync<T>(WorkflowRunEnd end) {
        Suspension = end;
        _suspended.TrySetResult();
        return await Never<T>().ConfigureAwait(false);
    }

    // A task nothing ever completes, and nothing but the suspended method awaits.
    private static Task<T> Never<T>() {
        return new TaskCompletionSource<T>().Task;
    }

    /// <inheritdoc />
    public async ValueTask<T?> WaitAsync<T>(Signal<T> signal, TimeSpan timeout) where T : class {
        ArgumentNullException.ThrowIfNull(signal);
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout,
                $"The wait for the signal '{signal.Name}' needs a timeout of zero or more: a run that waits forever is a "
                + "timeout beyond the year 9998, given on purpose.");

        if (Suspension is not null) return await Never<T?>().ConfigureAwait(false);

        Enter($"The wait for the signal '{signal.Name}'");
        RecordAnswer<T?> answer;
        try {
            answer = await WaitCoreAsync(signal, timeout).ConfigureAwait(false);
        }
        finally {
            _busy = false;
        }

        if (answer.End is not { } end) return answer.Value;

        return await SuspendAsync<T?>(end).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DelayAsync(TimeSpan delay) {
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay), delay,
                "A run's delay is zero or more; to go on at a time, use DelayUntilAsync.");

        return RunDelayAsync(now => Deadline(now, delay));
    }

    /// <inheritdoc />
    public ValueTask DelayUntilAsync(DateTimeOffset until) {
        return RunDelayAsync(_ => until > JobStatements.NotDue ? JobStatements.NotDue : until);
    }

    private async ValueTask RunDelayAsync(Func<DateTimeOffset, DateTimeOffset> until) {
        if (Suspension is not null) {
            await Never<bool>().ConfigureAwait(false);
            return;
        }

        Enter("A delay");
        RecordAnswer<bool> answer;
        try {
            answer = await DelayCoreAsync(until).ConfigureAwait(false);
        }
        finally {
            _busy = false;
        }

        if (answer.End is { } end) await SuspendAsync<bool>(end).ConfigureAwait(false);
    }

    // The time a span from now ends at, or the time no clock reaches when it ends later: the store's "never".
    private static DateTimeOffset Deadline(DateTimeOffset now, TimeSpan span) {
        return span >= JobStatements.NotDue - now ? JobStatements.NotDue : now + span;
    }

    // FR-018, FR-019: a wait is a record of the run named by its signal and its place among the waits for it. A recorded
    // answer, or a recorded timeout, answers again; a wait that waits takes the oldest signal of its name, or ends the
    // advance until its deadline, which was recorded when the method first reached it.
    private async ValueTask<RecordAnswer<T?>> WaitCoreAsync<T>(Signal<T> signal, TimeSpan timeout) where T : class {
        var count = _waits.GetValueOrDefault(signal.Name) + 1;
        _waits[signal.Name] = count;
        var name = $"{SignalMark}{signal.Name}#{count}";
        _asked.Add(name);

        // FR-017: a signal is sent to the runs of the workflow that declares it; one it does not declare never arrives.
        if (!context.Workflow.Signals.Contains(signal))
            return WorkflowRunEnd.Fail(AppError.Internal(
                $"The workflow '{context.Workflow.Name}' waited for the signal '{signal.Name}', which it does not declare: "
                + "a signal is sent to the runs of the workflow that declares it, so this wait would never get one. Declare "
                + $"the signal as a public static readonly field of '{context.Workflow.WorkflowType.Name}', and wait for "
                + "that field.", WorkflowErrors.SignalUndeclared));

        if (mode == WorkflowRunMode.Check) {
            if (CheckRecord(name) is { } checkedEnd) return checkedEnd;

            var recorded = context.Records[_asked.Count - 1];
            if (recorded.State == WorkflowStepStates.Waiting) return WorkflowRunEnd.Stop;

            return SignalValue<T>(recorded, out var value) is { } unreadable
                ? WorkflowRunErrors.Unreadable(unreadable, recorded)
                : value;
        }

        try {
            if (context.TryGetRecord(name, out var record)) {
                _answered++;
                if (record.State == WorkflowStepStates.Waiting)
                    // A cancelled run takes no signal: it stops where it waits, and takes its steps back (FR-028). A check
                    // stops there too: what follows is not recorded yet.
                    return mode == WorkflowRunMode.Cancel || dry
                        ? WorkflowRunEnd.Stop
                        : await TakeSignalAsync<T>(signal, name, record.Position, record.UntilOnUtc!.Value, record)
                            .ConfigureAwait(false);

                return Replayed(SignalValue<T>(record, out var value), value, record);
            }

            if (mode == WorkflowRunMode.Cancel) return WorkflowRunEnd.Stop;
            if (RefuseNew(name, out var position) is { } refused) return refused;
            if (dry) return WorkflowRunEnd.Stop;

            return await TakeSignalAsync<T>(signal, name, position, Deadline(Now(), timeout), waiting: null)
                .ConfigureAwait(false);
        }
        catch (Exception ex) {
            // A record that could not be written, a run taken over, a shutdown: the advance ends, never the method.
            return WorkflowRunEnd.Thrown(ex);
        }
    }

    // The wait's answer, behind the hold of the run's job: the oldest signal of its name, taken and recorded in one
    // transaction (FR-019); or, when none was sent, nothing once the deadline passed (FR-018); or the end of the advance,
    // with the run waiting until the deadline and woken by the next signal (FR-020, FR-022). A new wait's record is written
    // in every case, so a replay finds the deadline it began with.
    private async ValueTask<RecordAnswer<T?>> TakeSignalAsync<T>(Signal<T> signal, string name, int position,
        DateTimeOffset until, WorkflowStepRow? waiting) where T : class {
        // FR-048: a span under the advance's, and a count, only while someone listens.
        if (!Observed) return await TakeSignalCoreAsync(signal, name, position, until, waiting).ConfigureAwait(false);

        var activity = WorkflowTelemetry.StartStep(WorkflowTelemetry.WaitKind, context.Workflow.Name, RunId, name, position);
        RecordAnswer<T?> answer;
        try {
            answer = await TakeSignalCoreAsync(signal, name, position, until, waiting).ConfigureAwait(false);
        }
        catch (Exception ex) {
            WorkflowTelemetry.EndStep(activity, WorkflowTelemetry.WaitKind, context.Workflow.Name, WorkflowTelemetry.Error,
                ex.Message);
            throw;
        }

        if (answer.End is { } end)
            WorkflowTelemetry.EndStep(activity, WorkflowTelemetry.WaitKind, context.Workflow.Name, OutcomeOf(end), ErrorOf(end));
        else
            WorkflowTelemetry.EndStep(activity, WorkflowTelemetry.WaitKind, context.Workflow.Name,
                answer.Value is null ? WorkflowTelemetry.TimedOut : WorkflowTelemetry.Succeeded, null);
        return answer;
    }

    private async ValueTask<RecordAnswer<T?>> TakeSignalCoreAsync<T>(Signal<T> signal, string name, int position,
        DateTimeOffset until, WorkflowStepRow? waiting) where T : class {
        var ct = context.Token;
        var session = context.Session;
        var now = Now();
        WorkflowStepRow answered;
        await using (var scope = await context.UnitOfWork.BeginAsync(default, ct).ConfigureAwait(false)) {
            if (await context.Job.HoldAsync(ct).ConfigureAwait(false)) {
                await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return WorkflowRunEnd.StopRequested;
            }

            var taken = await session.QueryFirstOrDefaultAsync<WorkflowSignalRow>(
                    $"""
                     SELECT id, value FROM elarion_workflow_signals
                     WHERE run_id = {RunId} AND name = {signal.Name}
                     ORDER BY id
                     LIMIT 1
                     """,
                    ct)
                .ConfigureAwait(false);
            var stepId = StepIds.Of(RunId, name);
            if (taken is not null) {
                await session.ExecuteAsync($"DELETE FROM elarion_workflow_signals WHERE id = {taken.Id}", ct)
                    .ConfigureAwait(false);
                answered = Record(name, position, stepId, WorkflowStepStates.Succeeded, taken.Value, null, until);
            } else if (now >= until) {
                answered = Record(name, position, stepId, WorkflowStepStates.TimedOut, null, null, until);
            } else {
                if (waiting is null) {
                    var record = Record(name, position, stepId, WorkflowStepStates.Waiting, null, null, until);
                    await InsertAsync(record, ct).ConfigureAwait(false);
                    await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    Remember(record);
                }

                return WorkflowRunEnd.Wait(new SignalWait(until, RunId, signal.Name));
            }

            if (waiting is null)
                await InsertAsync(answered, ct).ConfigureAwait(false);
            else
                await UpdateAsync(answered, ct).ConfigureAwait(false);
            await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (waiting is null)
            Remember(answered);
        else
            context.Replace(answered);
        return Replayed(SignalValue<T>(answered, out var value), value, answered);
    }

    // FR-021: a delay is a record of the run named by its place among the delays. Its deadline is recorded the first time
    // the method reaches it; a time that passed goes on at once, a later one ends the advance with the run due then.
    private async ValueTask<RecordAnswer<bool>> DelayCoreAsync(Func<DateTimeOffset, DateTimeOffset> until) {
        var name = $"{DelayMark}{++_delays}";
        _asked.Add(name);
        if (mode == WorkflowRunMode.Check) {
            if (CheckRecord(name) is { } checkedEnd) return checkedEnd;

            return context.Records[_asked.Count - 1].State == WorkflowStepStates.Waiting ? WorkflowRunEnd.Stop : true;
        }

        try {
            if (context.TryGetRecord(name, out var record)) {
                _answered++;
                if (record.State != WorkflowStepStates.Waiting) return true;

                // A cancelled run waits no longer (FR-028); a check stops where the record waits.
                if (mode == WorkflowRunMode.Cancel || dry) return WorkflowRunEnd.Stop;

                var deadline = record.UntilOnUtc!.Value;
                if (Now() < deadline) return WorkflowRunEnd.Wait(new JobWait(deadline));

                var ended = record with { State = WorkflowStepStates.Succeeded, EndedOnUtc = Now() };
                var activity = Observed
                    ? WorkflowTelemetry.StartStep(WorkflowTelemetry.DelayKind, context.Workflow.Name, RunId, name,
                        record.Position)
                    : null;
                try {
                    await using var scope = await context.UnitOfWork.BeginAsync(default, context.Token).ConfigureAwait(false);
                    if (await context.Job.HoldAsync(context.Token).ConfigureAwait(false)) {
                        await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        EndDelay(activity, WorkflowTelemetry.Stopped);
                        return WorkflowRunEnd.StopRequested;
                    }

                    await UpdateAsync(ended, context.Token).ConfigureAwait(false);
                    await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) {
                    EndDelay(activity, WorkflowTelemetry.Error, ex.Message);
                    throw;
                }

                EndDelay(activity, WorkflowTelemetry.Succeeded);
                context.Replace(ended);
                return true;
            }

            if (mode == WorkflowRunMode.Cancel) return WorkflowRunEnd.Stop;
            if (RefuseNew(name, out var position) is { } refused) return refused;
            if (dry) return WorkflowRunEnd.Stop;

            var now = Now();
            var at = until(now);
            var passed = at <= now;
            var started = Observed
                ? WorkflowTelemetry.StartStep(WorkflowTelemetry.DelayKind, context.Workflow.Name, RunId, name, position)
                : null;
            try {
                await WriteAsync(Record(name, position, StepIds.Of(RunId, name),
                    passed ? WorkflowStepStates.Succeeded : WorkflowStepStates.Waiting, null, null, at)).ConfigureAwait(false);
            }
            catch (Exception ex) {
                EndDelay(started, WorkflowTelemetry.Error, ex.Message);
                throw;
            }

            EndDelay(started, passed ? WorkflowTelemetry.Succeeded : WorkflowTelemetry.Waiting);
            return passed ? true : WorkflowRunEnd.Wait(new JobWait(at));
        }
        catch (Exception ex) {
            return WorkflowRunEnd.Thrown(ex);
        }
    }

    // The test host's check of a wait or a delay (FR-041): the record at its place must have its name.
    private WorkflowRunEnd? CheckRecord(string name) {
        var index = _asked.Count - 1;
        if (EndOfRecord(name, index)) return WorkflowRunEnd.Stop;

        var recorded = context.Records[index];
        return string.Equals(recorded.Name, name, StringComparison.Ordinal)
            ? null
            : WorkflowRunErrors.Differs(context, index + 1, name, recorded.Name);
    }

    // Whether the check reached the end of what the method recorded: the end of the record, or, before the undos, the first
    // undo's record, which a cancelled run writes after the place its method reached. What the method asked for there has
    // no record, so it takes no place: the undos' records follow the method's.
    private bool EndOfRecord(string name, int index) {
        if (index < context.Records.Count
            && (_undoing || !context.Records[index].Name.StartsWith(UndoMark, StringComparison.Ordinal)))
            return false;

        _asked.Remove(name);
        return true;
    }

    // A recorded value as the method gets it, or how the advance ends when the value cannot be read: the run stalls
    // (FR-031), and a test fails at once.
    private RecordAnswer<T?> Replayed<T>(AppError? unreadable, T? value, WorkflowStepRow record) where T : class {
        if (unreadable is null) return value;

        return Unreadable(unreadable, record);
    }

    // A recorded answer the code can no longer read: the run stalls (FR-031); a test's drain fails it at once (FR-041).
    private WorkflowRunEnd Unreadable(AppError unreadable, WorkflowStepRow record) {
        return context.Job.IsTestDrain ? WorkflowRunEnd.Fail(unreadable) : WorkflowRunErrors.Unreadable(unreadable, record);
    }

    // A wait's recorded answer: the signal's value read from its JSON, or nothing for a wait that timed out.
    private AppError? SignalValue<T>(WorkflowStepRow record, out T? value) where T : class {
        value = null;
        if (record.State != WorkflowStepStates.Succeeded || record.Answer is null) return null;

        try {
            value = JsonSerializer.Deserialize(record.Answer, context.Json.GetTypeInfo<T>());
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException) {
            return AppError.Internal(
                $"The recorded value of '{record.Name}' of the run {RunId} cannot be read as '{typeof(T).FullName}': "
                + ex.Message, WorkflowErrors.AnswerUnreadable);
        }
    }

    // A waiting record's end in its place, guarded by its state, so it is recorded once.
    private Task<int> UpdateAsync(WorkflowStepRow record, CancellationToken ct) {
        return context.Session.ExecuteAsync(
            $"""
             UPDATE elarion_workflow_steps
             SET state = {record.State}, answer = {record.Answer}, error = {record.Error}, ended_on_utc = {record.EndedOnUtc}
             WHERE run_id = {RunId} AND name = {record.Name} AND state = {WorkflowStepStates.Waiting}
             """,
            ct);
    }

    private async ValueTask<StepAnswer<TResponse>> StepCoreAsync<TRequest, TResponse>(string name, TRequest request)
        where TRequest : notnull {
        // FR-014: a step is found by its name, so a name asked for twice would answer the first step's record.
        if (!_asked.Add(name))
            return WorkflowRunEnd.Fail(AppError.Internal(
                $"The workflow '{context.Workflow.Name}' asked for the step '{name}' a second time in the run "
                + $"{RunId}. A step is found by its name, so each name is asked for once per run: give each step, and "
                + "each step of a loop, a name of its own (\"charge-{item.Id}\").", WorkflowErrors.StepRepeated));

        if (mode == WorkflowRunMode.Check) {
            var index = _asked.Count - 1;
            if (EndOfRecord(name, index)) return WorkflowRunEnd.Stop;

            var recorded = context.Records[index];
            if (!string.Equals(recorded.Name, name, StringComparison.Ordinal))
                return WorkflowRunErrors.Differs(context, index + 1, name, recorded.Name);

            // A step that waits for its job is the end of what the record answers.
            if (recorded.State == WorkflowStepStates.Waiting) return WorkflowRunEnd.Stop;

            return Answer<TResponse>(recorded, out var checkedAnswer) is { } unreadable
                ? WorkflowRunErrors.Unreadable(unreadable, recorded)
                : checkedAnswer;
        }

        if (context.TryGetRecord(name, out var record)) {
            _answered++;
            // FR-012: a step that runs as a job answers once the job ended, and waits for it until then. A check stops at
            // it: the job's answer is not recorded yet.
            if (record.State == WorkflowStepStates.Waiting) {
                if (dry) return WorkflowRunEnd.Stop;

                try {
                    return await AnswerFromJobAsync<TResponse>(record).ConfigureAwait(false);
                }
                catch (Exception ex) {
                    return WorkflowRunEnd.Thrown(ex);
                }
            }

            if (Answer<TResponse>(record, out var replayed) is not { } unreadable) return replayed;

            return Unreadable(unreadable, record);
        }

        // A cancelled run sends no new step, only its undos (FR-028).
        if (mode == WorkflowRunMode.Cancel && !_undoing) return WorkflowRunEnd.Stop;
        if (RefuseNew(name, out var position) is { } refused) return refused;
        // A check reached the end of the record: what follows would be sent, and is not.
        if (dry) return WorkflowRunEnd.Stop;

        try {
            return await RunNewAsync<TRequest, TResponse>(name, request, position).ConfigureAwait(false);
        }
        catch (Exception ex) {
            // A record that could not be written, a run taken over, a shutdown: the advance ends, never the method.
            return WorkflowRunEnd.Thrown(ex);
        }
    }

    // The place of a record the run has not got, or why there is none: a new record while a recorded one was not asked for
    // means the method no longer fits its record (FR-030), and a run has at most MaxSteps records (FR-016), waits and
    // delays included.
    private WorkflowRunEnd? RefuseNew(string name, out int position) {
        position = context.Records.Count + 1;
        if (_answered < context.Records.Count) {
            var missing = context.Records.First(r => !_asked.Contains(r.Name));
            return WorkflowRunErrors.Differs(context, _asked.Count, name, missing.Name);
        }

        if (position > IWorkflowRun.MaxSteps)
            return WorkflowRunEnd.Fail(AppError.Internal(
                $"The workflow '{context.Workflow.Name}' asked for the step '{name}', number {position} of the run {RunId}, "
                + $"over the limit of {IWorkflowRun.MaxSteps} steps a run has. Split the work: start a workflow per part, "
                + "or let a step that is a job work through a list.", WorkflowErrors.TooManySteps));

        if (position == IWorkflowRun.StepWarning && !dry)
            context.Logger.LogWarning(
                "The workflow run {RunId} ({Workflow}) runs its step number {Position}, '{Step}': a run has at most {Max} "
                + "steps, and its replay reads every record at every advance.", RunId, context.Workflow.Name, position,
                name, IWorkflowRun.MaxSteps);

        return null;
    }

    // A recorded answer as the method gets it: the success value read from its JSON, or the recorded failure.
    private AppError? Answer<TResponse>(WorkflowStepRow record, out StepAnswer<TResponse> answer) {
        answer = default;
        if (record.State == WorkflowStepStates.Failed) {
            answer = Result<TResponse>.Failure(JobErrorText.Read(record.Error)
                                               ?? AppError.Internal($"The step '{record.Name}' failed."));
            return null;
        }

        if (typeof(TResponse) == typeof(Unit) || record.Answer is null) {
            answer = Result<TResponse>.Success(default!);
            return null;
        }

        try {
            answer = Result<TResponse>.Success(JsonSerializer.Deserialize(record.Answer, context.Json.GetTypeInfo<TResponse>())!);
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException) {
            return AppError.Internal(
                $"The recorded answer of the step '{record.Name}' of the run {RunId} cannot be read as "
                + $"'{typeof(TResponse).FullName}': {ex.Message}", WorkflowErrors.AnswerUnreadable);
        }
    }

    private async ValueTask<StepAnswer<TResponse>> RunNewAsync<TRequest, TResponse>(string name, TRequest request,
        int position) where TRequest : notnull {
        var stepId = StepIds.Of(RunId, name);
        // FR-012: a step whose handler is a [Job] runs as that job.
        var job = context.Services.GetService<JobCatalog>() is { } jobs && jobs.TryFor(typeof(TRequest), out var found)
            ? found
            : null;
        // FR-048: a span under the advance's, and a count, only while someone listens.
        if (!Observed) return await RunNewCoreAsync<TRequest, TResponse>(name, request, position, stepId, job).ConfigureAwait(false);

        var kind = KindOf(name, job is not null ? WorkflowTelemetry.JobKind : WorkflowTelemetry.StepKind);
        var activity = WorkflowTelemetry.StartStep(kind, context.Workflow.Name, RunId, name, position);
        StepAnswer<TResponse> answer;
        try {
            answer = await RunNewCoreAsync<TRequest, TResponse>(name, request, position, stepId, job).ConfigureAwait(false);
        }
        catch (Exception ex) {
            WorkflowTelemetry.EndStep(activity, kind, context.Workflow.Name, WorkflowTelemetry.Error, ex.Message);
            throw;
        }

        EndStep(activity, kind, answer);
        return answer;
    }

    private async ValueTask<StepAnswer<TResponse>> RunNewCoreAsync<TRequest, TResponse>(string name, TRequest request,
        int position, Guid stepId, JobDescriptor? job) where TRequest : notnull {
        if (job is not null)
            return await EnqueueJobAsync<TRequest, TResponse>(name, request, position, stepId, job).ConfigureAwait(false);

        var metadata = context.Services.GetKeyedService<HandlerMetadata>(typeof(TRequest));
        // FR-010: a command whose handler runs in the command transaction records its answer in that transaction.
        var transactional = request is ICommand && metadata?.GetAttribute<NoTransactionAttribute>() is null;
        // FR-046: the step starts; its record tells its end.
        context.Started(name, position);
        return transactional
            ? await RunInTransactionAsync<TRequest, TResponse>(name, request, position, stepId, metadata).ConfigureAwait(false)
            : await RunAtLeastOnceAsync<TRequest, TResponse>(name, request, position, stepId).ConfigureAwait(false);
    }

    // FR-010: the run's unit of work owns the transaction the handler's own transaction stage joins, so the step's data and
    // its record commit together, while the run's job is held by this attempt. A serialization failure or a deadlock runs
    // the step again as the handler's own stage would (the shared helpers of Elarion.Pipeline).
    private async ValueTask<StepAnswer<TResponse>> RunInTransactionAsync<TRequest, TResponse>(string name, TRequest request,
        int position, Guid stepId, HandlerMetadata? metadata) where TRequest : notnull {
        var unitOfWork = context.UnitOfWork;
        var options = context.TransactionOptions;
        var declaration = WorkflowTransactions.DeclarationOf(metadata);
        var unitOfWorkOptions = new UnitOfWorkOptions {
            IsolationLevel = declaration.IsolationLevel, LockTimeout = declaration.LockTimeout ?? options.LockTimeout
        };
        var runs = UnitOfWorkRuns.Runs(declaration, options);
        var handler = metadata ?? new HandlerMetadata(typeof(TRequest), typeof(TRequest), typeof(Result<TResponse>));
        var classifiers = context.Classifiers;
        var translators = context.Translators;
        var afterCommit = context.AfterCommit;
        var ct = context.Token;
        for (var run = 1;; run++) {
            var mark = AfterCommitWork.Mark();
            var owns = false;
            ConcurrencyFailureKind aborted = default;
            StepAnswer<TResponse>? done = null;
            AppError? failed = null;
            Exception? thrown = null;
            // The handler's after-commit work runs once the step's record committed, not when its own stage returns.
            AfterCommitWork.Frame? frame = null;
            var previous = afterCommit?.Open(out frame);
            try {
                await using var scope = await unitOfWork.BeginAsync(unitOfWorkOptions, ct).ConfigureAwait(false);
                owns = scope.OwnsTransaction;
                // FR-028: a run asked to stop sends no further step, before its handler runs.
                if (await context.Job.HoldAsync(ct).ConfigureAwait(false)) {
                    await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return WorkflowRunEnd.StopRequested;
                }

                Result<TResponse> result;
                using (context.Job.EnterStep(stepId))
                    result = await context.Sender.SendAsync<TRequest, TResponse>(request, ct).ConfigureAwait(false);

                if (result.IsSuccess) {
                    if (Serialize(name, result.Value, out var answer) is { } refusal) {
                        await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        done = WorkflowRunEnd.Fail(refusal);
                    } else {
                        var record = Record(name, position, stepId, WorkflowStepStates.Succeeded, answer, null);
                        await InsertAsync(record, ct).ConfigureAwait(false);
                        await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                        Remember(record);
                        done = result;
                    }
                } else {
                    await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    failed = result.Error;
                }
            }
            catch (JobTakenOverException ex) {
                done = WorkflowRunEnd.Thrown(ex);
            }
            catch (OperationCanceledException ex) {
                done = WorkflowRunEnd.Thrown(ex);
            }
            catch (Exception ex) when (UnitOfWorkRuns.RunAgain(ex, owns, run, runs, classifiers, ct, out aborted)) { }
            catch (Exception ex) when (UnitOfWorkFailureAnswers.TryAnswer<Result<TResponse>>(
                                           ex, handler, translators, classifiers, owns, out var translated)) {
                UnitOfWorkFailureAnswers.Report(translated, context.Services.GetService<ILoggerFactory>());
                failed = translated.Failure.Error;
            }
            catch (Exception ex) {
                thrown = ex;
            }
            finally {
                if (afterCommit is not null) AfterCommitWork.Restore(previous);
            }

            var work = frame?.Take();
            if (done is { } finished) {
                if (finished.End is null && work is not null) await RunAfterCommitAsync(name, work).ConfigureAwait(false);
                return finished;
            }

            if (failed is not null) return await FailedAsync<TResponse>(name, position, stepId, failed).ConfigureAwait(false);
            if (thrown is not null) return await ThrownAsync<TResponse>(name, position, stepId, thrown).ConfigureAwait(false);

            await UnitOfWorkRuns.PrepareAsync(unitOfWork, handler, aborted, run, mark, options, ct).ConfigureAwait(false);
        }
    }

    // FR-011: a query, or a command whose handler declares [NoTransaction], runs before its record is written, so a crash
    // in between runs it again, with the same step id, which its handler reads as IJobContext.JobId.
    private async ValueTask<StepAnswer<TResponse>> RunAtLeastOnceAsync<TRequest, TResponse>(string name, TRequest request,
        int position, Guid stepId) where TRequest : notnull {
        Result<TResponse> result;
        try {
            using (context.Job.EnterStep(stepId))
                result = await context.Sender.SendAsync<TRequest, TResponse>(request, context.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JobTakenOverException or OperationCanceledException) {
            return WorkflowRunEnd.Thrown(ex);
        }
        catch (Exception ex) {
            return await ThrownAsync<TResponse>(name, position, stepId, ex).ConfigureAwait(false);
        }

        if (!result.IsSuccess) return await FailedAsync<TResponse>(name, position, stepId, result.Error).ConfigureAwait(false);

        if (Serialize(name, result.Value, out var answer) is { } refusal) return WorkflowRunEnd.Fail(refusal);

        await WriteAsync(Record(name, position, stepId, WorkflowStepStates.Succeeded, answer, null)).ConfigureAwait(false);
        return result;
    }

    // FR-012: the step's job is enqueued with its job's queue, key, limits and retries, under the step's id and with the
    // run's job as its parent, in the tenant of the run, together with a waiting record and behind the hold of the run's
    // job: a replay finds the record and never enqueues again, and a run taken over enqueues nothing. The advance then
    // ends with the run waiting for the job. An enqueue that the job's WhenWaiting rule answers with another job of its key
    // adds nothing: a step runs as a job of its own, whose answer is recorded once, so the step answers a failure.
    private async ValueTask<StepAnswer<TResponse>> EnqueueJobAsync<TRequest, TResponse>(string name, TRequest request,
        int position, Guid stepId, JobDescriptor job) where TRequest : notnull {
        if (job.OwnStore)
            return WorkflowRunEnd.Fail(AppError.Internal(
                $"The step '{name}' of the workflow run {RunId} runs as the job '{job.Name}', which belongs to the "
                + "application's own store ([AcrossTenants]): a run lives in the store of its tenant and cannot wait for "
                + "it. Give the step a job of the tenant, or let a step enqueue the job without waiting for it.",
                WorkflowErrors.StepJobRefused));

        var services = context.Services;
        var session = context.Session;
        var json = context.Json.Options;
        var now = Now();
        var row = SqlJobs.NewRow(job, request, json, now, now, enqueuedBy: null, TenantLabel.Read(services))
            with { Id = stepId, ParentId = RunId };
        var waiting = Record(name, position, stepId, WorkflowStepStates.Waiting, null, null);
        var ct = context.Token;
        EnqueuedJob enqueued;
        await using (var scope = await context.UnitOfWork.BeginAsync(default, ct).ConfigureAwait(false)) {
            if (await context.Job.HoldAsync(ct).ConfigureAwait(false)) {
                await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return WorkflowRunEnd.StopRequested;
            }

            enqueued = await SqlJobs.EnqueueInTransactionAsync(session, JobTables.Default, row, job, request, json, ct)
                .ConfigureAwait(false);
            if (enqueued.Id != row.Id) {
                await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            } else {
                await InsertAsync(waiting, ct).ConfigureAwait(false);
                // The same wake-up and client event as any enqueue, after the commit.
                var store = SqlJobs.StoreKeyOf(services);
                SqlJobs.EnqueuedAfterCommit(session, services, store, row.Queue, row.DueOnUtc);
                JobChangeFeed.AfterCommit(session, services, JobChange.Of(row, store));
                await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        if (enqueued.Id != row.Id) {
            var taken = AppError.Conflict(
                $"The step '{name}' of the workflow run {RunId} runs as the job '{job.Name}', and its enqueue was "
                + $"answered by the job {enqueued.Id} of the same key, which waits ({enqueued.Outcome} by the job's rule "
                + $"WhenWaiting.{job.WhenWaiting}). A step runs as a job of its own, so nothing was enqueued. Declare the "
                + "job WhenWaiting.Add to run it as a step, or wait for the other job's end in the method.",
                WorkflowErrors.StepJobTaken);
            await WriteAsync(Record(name, position, stepId, WorkflowStepStates.Failed, null, JobErrorText.Write(taken)))
                .ConfigureAwait(false);
            return Result<TResponse>.Failure(taken);
        }

        Remember(waiting);
        return WorkflowRunEnd.Wait(new JobEndWait(stepId));
    }

    // FR-012: the answer of a step that waited for its job, once the job ended: its kept answer, or its error, recorded in
    // the place of the waiting record behind the hold of the run's job, so it is recorded once. A job that has not ended
    // keeps the run waiting.
    private async ValueTask<StepAnswer<TResponse>> AnswerFromJobAsync<TResponse>(WorkflowStepRow waiting) {
        var ct = context.Token;
        var job = await context.Session.QueryFirstOrDefaultAsync<WorkflowStepJob>(
                $"SELECT id, name, state, error, answer FROM elarion_jobs WHERE id = {waiting.StepId}", ct)
            .ConfigureAwait(false);
        if (job is { State: JobStates.Waiting or JobStates.Running }) return WorkflowRunEnd.Wait(new JobEndWait(waiting.StepId));

        // FR-048: reading the answer of the step's job that ended is the step's end, a span of its own.
        if (!Observed) return await RecordJobAnswerAsync<TResponse>(waiting, job).ConfigureAwait(false);

        var kind = KindOf(waiting.Name, WorkflowTelemetry.JobKind);
        var activity = WorkflowTelemetry.StartStep(kind, context.Workflow.Name, RunId, waiting.Name, waiting.Position);
        StepAnswer<TResponse> answer;
        try {
            answer = await RecordJobAnswerAsync<TResponse>(waiting, job).ConfigureAwait(false);
        }
        catch (Exception ex) {
            WorkflowTelemetry.EndStep(activity, kind, context.Workflow.Name, WorkflowTelemetry.Error, ex.Message);
            throw;
        }

        EndStep(activity, kind, answer);
        return answer;
    }

    private async ValueTask<StepAnswer<TResponse>> RecordJobAnswerAsync<TResponse>(WorkflowStepRow waiting,
        WorkflowStepJob? job) {
        var ct = context.Token;
        var answered = Ended(waiting, job);
        await using (var scope = await context.UnitOfWork.BeginAsync(default, ct).ConfigureAwait(false)) {
            if (await context.Job.HoldAsync(ct).ConfigureAwait(false)) {
                await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return WorkflowRunEnd.StopRequested;
            }

            await context.Session.ExecuteAsync(
                    $"""
                     UPDATE elarion_workflow_steps
                     SET state = {answered.State}, answer = {answered.Answer}, error = {answered.Error},
                         ended_on_utc = {answered.EndedOnUtc}
                     WHERE run_id = {RunId} AND name = {answered.Name} AND state = {WorkflowStepStates.Waiting}
                     """,
                    ct)
                .ConfigureAwait(false);
            await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        context.Replace(answered);
        if (Answer<TResponse>(answered, out var result) is not { } unreadable) return result;

        return Unreadable(unreadable, answered);
    }

    // The record of a step whose job ended: succeeded with the job's answer, or failed with what ended the job.
    private WorkflowStepRow Ended(WorkflowStepRow waiting, WorkflowStepJob? job) {
        var name = waiting.Name;
        var ended = waiting with { EndedOnUtc = Now() };
        if (job is { State: JobStates.Succeeded }) {
            var size = job.Answer is null ? 0 : Encoding.UTF8.GetByteCount(job.Answer);
            if (size <= IWorkflowRun.MaxAnswerBytes)
                return ended with { State = WorkflowStepStates.Succeeded, Answer = job.Answer };

            return Failed(ended, AppError.Internal(
                $"The answer of the step '{name}' is {size.ToString("N0", CultureInfo.InvariantCulture)} bytes as JSON, "
                + $"over the limit of {IWorkflowRun.MaxAnswerBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes "
                + "(1 MB) a recorded answer has; it was not recorded. Put a large result into blob storage, and let the "
                + "step answer its reference.", WorkflowErrors.AnswerTooLarge));
        }

        var error = job switch {
            null => AppError.Internal(
                $"The job {waiting.StepId} of the step '{name}' is gone before the run read its end: it was deleted or "
                + "purged.", WorkflowErrors.StepJobMissing),
            { State: JobStates.Cancelled } => AppError.Conflict(
                $"The job '{job.Name}' ({job.Id}) of the step '{name}' was cancelled.", WorkflowErrors.StepCancelled),
            { State: JobStates.Superseded } => AppError.Conflict(
                $"The job '{job.Name}' ({job.Id}) of the step '{name}' was superseded by a newer job of its key.",
                WorkflowErrors.StepSuperseded),
            _ => JobErrorText.Read(job.Error)
                 ?? AppError.Internal($"The job '{job.Name}' ({job.Id}) of the step '{name}' ended as {job.State}.")
        };
        return Failed(ended, error);
    }

    private static WorkflowStepRow Failed(WorkflowStepRow record, AppError error) {
        return record with { State = WorkflowStepStates.Failed, Answer = null, Error = JobErrorText.Write(error) };
    }

    private DateTimeOffset Now() {
        return context.Services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
    }

    // FR-048: whether a step is traced or counted; without a listener nothing of it runs.
    private static bool Observed => WorkflowTelemetry.Source.HasListeners() || WorkflowTelemetry.Steps.Enabled;

    // An undo's record is an undo, whichever way its command runs.
    private static string KindOf(string name, string kind) {
        return name.StartsWith(UndoMark, StringComparison.Ordinal) ? WorkflowTelemetry.UndoKind : kind;
    }

    private void EndStep<TResponse>(Activity? activity, string kind, StepAnswer<TResponse> answer) {
        if (answer.End is { } end)
            WorkflowTelemetry.EndStep(activity, kind, context.Workflow.Name, OutcomeOf(end), ErrorOf(end));
        else if (answer.Result.IsSuccess)
            WorkflowTelemetry.EndStep(activity, kind, context.Workflow.Name, WorkflowTelemetry.Succeeded, null);
        else
            WorkflowTelemetry.EndStep(activity, kind, context.Workflow.Name, WorkflowTelemetry.Failed, answer.Result.Error.Message);
    }

    private void EndDelay(Activity? activity, string outcome, string? error = null) {
        if (activity is not null || WorkflowTelemetry.Steps.Enabled)
            WorkflowTelemetry.EndStep(activity, WorkflowTelemetry.DelayKind, context.Workflow.Name, outcome, error);
    }

    // A step's outcome when the advance ends there instead of answering the method.
    private static string OutcomeOf(WorkflowRunEnd end) {
        return end.Kind switch {
            WorkflowRunEndKind.Wait => WorkflowTelemetry.Waiting,
            WorkflowRunEndKind.Retry => WorkflowTelemetry.Retry,
            WorkflowRunEndKind.Thrown => WorkflowTelemetry.Error,
            WorkflowRunEndKind.Stop or WorkflowRunEndKind.StopRequested => WorkflowTelemetry.Stopped,
            WorkflowRunEndKind.Differs => WorkflowTelemetry.StalledOutcome,
            _ => WorkflowTelemetry.Failed
        };
    }

    private static string? ErrorOf(WorkflowRunEnd end) {
        return end.Error?.Message ?? end.Exception?.SourceException.Message;
    }

    // FR-013: a failure for good is recorded and answered; one that trying again may change waits for the next attempt
    // of the advance, until the last, whose failure is recorded too.
    private async ValueTask<StepAnswer<TResponse>> FailedAsync<TResponse>(string name, int position, Guid stepId,
        AppError error) {
        if (JobOutcomes.IsRetryable(error) && !context.Job.IsLastAttempt)
            return WorkflowRunEnd.Retry(AppError.Create(error.Kind, $"The step '{name}' failed: {error.Message}", error.Code));

        await WriteAsync(Record(name, position, stepId, WorkflowStepStates.Failed, null, JobErrorText.Write(error)))
            .ConfigureAwait(false);
        return Result<TResponse>.Failure(error);
    }

    // An exception of the handler is tried again by the advance's retries (FR-029); on the last attempt it is recorded as
    // an internal error and answered, never thrown into the method.
    private async ValueTask<StepAnswer<TResponse>> ThrownAsync<TResponse>(string name, int position, Guid stepId,
        Exception exception) {
        if (!context.Job.IsLastAttempt) return WorkflowRunEnd.Thrown(exception);

        context.Logger.LogError(exception, "The step '{Step}' of the workflow run {RunId} ({Workflow}) threw on the last "
                                           + "attempt; its failure is recorded.", name, RunId, context.Workflow.Name);
        var error = JobErrorText.OfException(exception);
        await WriteAsync(Record(name, position, stepId, WorkflowStepStates.Failed, null, JobErrorText.Write(error)))
            .ConfigureAwait(false);
        return Result<TResponse>.Failure(error);
    }

    // The answer as its record keeps it, or the refusal: JSON metadata the host has not got, or over 1 MB (FR-015).
    private AppError? Serialize<TResponse>(string name, TResponse value, out string? answer) {
        answer = null;
        if (typeof(TResponse) == typeof(Unit)) return null;

        byte[] bytes;
        try {
            bytes = JsonSerializer.SerializeToUtf8Bytes(value, context.Json.GetTypeInfo<TResponse>());
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or JsonException) {
            return AppError.Internal(
                $"The answer of the step '{name}' cannot be recorded as '{typeof(TResponse).FullName}': {ex.Message}",
                WorkflowErrors.AnswerUnreadable);
        }

        if (bytes.Length > IWorkflowRun.MaxAnswerBytes)
            return AppError.Internal(
                $"The answer of the step '{name}' is {bytes.Length.ToString("N0", CultureInfo.InvariantCulture)} bytes as "
                + $"JSON, over the limit of {IWorkflowRun.MaxAnswerBytes.ToString("N0", CultureInfo.InvariantCulture)} "
                + "bytes (1 MB) a recorded answer has; nothing of the step was recorded. Put a large result into blob "
                + "storage, and let the step answer its reference.", WorkflowErrors.AnswerTooLarge);

        answer = Encoding.UTF8.GetString(bytes);
        return null;
    }

    private WorkflowStepRow Record(string name, int position, Guid stepId, string state, string? answer, string? error,
        DateTimeOffset? until = null) {
        return new WorkflowStepRow {
            RunId = RunId,
            Position = position,
            Name = name,
            StepId = stepId,
            State = state,
            Answer = answer,
            Error = error,
            EndedOnUtc = Now(),
            UntilOnUtc = until
        };
    }

    // A record of its own: in a transaction that holds the run's job, so a run taken over records nothing.
    private async ValueTask WriteAsync(WorkflowStepRow record) {
        var ct = context.Token;
        await using (var scope = await context.UnitOfWork.BeginAsync(default, ct).ConfigureAwait(false)) {
            // The record of what ran is written even when the run was asked to stop: the next hold stops it, and the
            // record lets an undo take the step back.
            await context.Job.HoldAsync(ct).ConfigureAwait(false);
            await InsertAsync(record, ct).ConfigureAwait(false);
            await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        Remember(record);
    }

    private Task<int> InsertAsync(WorkflowStepRow record, CancellationToken ct) {
        return context.Session.ExecuteAsync(
            $"""
             INSERT INTO elarion_workflow_steps (run_id, position, name, step_id, state, answer, error, ended_on_utc,
                 until_on_utc)
             VALUES ({record.RunId}, {record.Position}, {record.Name}, {record.StepId}, {record.State}, {record.Answer},
                     {record.Error}, {record.EndedOnUtc}, {record.UntilOnUtc})
             """,
            ct);
    }

    private void Remember(WorkflowStepRow record) {
        context.Add(record);
        _answered++;
    }

    private async ValueTask RunAfterCommitAsync(string name, List<Func<CancellationToken, ValueTask>> work) {
        foreach (var item in work)
            try {
                await item(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) {
                context.Logger.LogError(ex, "After-commit work of the step '{Step}' of the workflow run {RunId} failed; "
                                            + "the step's answer is unchanged.", name, RunId);
            }
    }
}

/// <summary>
/// The undo of a step the method asked for with one (FR-025): the step's name, the function that makes the command from
/// the step's answer, and the call that sends it with its types.
/// </summary>
/// <param name="Step">The step's name.</param>
/// <param name="RunAsync">Sends the undo command as the record <c>@undo:{step}</c>.</param>
/// <param name="Make">Makes the undo command; called when the undo runs.</param>
internal sealed record PendingUndo(
    string Step,
    Func<WorkflowRun, string, object, ValueTask<StepAnswer<Unit>>> RunAsync,
    Func<object> Make);

/// <summary>What a step answers: the handler's result for the method, or how the advance ends instead.</summary>
internal readonly struct StepAnswer<TResponse> {
    private StepAnswer(Result<TResponse> result, WorkflowRunEnd? end) {
        Result = result;
        End = end;
    }

    public Result<TResponse> Result { get; }

    public WorkflowRunEnd? End { get; }

    public static implicit operator StepAnswer<TResponse>(Result<TResponse> result) => new(result, null);

    public static implicit operator StepAnswer<TResponse>(WorkflowRunEnd end) => new(default, end);
}

/// <summary>What a wait or a delay answers: the value for the method, or how the advance ends instead.</summary>
internal readonly struct RecordAnswer<TValue> {
    private RecordAnswer(TValue value, WorkflowRunEnd? end) {
        Value = value;
        End = end;
    }

    public TValue Value { get; }

    public WorkflowRunEnd? End { get; }

    public static implicit operator RecordAnswer<TValue>(TValue value) => new(value, null);

    public static implicit operator RecordAnswer<TValue>(WorkflowRunEnd end) => new(default!, end);
}

/// <summary>Why the code no longer fits a run's record (FR-030, FR-031).</summary>
internal enum WorkflowMismatchCause {
    /// <summary>The method asked for a step, a wait or a delay where the record has another, or returned before a record.</summary>
    StepsDiffer,

    /// <summary>A recorded answer, or a signal's value, cannot be read as the type the method asks for.</summary>
    AnswerUnreadable
}

/// <summary>
/// Where the code no longer fits a run's record: the record at <paramref name="Position"/>, what the method asked for there,
/// and the sentence a stalled run keeps as its reason.
/// </summary>
/// <param name="Cause">Why it does not fit.</param>
/// <param name="Position">The place, from 1: the number of the step the method asked for, or of the unreadable record.</param>
/// <param name="Recorded">The record's name: the one not asked for, or the one that does not read.</param>
/// <param name="Asked">What the method asked for there; <see langword="null"/> when it returned, or for an unreadable answer.</param>
/// <param name="Reason">The sentence that names them.</param>
internal sealed record WorkflowMismatch(
    WorkflowMismatchCause Cause,
    int Position,
    string Recorded,
    string? Asked,
    string Reason);

/// <summary>The errors of a run that no longer fits its record.</summary>
internal static class WorkflowRunErrors {
    /// <summary>
    /// The end of a call whose method asked for <paramref name="asked"/> where the record has <paramref name="recorded"/>,
    /// or returned before it.
    /// </summary>
    public static WorkflowRunEnd Differs(WorkflowRunContext context, int position, string? asked, string recorded) {
        var reason = asked is null
            ? $"The method returned before the record '{recorded}', number {position} of the record."
            : $"The method asked for '{asked}' as number {position}, where the record has '{recorded}'.";
        return WorkflowRunEnd.Differs(ReplayDiffers(context, position, asked, recorded),
            new WorkflowMismatch(WorkflowMismatchCause.StepsDiffer, position, recorded, asked, reason));
    }

    /// <summary>The end of a call that met a recorded answer it cannot read (<see cref="WorkflowErrors.AnswerUnreadable"/>).</summary>
    public static WorkflowRunEnd Unreadable(AppError unreadable, WorkflowStepRow record) {
        return WorkflowRunEnd.Differs(unreadable,
            new WorkflowMismatch(WorkflowMismatchCause.AnswerUnreadable, record.Position, record.Name, null, unreadable.Message));
    }

    /// <summary>The method asked for <paramref name="asked"/> where the record has <paramref name="recorded"/>.</summary>
    public static AppError ReplayDiffers(WorkflowRunContext context, int position, string? asked, string recorded) {
        var what = asked is null
            ? $"returned before the step '{recorded}', number {position} of the record"
            : $"asked for the step '{asked}' as number {position}, where the record has '{recorded}'";
        return AppError.Internal(
            $"The workflow '{context.Workflow.Name}' does not replay its run {context.Run.Id}: its method {what}. A "
            + "method must ask for the same steps in the same order when it gets the same answers: read no clock, make no "
            + "Guid, use no Random and await nothing but its run, and keep the steps of a running run when deploying.",
            WorkflowErrors.ReplayDiffers);
    }
}

/// <summary>A step's handler's own transaction declaration, which the run's unit of work takes over (FR-010).</summary>
internal static class WorkflowTransactions {
    /// <summary>
    /// The isolation level, lock timeout and retries <c>[Transaction]</c> declares on the handler: the run's unit of work
    /// owns the transaction the handler's stage joins, which refuses a level that differs from the owner's.
    /// </summary>
    public static TransactionDeclaration DeclarationOf(HandlerMetadata? handler) {
        if (handler?.GetAttribute<TransactionAttribute>() is not { } declared) return default;

        return new TransactionDeclaration(
            declared.IsolationLevel,
            declared.LockTimeout is { } text ? ParseLockTimeout(text) : null,
            declared.Retries >= 0 ? declared.Retries : null);
    }

    // "0", or a whole number with ms, s or min, as the build reads it; the build refuses anything else.
    private static TimeSpan? ParseLockTimeout(string text) {
        if (text == "0") return TimeSpan.Zero;

        var (unit, factor) = text.EndsWith("ms", StringComparison.Ordinal) ? ("ms", 1L)
            : text.EndsWith("min", StringComparison.Ordinal) ? ("min", 60_000L)
            : text.EndsWith('s') ? ("s", 1_000L)
            : (null, 0L);
        if (unit is null
            || !long.TryParse(text.AsSpan(0, text.Length - unit.Length), NumberStyles.None, CultureInfo.InvariantCulture,
                out var number))
            return null;

        return TimeSpan.FromMilliseconds(number * factor);
    }
}
