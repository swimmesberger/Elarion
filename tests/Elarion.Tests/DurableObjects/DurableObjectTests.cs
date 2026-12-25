using System.Data;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Elarion.Tests.Jobs;
using Elarion.Tests.Operations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.DurableObjects;

/// <summary>
/// The calls of durable objects (spec 0074, FR-005 to FR-018) on PostgreSQL, with objects written by hand in the shape the
/// generator emits: one call at a time across nodes, all or nothing in the caller's transaction or in its own, the lock
/// timeout, the re-entry error, and the reads that wait for nothing. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DurableObjectTests(PostgreSqlJobStoreFixture fixture)
    : DurableObjectTestBase(fixture), IClassFixture<PostgreSqlJobStoreFixture> {
    [Fact]
    public async Task Spec0074_FR007_TwoHostsOnOneDatabase_NeverRunTwoCallsOfOneObjectAtOnce() {
        var host = await ObjectHostAsync();
        var peer = ObjectPeer(host);
        var key = Tag();
        var inside = 0;
        var most = 0;

        async Task CallAsync(JobTestHost node) {
            var result = await OnScopeAsync(node, scope => CounterOf(scope, key).RunAsync(async call => {
                var now = Interlocked.Increment(ref inside);
                InterlockedMax(ref most, now);
                await Task.Delay(5, call.Ct);
                call.Self.State = new CounterState((call.Self.State?.Count ?? 0) + 1);
                Interlocked.Decrement(ref inside);
                return Result.Success();
            }, Ct).AsTask());
            result.IsSuccess.Should().BeTrue(result.IsSuccess ? "" : result.Error!.Message);
        }

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => CallAsync(i % 2 == 0 ? host : peer)));

        most.Should().Be(1, "the calls of one object run one at a time, on any node");
        (await OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask())).Value.Should().Be(40);
    }

    // Spec 0088, scenario "The application sends a handler and it runs": a method of an object sends through the handler
    // sender of the call's scope, calling nothing first, what ApplicationSends sends; the handler that is no operation
    // runs, who may call the operations is not asked, and their resource rule is, against a scope without a user.
    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromADurableObject() {
        var runs = new HandlerRuns();
        var host = await ObjectHostAsync(configure: services =>
            ApplicationSends.AddModule(services, runs, new ApplicationSends.NotesOfEd()));
        string? sent = null;

        var result = await OnScopeAsync(host, scope => CounterOf(scope, Tag()).RunAsync(async call => {
            sent = await ApplicationSends.SendAsync(call.Services, call.Ct);
            return Result.Success();
        }, Ct).AsTask());

        result.IsSuccess.Should().BeTrue(result.IsSuccess ? "" : result.Error!.Message);
        sent.Should().Be(ApplicationSends.WithoutAUser);
        runs.Ran.Should().Equal(ApplicationSends.RanWithoutAUser);
    }

    [Fact]
    public async Task Spec0074_FR007_CallsOfTwoObjects_DoNotWaitForEachOther() {
        var host = await ObjectHostAsync();
        var busy = Tag();
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var holding = OnScopeAsync(host, scope => CounterOf(scope, busy).RunAsync(async _ => {
            held.SetResult();
            await release.Task;
            return Result.Success();
        }, Ct).AsTask());
        await held.Task.WaitAsync(Ct);

        var other = await OnScopeAsync(host, scope => CounterOf(scope, Tag()).AddAsync(1, Ct).AsTask())
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);

        other.Value.Should().Be(1);
        release.SetResult();
        (await holding).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0074_FR016_FR018_AKeyNobodyUsed_IsEmpty_AndNothingHadToCreateIt() {
        var host = await ObjectHostAsync();
        var key = Tag();
        CounterState? seen = new(-1);

        var result = await OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(call => {
            seen = call.Self.State;
            return ValueTask.FromResult(Result.Success());
        }, Ct).AsTask());

        result.IsSuccess.Should().BeTrue();
        seen.Should().BeNull("an object nobody saved has an empty state");
        (await RowsAsync(host, Counter.Name, key)).Should().Be(0, "a call that leaves state and alarm empty leaves nothing");
        (await OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask())).Value.Should().Be(0);
    }

    [Fact]
    public async Task Spec0074_FR018_AnObjectThatClearsItself_LeavesNothing_AndALaterCallFindsItEmpty() {
        var host = await ObjectHostAsync();
        var key = Tag();
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(3, Ct).AsTask());
        (await RowsAsync(host, Counter.Name, key)).Should().Be(1);

        await OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(call => {
            call.Self.Clear();
            return ValueTask.FromResult(Result.Success());
        }, Ct).AsTask());

        (await RowsAsync(host, Counter.Name, key)).Should().Be(0);
        (await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask())).Value.Should().Be(1);
    }

    [Fact]
    public async Task Spec0074_FR008_FR009_ACallOutsideATransaction_CommitsBeforeItAnswers() {
        var host = await ObjectHostAsync();
        var key = Tag();

        var result = await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(2, Ct).AsTask());

        result.Value.Should().Be(2);
        (await StateTextAsync(host, Counter.Name, key)).Should().Contain("\"count\":2",
            "another connection sees the change once the caller has its answer");
    }

    [Fact]
    public async Task Spec0074_FR009_ASuccess_SavesStateAlarmAndJob_AnErrorOrAThrowUndoesAllThree() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        var tag = Tag();

        Func<PairingCall, ValueTask<Result>> Change(Func<Result> answer) => async call => {
            call.Self.State = new Pending("1234", Start.AddMinutes(10), 0);
            call.Self.SetAlarm(Start.AddMinutes(10));
            await call.Services.GetService<IJobs>()!.EnqueueAsync(new PlainJob(tag), call.Ct);
            return answer();
        };

        var failed = await OnScopeAsync(host, scope => PairingOf(scope, key)
            .RunAsync(Change(static () => AppError.BusinessRule("No.")), Ct).AsTask());
        var thrown = () => OnScopeAsync(host, scope => PairingOf(scope, key)
            .RunAsync(Change(static () => throw new InvalidOperationException("Broken.")), Ct).AsTask());

        failed.IsSuccess.Should().BeFalse();
        await thrown.Should().ThrowAsync<InvalidOperationException>().WithMessage("Broken.");
        (await RowsAsync(host, Pairing.Name, key.ToString())).Should().Be(0);
        (await AlarmMessagesAsync(host, Pairing.Name)).Should().Be(0);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE command LIKE {"%" + tag + "%"}")).Should().Be(0);

        var succeeded = await OnScopeAsync(host, scope => PairingOf(scope, key)
            .RunAsync(Change(static () => Result.Success()), Ct).AsTask());

        succeeded.IsSuccess.Should().BeTrue();
        (await RowsAsync(host, Pairing.Name, key.ToString())).Should().Be(1);
        (await AlarmMessagesAsync(host, Pairing.Name)).Should().Be(1);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE command LIKE {"%" + tag + "%"}")).Should().Be(1);
        (await OnScopeAsync(host, scope => PairingOf(scope, key).AlarmAtAsync(Ct).AsTask())).Value
            .Should().Be(Start.AddMinutes(10));
    }

    [Fact]
    public async Task Spec0074_FR009_FR010_AFailedCallWhoseCallerGoesOn_IsUndone_LetsTheObjectGo_AndDiscardsItsAfterCommitWork() {
        var host = await ObjectHostAsync();
        var key = Tag();
        var callerTag = Tag();
        var objectTag = Tag();
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask());

        await using var scope = host.CreateScope();
        var work = scope.Get<AfterCommitWork>();
        var previous = work.Open(out var frame);
        try {
            await using var transaction = await scope.UnitOfWork.BeginAsync(default, Ct);
            await scope.WriteBusinessRowAsync(callerTag, Ct);
            var failed = await CounterOf(scope, key).RunAsync(async call => {
                call.Self.State = new CounterState(100);
                await call.Services.GetRequiredService<StoreScopeWriter>().WriteAsync(objectTag, call.Ct);
                work.Enqueue(static _ => ValueTask.CompletedTask);
                return AppError.BusinessRule("The object said no.");
            }, Ct);

            failed.IsSuccess.Should().BeFalse();
            frame.Count.Should().Be(0, "the failed call's after-commit work is discarded");
            (await RowIsFreeAsync(host, key)).Should().BeTrue("a failed call lets the object go at once (FR-010)");

            var added = await CounterOf(scope, key).AddAsync(5, Ct);
            added.Value.Should().Be(6, "the caller goes on with the object as it was before the failed call");
            await transaction.CommitAsync(Ct);
        }
        finally {
            work.Restore(previous);
        }

        (await host.CountBusinessRowsAsync(callerTag)).Should().Be(1);
        (await host.CountBusinessRowsAsync(objectTag)).Should().Be(0, "the failed call's writes are undone");
        (await OnScopeAsync(host, s => CounterOf(s, key).CountAsync(Ct).AsTask())).Value.Should().Be(6);
    }

    [Fact]
    public async Task Spec0074_FR010_ASuccessKeepsTheObjectLocked_UntilTheCallersTransactionEnds() {
        var host = await ObjectHostAsync();
        var key = Tag();
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask());

        await using var scope = host.CreateScope();
        await using (var transaction = await scope.UnitOfWork.BeginAsync(default, Ct)) {
            (await CounterOf(scope, key).AddAsync(1, Ct)).Value.Should().Be(2);
            (await RowIsFreeAsync(host, key)).Should().BeFalse("the object stays locked until the caller's transaction ends");
            await transaction.RollbackAsync(Ct);
        }

        (await RowIsFreeAsync(host, key)).Should().BeTrue();
        (await OnScopeAsync(host, s => CounterOf(s, key).CountAsync(Ct).AsTask())).Value
            .Should().Be(1, "a command that fails after the call leaves the object as it was");
    }

    [Fact]
    public async Task Spec0074_FR009_ACommandThatCallsTwoObjects_ChangesBothOrNeither() {
        var host = await ObjectHostAsync();
        var a = Tag();
        var b = Tag();

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(default, Ct);
            await CounterOf(scope, a).AddAsync(1, Ct);
            await CounterOf(scope, b).AddAsync(1, Ct);
            await transaction.RollbackAsync(Ct);
        }

        (await RowsAsync(host, Counter.Name, a) + await RowsAsync(host, Counter.Name, b)).Should().Be(0);

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(default, Ct);
            await CounterOf(scope, a).AddAsync(1, Ct);
            await CounterOf(scope, b).AddAsync(1, Ct);
            await transaction.CommitAsync(Ct);
        }

        (await RowsAsync(host, Counter.Name, a) + await RowsAsync(host, Counter.Name, b)).Should().Be(2);
    }

    [Fact]
    public async Task Spec0074_FR014_AnObjectMayCallAnother_ButACallBackToItThrows_NamingBoth() {
        var host = await ObjectHostAsync();
        var a = Tag();
        var b = Tag();

        var nested = await OnScopeAsync(host, scope => CounterOf(scope, a).RunAsync(async call => {
            var inner = await CounterOf(scope, b).AddAsync(1, call.Ct);
            call.Self.State = new CounterState(inner.Value + 10);
            return Result.Success();
        }, Ct).AsTask());
        var reentry = () => OnScopeAsync(host, scope => CounterOf(scope, a).RunAsync(async call => {
            await CounterOf(scope, b).RunAsync(async _ => {
                await CounterOf(scope, a).AddAsync(1, call.Ct);
                return Result.Success();
            }, call.Ct);
            return Result.Success();
        }, Ct).AsTask());

        nested.IsSuccess.Should().BeTrue();
        (await OnScopeAsync(host, scope => CounterOf(scope, a).CountAsync(Ct).AsTask())).Value.Should().Be(11);
        (await reentry.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*'{Counter.Name}' with key '{a}'*'{Counter.Name}' with key '{b}'*");
        (await OnScopeAsync(host, scope => CounterOf(scope, b).CountAsync(Ct).AsTask())).Value
            .Should().Be(1, "the call that threw changed nothing");
    }

    [Fact]
    public async Task Spec0088_FR026_ACallBackToTheSameObjectInTheScopeOfTheCall_IsRefusedAtOnce_NamingBothObjects() {
        // A lock timeout far longer than the test's wait: the refusal does not wait for the object.
        var host = await ObjectHostAsync(TimeSpan.FromMinutes(1));
        var key = Tag();

        var reentry = () => OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(async call => {
            await CounterOf(scope, key).AddAsync(1, call.Ct);
            return Result.Success();
        }, Ct).AsTask()).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        (await reentry.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"The durable object '{Counter.Name}' with key '{key}' is called again by '{Counter.Name}' with "
                         + $"key '{key}', inside a call that '{Counter.Name}' started.*");
        (await RowsAsync(host, Counter.Name, key)).Should().Be(0, "the call that threw changed nothing");
    }

    [Fact]
    public async Task Spec0088_FR027_ACallBackToTheSameObjectThroughAScopeOfItsOwn_AnswersLocked_NoLaterThanTheLockTimeout() {
        var lockTimeout = TimeSpan.FromMilliseconds(300);
        var host = await ObjectHostAsync(lockTimeout);
        var key = Tag();
        var inner = default(Result<int>);
        var waited = TimeSpan.Zero;

        var outer = await OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(async call => {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            inner = await OnScopeAsync(host, own => CounterOf(own, key).AddAsync(1, call.Ct).AsTask());
            waited = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            call.Self.State = new CounterState(7);
            return Result.Success();
        }, Ct).AsTask());

        outer.IsSuccess.Should().BeTrue();
        inner.IsSuccess.Should().BeFalse();
        inner.Error!.Code.Should().Be(ErrorCodes.ConcurrencyLocked);
        waited.Should().BeGreaterThanOrEqualTo(lockTimeout - TimeSpan.FromMilliseconds(50))
            .And.BeLessThan(TimeSpan.FromSeconds(5), "the wait ends with the lock timeout");
        (await OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask())).Value.Should().Be(7);
    }

    [Fact]
    public async Task Spec0088_FR033_WorkAMethodStartedAndDidNotWaitFor_CallsTheObjectThroughAScopeOfItsOwn_AsAnyCaller() {
        // On the execution flow the work inherited the chain of the method that started it, and every later call it made
        // to the object was refused at once. The chain is the scope's now, and ends with the call.
        var host = await ObjectHostAsync(TimeSpan.FromSeconds(5));
        var key = Tag();
        var release = new TaskCompletionSource();
        Task<Result<int>>? work = null;

        var started = await OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(call => {
            work = Task.Run(async () => {
                await release.Task;
                return await OnScopeAsync(host, own => CounterOf(own, key).AddAsync(1, Ct).AsTask());
            }, Ct);
            call.Self.State = new CounterState(10);
            return ValueTask.FromResult(Result.Success());
        }, Ct).AsTask());
        release.SetResult();
        var later = await work!.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        started.IsSuccess.Should().BeTrue();
        later.Value.Should().Be(11);
    }

    [Fact]
    public async Task Spec0074_FR011_ACallThatWaitsLongerThanTheLockTimeout_AnswersLocked_OnTheSameNodeAndOnAnother() {
        var lockTimeout = TimeSpan.FromMilliseconds(300);
        var host = await ObjectHostAsync(lockTimeout);
        var peer = ObjectPeer(host, lockTimeout);
        var key = Tag();
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var holding = OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(async _ => {
            held.SetResult();
            await release.Task;
            return Result.Success();
        }, Ct).AsTask());
        await held.Task.WaitAsync(Ct);

        var sameNode = await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask())
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var otherNode = await OnScopeAsync(peer, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask())
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);

        sameNode.Error!.Code.Should().Be(ErrorCodes.ConcurrencyLocked, "the wait in memory counts against the lock timeout");
        otherNode.Error!.Code.Should().Be(ErrorCodes.ConcurrencyLocked, "the wait for the row is bounded by the lock timeout");
        release.SetResult();
        (await holding).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0074_FR011_ACallInATransactionWithoutALockTimeout_AsAnIdempotentCommandHasOne_AnswersLocked() {
        var lockTimeout = TimeSpan.FromMilliseconds(300);
        var host = await ObjectHostAsync(lockTimeout);
        var key = Tag();
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask());
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var holding = OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(async _ => {
            held.SetResult();
            await release.Task;
            return Result.Success();
        }, Ct).AsTask());
        await held.Task.WaitAsync(Ct);

        await using var scope = host.CreateScope();
        await using var transaction = await scope.UnitOfWork.BeginAsync(default, Ct);
        // An [Idempotent] command's transaction has no limit of its own after its claim (ADR-0156).
        await scope.Session.ExecuteAsync($"SET LOCAL lock_timeout = 0", Ct);
        var answer = await CounterOf(scope, key).AddAsync(1, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        answer.Error!.Code.Should().Be(ErrorCodes.ConcurrencyLocked);
        (await scope.CurrentLockTimeoutAsync(Ct)).Should().Be("0", "the caller's own setting is back after the call");
        (await scope.Session.QueryValueAsync<int>($"SELECT 1", Ct)).Should().Be(1, "the caller's transaction goes on");
        await transaction.CommitAsync(Ct);
        release.SetResult();
        (await holding).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0074_FR017_ACallerUnderRepeatableRead_DoesNotOverwriteAChangeUnnoticed() {
        var host = await ObjectHostAsync();
        var key = Tag();
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask());

        await using var scope = host.CreateScope();
        await using var transaction = await scope.UnitOfWork.BeginAsync(
            new UnitOfWorkOptions { IsolationLevel = IsolationLevel.RepeatableRead }, Ct);
        // The snapshot is taken by the first statement.
        await scope.Session.QueryValueAsync<int>($"SELECT 1", Ct);
        await OnScopeAsync(host, other => CounterOf(other, key).AddAsync(10, Ct).AsTask());

        var act = () => CounterOf(scope, key).AddAsync(1, Ct).AsTask();

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure,
            "the owner of the caller's transaction runs it again or answers a conflict (ADR-0147)");
        await transaction.RollbackAsync(Ct);
        (await OnScopeAsync(host, other => CounterOf(other, key).CountAsync(Ct).AsTask())).Value.Should().Be(11);
    }

    [Fact]
    public async Task Spec0074_FR017_ARowDeletedWhileAnotherCallWaits_IsCreatedAgainForThatCall() {
        var host = await ObjectHostAsync();
        var peer = ObjectPeer(host);
        var key = Tag();
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(5, Ct).AsTask());
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var clearing = OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(async call => {
            call.Self.Clear();
            held.SetResult();
            await release.Task;
            return Result.Success();
        }, Ct).AsTask());
        await held.Task.WaitAsync(Ct);

        var waiting = OnScopeAsync(peer, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask());
        await Task.Delay(200, Ct);
        release.SetResult();

        (await clearing).IsSuccess.Should().BeTrue();
        (await waiting).Value.Should().Be(1, "the waiting call finds the object empty once the clearing call committed");
        (await RowsAsync(host, Counter.Name, key)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0074_FR017_TwoCommandsThatCallTwoObjectsInOppositeOrder_EndWithOneOfThemAnsweredByTheDatabase() {
        var host = await ObjectHostAsync();
        var a = Tag();
        var b = Tag();
        var bothHoldOne = new Barrier(2);

        async Task<Exception?> CommandAsync(string first, string second) {
            await using var scope = host.CreateScope();
            await using var transaction = await scope.UnitOfWork.BeginAsync(default, Ct);
            try {
                await CounterOf(scope, first).AddAsync(1, Ct);
                await Task.Run(() => bothHoldOne.SignalAndWait(TimeSpan.FromSeconds(10)), Ct);
                await CounterOf(scope, second).AddAsync(1, Ct);
                await transaction.CommitAsync(Ct);
                return null;
            }
            catch (PostgresException ex) {
                return ex;
            }
        }

        var outcomes = await Task.WhenAll(CommandAsync(a, b), CommandAsync(b, a));

        outcomes.Count(static outcome => outcome is null).Should().BeGreaterThanOrEqualTo(1);
        outcomes.OfType<PostgresException>().Should().OnlyContain(static ex =>
            ex.SqlState == PostgresErrorCodes.DeadlockDetected || ex.SqlState == PostgresErrorCodes.LockNotAvailable);
    }

    [Fact]
    public async Task Spec0074_FR013_AReadsOnlyCall_DoesNotWait_AndSeesTheLastCommittedState() {
        var host = await ObjectHostAsync();
        var key = Tag();
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask());
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var changing = OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(async call => {
            call.Self.State = new CounterState(99);
            held.SetResult();
            await release.Task;
            return Result.Success();
        }, Ct).AsTask());
        await held.Task.WaitAsync(Ct);
        await Task.Delay(100, Ct);

        var during = await OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask())
            .WaitAsync(TimeSpan.FromSeconds(5), Ct);

        during.Value.Should().Be(1, "a page that shows the object does not wait and shows the last committed state");
        release.SetResult();
        (await changing).IsSuccess.Should().BeTrue();
        (await OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask())).Value.Should().Be(99);
    }

    [Fact]
    public async Task Spec0074_FR013_AReadsOnlyCallInTheCallersTransaction_SeesWhatThatTransactionSaved() {
        var host = await ObjectHostAsync();
        var key = Tag();

        await using var scope = host.CreateScope();
        await using var transaction = await scope.UnitOfWork.BeginAsync(default, Ct);
        await CounterOf(scope, key).AddAsync(3, Ct);

        (await CounterOf(scope, key).CountAsync(Ct)).Value.Should().Be(3);
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task Spec0074_FR013_AReadsOnlyMethodThatChangesTheStateOrTheAlarm_Throws() {
        var host = await ObjectHostAsync();
        var key = Tag();

        var act = () => OnScopeAsync(host, scope => CounterOf(scope, key).PeekAsync(call => {
            call.Self.State = new CounterState(1);
            return ValueTask.FromResult(Result.Success());
        }, Ct).AsTask());

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'PeekAsync'*[ReadsOnly]*");
        (await RowsAsync(host, Counter.Name, key)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0074_FR015_EachCall_GetsANewInstance_FromTheCallersScope() {
        var host = await ObjectHostAsync();
        var key = Tag();
        var seen = new List<(Guid Instance, Guid Scope)>();

        await using var scope = host.CreateScope();
        for (var i = 0; i < 2; i++)
            await CounterOf(scope, key).RunAsync(call => {
                seen.Add((call.InstanceId, call.Services.GetRequiredService<ScopeMarker>().Id));
                return ValueTask.FromResult(Result.Success());
            }, Ct);

        seen.Select(static s => s.Instance).Should().OnlyHaveUniqueItems("a field keeps nothing between calls");
        seen.Select(static s => s.Scope).Should().AllBeEquivalentTo(scope.Get<ScopeMarker>().Id);
    }

    [Fact]
    public async Task Spec0074_FR005_EqualKeysInTwoTenants_AreTwoObjects() {
        var host = await ObjectHostAsync(tenants: true);
        var key = Tag();

        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask(), tenant: "acme");
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(5, Ct).AsTask(), tenant: "globex");

        (await OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask(), tenant: "acme")).Value.Should().Be(1);
        (await OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask(), tenant: "globex")).Value.Should().Be(5);
        (await RowsAsync(host, Counter.Name, key, "acme")).Should().Be(1);
        (await RowsAsync(host, Counter.Name, key, "globex")).Should().Be(1);
    }

    // Whether another connection can lock the object's row without waiting.
    private static async Task<bool> RowIsFreeAsync(JobTestHost host, string key) {
        await using var scope = host.CreateScope();
        await using var transaction = await scope.UnitOfWork.BeginAsync(default, Ct);
        try {
            await scope.Session.QueryValueAsync<int>(
                $"SELECT count(*)::int FROM (SELECT 1 FROM elarion_durable_objects WHERE name = {Counter.Name} AND key = {key} FOR UPDATE NOWAIT) AS locked",
                Ct);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) {
            return false;
        }
    }

    private static void InterlockedMax(ref int target, int value) {
        int current;
        while ((current = Volatile.Read(ref target)) < value)
            if (Interlocked.CompareExchange(ref target, value, current) == current) return;
    }
}

/// <summary>Writes a business row on the scope's session, in its transaction.</summary>
public sealed class StoreScopeWriter(ISqlSession session) {
    public Task<int> WriteAsync(string tag, CancellationToken ct) {
        var id = Guid.NewGuid().ToString("N");
        return session.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({id}, {tag})", ct);
    }
}
