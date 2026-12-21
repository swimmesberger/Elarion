using System.Data;
using System.Diagnostics;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Jobs;
using Elarion.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.DurableObjects;

/// <summary>
/// The durable objects of one scope (spec 0074, plan "A turn"): hands out the handles, and runs each call of a handle as a
/// turn, with the object's row locked, its state loaded, the method called on a new instance, and its changes saved or
/// undone; runs a due alarm as a turn of the alarm's job.
/// </summary>
/// <remarks>
/// <para>
/// A call outside a transaction waits in memory for its object (FR-012), then begins its own unit of work at read
/// committed and commits before it answers; the root of its transaction, it runs again after a serialization failure or a
/// deadlock (ADR-0147). A call inside the caller's transaction takes a savepoint, so a failure undoes the call alone and
/// lets the object go, and a success keeps it locked until the caller's transaction ends (FR-010). Either bounds its wait
/// for the row by the lock timeout and answers <c>concurrency.locked</c> past it (FR-011).
/// </para>
/// <para>
/// The objects whose calls run in this scope are refused a second call through it (FR-014): the inner call would load
/// the stored state without the outer call's changes, and the outer call would write over what the inner one saved. The
/// chain is a field of this scoped runtime (ADR-0247), so it ends with the call: a call that comes back to its object
/// through a scope of its own, work the method started and does not wait for among them, waits for the object as any
/// caller does and answers <c>concurrency.locked</c> past the lock timeout. A scope serves one flow at a time.
/// </para>
/// </remarks>
internal sealed class DurableObjectRuntime(
    IServiceProvider services,
    DurableObjectCatalog catalog,
    DurableObjectGate gate,
    ISqlSession session,
    ISqlDatabase database,
    IUnitOfWork unitOfWork,
    IElarionJsonSerialization json,
    TimeProvider time) : IDurableObjects, IDurableObjectCalls {
    // The objects whose calls run in this scope, innermost first (FR-014).
    private RunningCall? _running;

    private IConcurrencyFailureClassifier[]? _classifiers;

    // The scope's after-commit queue: a failed call discards the work it enqueued (FR-009).
    private AfterCommitWork? AfterCommit => services.GetService(typeof(AfterCommitWork)) as AfterCommitWork;

    private TransactionOptions Options =>
        services.GetService(typeof(TransactionOptions)) as TransactionOptions ?? TransactionOptions.Default;

    private IConcurrencyFailureClassifier[] Classifiers =>
        _classifiers ??= [.. services.GetServices<IConcurrencyFailureClassifier>()];

    /// <inheritdoc />
    public TInterface Get<TInterface>(string key) where TInterface : class {
        ArgumentNullException.ThrowIfNull(key);
        return Handle<TInterface>(key);
    }

    /// <inheritdoc />
    public TInterface Get<TInterface>(Guid key) where TInterface : class {
        return Handle<TInterface>(key);
    }

    /// <inheritdoc />
    public TInterface Get<TInterface>(long key) where TInterface : class {
        return Handle<TInterface>(key);
    }

    /// <inheritdoc />
    public ValueTask<TResult> CallAsync<TKey, TState, TArgs, TResult>(
        DurableObjectDescriptor<TKey, TState> descriptor,
        DurableObjectMethod method,
        TKey key,
        TArgs args,
        Func<object, TArgs, CancellationToken, ValueTask<TResult>> invoke,
        CancellationToken ct)
        where TKey : notnull
        where TState : class {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(invoke);

        var id = new DurableObjectId(TenantOf(descriptor), descriptor.Name, DurableObjectKeys.Format(key));
        ThrowIfRunning(id);
        var call = new Call<TKey, TState, TArgs, TResult>(descriptor, method, key, id, args, invoke);
        if (method.ReadsOnly) return ReadAsync(call, ct);

        return session.CurrentTransaction is null ? InOwnTransactionAsync(call, ct) : InCallerTransactionAsync(call, ct);
    }

    /// <summary>
    /// Runs the due alarm of the object of <paramref name="command"/> (plan, "The alarm"), in the scope of its job's run:
    /// locks the object, ends when no alarm is set, enqueues the job again for an alarm that was moved to a later time,
    /// and otherwise empties the alarm and calls <see cref="IDurableAlarm.OnAlarmAsync"/> as a turn; the job is marked
    /// done in the turn's transaction, so the alarm runs once (FR-024 to FR-026).
    /// </summary>
    public async ValueTask<AppError?> RunAlarmAsync<TKey, TState>(DurableObjectDescriptor<TKey, TState> descriptor,
        DurableAlarmCommand command, CancellationToken ct) where TKey : notnull where TState : class {
        var tenant = TenantLabel.Read(services) ?? "";
        if (!string.Equals(tenant, command.Tenant, StringComparison.Ordinal))
            return AppError.Internal(
                $"The alarm of the durable object '{descriptor.Name}' runs in the tenant '{tenant}', but belongs to "
                + $"'{command.Tenant}'.", "durable_object.alarm_tenant");

        var id = new DurableObjectId(tenant, descriptor.Name, command.Key);
        var key = DurableObjectKeys.Parse<TKey>(command.Key);
        var job = services.GetRequiredService<JobRun>();
        var activity = DurableObjectTelemetry.StartCall(descriptor.Name, DurableObjectTelemetry.AlarmMethod);
        var outcome = DurableObjectTelemetry.Error;
        string? error = null;
        var previous = _running;
        _running = new RunningCall(id, previous);
        try {
            var afterCommit = AfterCommit;
            var mark = afterCommit?.Mark() ?? 0;
            try {
                var waitStarted = DurableObjectTelemetry.StartWait();
                await using var scope = await unitOfWork.BeginAsync(
                        new UnitOfWorkOptions { IsolationLevel = IsolationLevel.ReadCommitted, LockTimeout = Options.LockTimeout },
                        ct)
                    .ConfigureAwait(false);
                job.StartTransactionRun();
                var row = await DurableObjectStore.LockExistingAsync(session, id, ct).ConfigureAwait(false);
                DurableObjectTelemetry.EndWait(waitStarted, descriptor.Name);
                if (row?.AlarmOnUtc is { } at && at > time.GetUtcNow()) {
                    // Moved to a later time: the job waits for it again, so the alarm does not run for the old one (FR-025).
                    await EnsureAlarmAsync(descriptor, id, at, resetAttempts: false, ct).ConfigureAwait(false);
                    row = null;
                }

                if (row?.AlarmOnUtc is null) {
                    // Cleared, moved, or the object is gone: nothing runs, and the job is done.
                    await job.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
                    await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    outcome = DurableObjectTelemetry.Succeeded;
                    return null;
                }

                var info = descriptor.StateJson(json.Options);
                var state = DurableObjectState.Read(row.State, info, id.Name, id.Key);
                // The alarm is emptied as it runs: the method sees none, unless it sets the next one (FR-024).
                var context = new DurableObjectContext<TKey, TState>(descriptor, key, state, null, null);
                Result result;
                try {
                    var instance = (IDurableAlarm)descriptor.Create(services, context);
                    result = await instance.OnAlarmAsync(ct).ConfigureAwait(false);
                }
                finally {
                    context.End();
                }

                if (!result.IsSuccess) {
                    await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    afterCommit?.DiscardTo(mark);
                    outcome = DurableObjectTelemetry.Failed;
                    error = result.Error?.Message;
                    return result.Error ?? AppError.Internal("The alarm failed.");
                }

                await SaveAsync(descriptor, id, row, inserted: false, baselineAlarm: null, context, info, ct)
                    .ConfigureAwait(false);
                await job.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
                await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                outcome = DurableObjectTelemetry.Succeeded;
                return null;
            }
            catch (Exception ex) {
                afterCommit?.DiscardTo(mark);
                error = ex.Message;
                throw;
            }
        }
        finally {
            _running = previous;
            DurableObjectTelemetry.EndCall(activity, descriptor.Name, outcome, error);
        }
    }

    private TInterface Handle<TInterface>(object key) where TInterface : class {
        var descriptor = catalog.ForInterface(typeof(TInterface));
        return (TInterface)descriptor.Accept(new HandleFactory(this, key));
    }

    // FR-005: the object belongs to the caller's tenant. Under a store per tenant a call outside a tenant has no store to
    // find it in, as a job's enqueue has none.
    private string TenantOf(DurableObjectDescriptor descriptor) {
        var label = TenantLabel.Read(services);
        if (label is null && services.GetService(typeof(IStoreLoop)) is not null)
            throw new InvalidOperationException(
                $"The durable object '{descriptor.Name}' cannot be called outside a tenant: the host keeps a store per "
                + "tenant, and the object belongs to the tenant of its caller. Call it in a tenant's scope.");

        return label ?? "";
    }

    private void ThrowIfRunning(DurableObjectId id) {
        for (var running = _running; running is not null; running = running.Caller) {
            if (running.Id != id) continue;

            var innermost = _running!.Id;
            throw new InvalidOperationException(
                $"The durable object '{id.Name}' with key '{id.Key}' is called again by '{innermost.Name}' with key "
                + $"'{innermost.Key}', inside a call that '{id.Name}' started. The call would wait for itself: an object "
                + "cannot be called again further down its own call. Pass what the inner object needs as an argument, "
                + "or let the outer object do the work itself.");
        }
    }

    // FR-013: one plain select, no wait, no lock, no transaction of its own.
    private async ValueTask<TResult> ReadAsync<TKey, TState, TArgs, TResult>(Call<TKey, TState, TArgs, TResult> call,
        CancellationToken ct) where TKey : notnull where TState : class {
        var descriptor = call.Descriptor;
        var activity = DurableObjectTelemetry.StartCall(descriptor.Name, call.Method.Name);
        var outcome = DurableObjectTelemetry.Error;
        string? error = null;
        var previous = _running;
        _running = new RunningCall(call.Id, previous);
        try {
            var row = await DurableObjectStore.ReadAsync(session, call.Id,
                    DurableObjectCatalog.AlarmJobName(descriptor.Name), ct)
                .ConfigureAwait(false);
            var info = descriptor.StateJson(json.Options);
            var state = DurableObjectState.Read(row?.State, info, call.Id.Name, call.Id.Key);
            var context = new DurableObjectContext<TKey, TState>(descriptor, call.Key, state, row?.AlarmOnUtc,
                call.Method.Name);
            TResult result;
            try {
                result = await call.Invoke(descriptor.Create(services, context), call.Args, ct).ConfigureAwait(false);
            }
            finally {
                context.End();
            }

            outcome = Outcome(result, out error);
            return result;
        }
        catch (Exception ex) {
            error = ex.Message;
            throw;
        }
        finally {
            _running = previous;
            DurableObjectTelemetry.EndCall(activity, descriptor.Name, outcome, error);
        }
    }

    // Plan, step 2 without an open transaction: wait in memory, then a unit of work at read committed, committed before the
    // answer, run again after a serialization failure or a deadlock as the root of its transaction (ADR-0147).
    private async ValueTask<TResult> InOwnTransactionAsync<TKey, TState, TArgs, TResult>(
        Call<TKey, TState, TArgs, TResult> call, CancellationToken ct) where TKey : notnull where TState : class {
        var descriptor = call.Descriptor;
        var activity = DurableObjectTelemetry.StartCall(descriptor.Name, call.Method.Name);
        var outcome = DurableObjectTelemetry.Error;
        string? error = null;
        var previous = _running;
        _running = new RunningCall(call.Id, previous);
        try {
            var options = Options;
            var waitStarted = DurableObjectTelemetry.StartWait();
            var gateStarted = Stopwatch.GetTimestamp();
            using var hold = await gate.EnterAsync(call.Id.GateKey, options.LockTimeout, ct).ConfigureAwait(false);
            if (hold is null) {
                DurableObjectTelemetry.EndWait(waitStarted, descriptor.Name);
                outcome = DurableObjectTelemetry.Locked;
                return Locked<TResult>(descriptor);
            }

            // The wait in memory counts against the lock timeout (plan, step 2).
            var lockTimeout = options.LockTimeout is { } limit
                ? TimeSpan.FromMilliseconds(Math.Max(1, (limit - Stopwatch.GetElapsedTime(gateStarted)).TotalMilliseconds))
                : (TimeSpan?)null;
            var runs = 1 + Math.Max(0, options.Retries);
            var afterCommit = AfterCommit;
            for (var run = 1;; run++) {
                var mark = afterCommit?.Mark() ?? 0;
                try {
                    await using var scope = await unitOfWork.BeginAsync(
                            new UnitOfWorkOptions { IsolationLevel = IsolationLevel.ReadCommitted, LockTimeout = lockTimeout },
                            ct)
                        .ConfigureAwait(false);
                    var (succeeded, result) = await TurnAsync(call, waitStarted, ct).ConfigureAwait(false);
                    waitStarted = 0;
                    if (succeeded) {
                        await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    else {
                        await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        afterCommit?.DiscardTo(mark);
                    }

                    outcome = Outcome(result, out error);
                    return result;
                }
                catch (Exception ex) when (UnitOfWorkRuns.RunAgain(ex, true, run, runs, Classifiers, ct, out _)) {
                    afterCommit?.DiscardTo(mark);
                    await unitOfWork.ResetAsync(ct).ConfigureAwait(false);
                    var ceiling = options.RetryDelay * (1 << Math.Min(run - 1, 10));
                    if (ceiling > TimeSpan.Zero)
                        await Task.Delay(ceiling * Random.Shared.NextDouble(), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsLocked(ex) && CanAnswerLocked<TResult>()) {
                    afterCommit?.DiscardTo(mark);
                    DurableObjectTelemetry.EndWait(waitStarted, descriptor.Name);
                    outcome = DurableObjectTelemetry.Locked;
                    return Locked<TResult>(descriptor);
                }
                catch {
                    afterCommit?.DiscardTo(mark);
                    throw;
                }
            }
        }
        catch (Exception ex) {
            error = ex.Message;
            throw;
        }
        finally {
            _running = previous;
            DurableObjectTelemetry.EndCall(activity, descriptor.Name, outcome, error);
        }
    }

    // Plan, step 2 inside the caller's transaction: a savepoint, no wait in memory, as the caller already holds locks. The
    // lock timeout is set for the savepoint's statements, since a caller such as [Idempotent] may have none (FR-011).
    private async ValueTask<TResult> InCallerTransactionAsync<TKey, TState, TArgs, TResult>(
        Call<TKey, TState, TArgs, TResult> call, CancellationToken ct) where TKey : notnull where TState : class {
        var descriptor = call.Descriptor;
        var activity = DurableObjectTelemetry.StartCall(descriptor.Name, call.Method.Name);
        var outcome = DurableObjectTelemetry.Error;
        string? error = null;
        var previous = _running;
        _running = new RunningCall(call.Id, previous);
        try {
            var afterCommit = AfterCommit;
            var mark = afterCommit?.Mark() ?? 0;
            var waitStarted = DurableObjectTelemetry.StartWait();
            var scope = await unitOfWork.BeginAsync(new UnitOfWorkOptions { LockTimeout = Options.LockTimeout }, ct)
                .ConfigureAwait(false);
            try {
                var (succeeded, result) = await TurnAsync(call, waitStarted, ct).ConfigureAwait(false);
                waitStarted = 0;
                if (succeeded) {
                    await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else {
                    // The savepoint's rollback lets the object go (FR-010) and undoes its writes; the caller goes on.
                    await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    afterCommit?.DiscardTo(mark);
                }

                outcome = Outcome(result, out error);
                return result;
            }
            catch (Exception ex) when (IsLocked(ex) && CanAnswerLocked<TResult>()) {
                // Disposing the scope below rolls back to the savepoint, which ends the failed statement's abort.
                afterCommit?.DiscardTo(mark);
                DurableObjectTelemetry.EndWait(waitStarted, descriptor.Name);
                outcome = DurableObjectTelemetry.Locked;
                return Locked<TResult>(descriptor);
            }
            catch {
                afterCommit?.DiscardTo(mark);
                throw;
            }
            finally {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) {
            error = ex.Message;
            throw;
        }
        finally {
            _running = previous;
            DurableObjectTelemetry.EndCall(activity, descriptor.Name, outcome, error);
        }
    }

    // Plan, steps 3 to 5 in the open transaction or savepoint: lock and load, call the method on a new instance of the
    // caller's scope, and save on success. On a failure the caller rolls back.
    private async ValueTask<(bool Succeeded, TResult Result)> TurnAsync<TKey, TState, TArgs, TResult>(
        Call<TKey, TState, TArgs, TResult> call, long waitStarted, CancellationToken ct)
        where TKey : notnull where TState : class {
        var descriptor = call.Descriptor;
        var (row, inserted) = await DurableObjectStore.LockAsync(session, call.Id, time.GetUtcNow(), ct)
            .ConfigureAwait(false);
        DurableObjectTelemetry.EndWait(waitStarted, descriptor.Name);
        var alarmLive = row.AlarmOnUtc is not null
                        && await DurableObjectStore.AlarmLiveAsync(session, call.Id,
                                DurableObjectCatalog.AlarmJobName(descriptor.Name), ct)
                            .ConfigureAwait(false);
        var info = descriptor.StateJson(json.Options);
        var state = DurableObjectState.Read(row.State, info, call.Id.Name, call.Id.Key);
        var context = new DurableObjectContext<TKey, TState>(descriptor, call.Key, state,
            alarmLive ? row.AlarmOnUtc : null, null);
        TResult result;
        try {
            // FR-015: a new instance per call, from the caller's scope; the module was entered by the caller of this turn.
            result = await call.Invoke(descriptor.Create(services, context), call.Args, ct).ConfigureAwait(false);
        }
        finally {
            context.End();
        }

        if (ResultInspection.IsFailure(result)) return (false, result);

        await SaveAsync(descriptor, call.Id, row, inserted, row.AlarmOnUtc, context, info, ct)
            .ConfigureAwait(false);
        return (true, result);
    }

    // Plan, step 5: delete the row when the state and the alarm are empty (FR-018); otherwise write it when its text or its
    // alarm changed, with the unknown members of the loaded state (FR-019), and make the alarm's job wait for a set alarm.
    // baselineAlarm: the alarm the row keeps unless the method changed it; an alarm's own run empties it.
    private async Task SaveAsync<TKey, TState>(DurableObjectDescriptor<TKey, TState> descriptor, DurableObjectId id,
        DurableObjectRow row, bool inserted, DateTimeOffset? baselineAlarm,
        DurableObjectContext<TKey, TState> context, JsonTypeInfo<TState> info, CancellationToken ct)
        where TKey : notnull where TState : class {
        var alarm = context.AlarmChanged ? context.FinalAlarm : baselineAlarm;
        // The stored time is kept whatever its job's fate: AlarmAt answers nothing for an alarm whose job failed for good
        // or was cancelled (FR-023), but an operator's retry of that job must still find the time and run it (FR-026).
        // Only Clear() or ClearAlarm() empty the column, and only then does an object without state go.
        if (context.FinalState is null && alarm is null) {
            // The row is locked: the object's, or the one this call inserted.
            await DurableObjectStore.DeleteAsync(session, id, ct).ConfigureAwait(false);
            return;
        }

        var text = context.FinalState is { } state ? DurableObjectState.Write(state, row.State, info, id.Name, id.Key) : null;
        if (inserted || !string.Equals(text, row.State, StringComparison.Ordinal) || alarm != row.AlarmOnUtc)
            await DurableObjectStore.SaveAsync(session, id, text, alarm, time.GetUtcNow(), ct).ConfigureAwait(false);

        if (context.AlarmSet && alarm is { } at)
            await EnsureAlarmAsync(descriptor, id, at, resetAttempts: true, ct).ConfigureAwait(false);
    }

    // Plan, "The alarm": the one job of the object waits for the alarm. A waiting job is moved to the earlier of its time
    // and the alarm's; a set alarm also gives a job that waits for a retry its attempts back (FR-026). Without a waiting
    // job, one is inserted. A job that runs, or that failed for good or was cancelled, is not touched.
    // The update writes only when it changes the job (ADR-0231, point 4): a countdown moved later on every event finds its
    // job waiting early enough and leaves the row as it is. RETURNING then gives no row: a job already waits, so there is
    // nothing to announce and no worker to wake.
    private async Task EnsureAlarmAsync(DurableObjectDescriptor descriptor, DurableObjectId id, DateTimeOffset at,
        bool resetAttempts, CancellationToken ct) {
        var job = catalog.AlarmJob(descriptor);
        var row = SqlJobs.NewRow(job, new DurableAlarmCommand(id.Tenant, id.Key), json.Options, time.GetUtcNow(), at,
            enqueuedBy: null, tenantId: TenantLabel.Read(services));
        await using var store = JobStores.Open(services, session, database, ownStore: false, refuseIn: job);
        var update = resetAttempts ? DurableAlarmStatements.MoveAndReset : DurableAlarmStatements.Move;
        var jobId = await store.Session.QueryValueOrDefaultAsync<Guid?>(
                $"""
                 {store.Tables.Insert(row)}
                 {JobStatements.SingleWaitingConflict}
                 DO UPDATE SET {update}
                 RETURNING id
                 """,
                ct)
            .ConfigureAwait(false);
        if (jobId is not { } changed) return;

        // Inserted, or a waiting job moved earlier or given its attempts back: wake the worker for it.
        SqlJobs.EnqueuedAfterCommit(store.Session, store.Services, store.Key, row.Queue, at);
        if (changed == row.Id) JobChangeFeed.AfterCommit(store.Session, store.Services, JobChange.Of(row, store.Key));
    }

    private bool IsLocked(Exception exception) {
        return exception is not OperationCanceledException
               && UnitOfWorkFailureAnswers.Classify(exception, Classifiers) == ConcurrencyFailureKind.LockNotAvailable;
    }

    // Whether the method's answer can carry concurrency.locked: a Result, as every method of an object answers.
    private static bool CanAnswerLocked<TResult>() {
        return LockedAnswer<TResult>.Exists;
    }

    private static TResult Locked<TResult>(DurableObjectDescriptor descriptor) {
        return LockedAnswer<TResult>.Exists
            ? LockedAnswer<TResult>.Value!
            : throw new InvalidOperationException(
                $"The durable object '{descriptor.Name}' stayed busy longer than the lock timeout, and the method answers "
                + $"'{typeof(TResult).FullName}', which cannot carry concurrency.locked: a method answers a Result.");
    }

    private static string Outcome<TResult>(TResult result, out string? error) {
        if (ResultInspection.TryGetError(result, out var failure)) {
            error = failure.Message;
            return failure.Code == ErrorCodes.ConcurrencyLocked ? DurableObjectTelemetry.Locked : DurableObjectTelemetry.Failed;
        }

        error = null;
        return DurableObjectTelemetry.Succeeded;
    }

    /// <summary>The answer concurrency.locked as a <typeparamref name="TResult"/>, made once per answer type.</summary>
    private static class LockedAnswer<TResult> {
        public static readonly bool Exists = ResultInspection.TryCreateFailure(
            UnitOfWorkFailureAnswers.ErrorFor(ConcurrencyFailureKind.LockNotAvailable), out Value);

        public static readonly TResult? Value;
    }

    /// <summary>One call of a handle, with what each step of the turn needs.</summary>
    private sealed record Call<TKey, TState, TArgs, TResult>(
        DurableObjectDescriptor<TKey, TState> Descriptor,
        DurableObjectMethod Method,
        TKey Key,
        DurableObjectId Id,
        TArgs Args,
        Func<object, TArgs, CancellationToken, ValueTask<TResult>> Invoke)
        where TKey : notnull where TState : class;

    /// <summary>An object whose call runs in this scope, and the call it runs inside.</summary>
    private sealed record RunningCall(DurableObjectId Id, RunningCall? Caller);

    private sealed class HandleFactory(DurableObjectRuntime runtime, object key) : IDurableObjectDescriptorVisitor<object> {
        public object Visit<TKey, TState>(DurableObjectDescriptor<TKey, TState> descriptor)
            where TKey : notnull where TState : class {
            if (!DurableObjectKeys.TryConvert(key, out TKey converted))
                throw new InvalidOperationException(
                    $"The durable object '{descriptor.Name}' has a key of type '{typeof(TKey).Name}', not "
                    + $"'{key.GetType().Name}': call IDurableObjects.Get with a {typeof(TKey).Name}.");

            return descriptor.CreateHandle(runtime, converted);
        }
    }
}

/// <summary>
/// The updates of an alarm's job that waits, when its object's alarm is set or its own run enqueues it again. Each carries
/// the WHERE that keeps it from writing a new row version when it would change nothing (ADR-0231, point 4).
/// </summary>
internal static class DurableAlarmStatements {
    /// <summary>The earlier time of the two, written only when the alarm's is earlier.</summary>
    public static readonly SqlStatement Move = SqlStatement.Verbatim(
        "due_on_utc = excluded.due_on_utc WHERE excluded.due_on_utc < elarion_jobs.due_on_utc");

    /// <summary>
    /// The earlier time of the two, and fresh attempts: a set alarm is a new alarm (FR-026). Written only when the alarm's
    /// time is earlier or the job waits for a retry.
    /// </summary>
    public static readonly SqlStatement MoveAndReset = SqlStatement.Verbatim(
        "due_on_utc = LEAST(elarion_jobs.due_on_utc, excluded.due_on_utc), failures = 0, losses = 0, error = NULL "
        + "WHERE excluded.due_on_utc < elarion_jobs.due_on_utc OR elarion_jobs.failures > 0 OR elarion_jobs.losses > 0 "
        + "OR elarion_jobs.error IS NOT NULL");
}
