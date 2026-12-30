using System.Data.Common;
using System.Transactions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>
/// The worker of a host that is one node rests (ADR-0322): it asks the database when something is due and when it is told, and
/// nothing is lost by that. The longest rest is ten minutes here, so a message that starts was not found by chance.
/// </summary>
[Trait("Category", "Integration")]
public sealed class QueueRestTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private const string Single = "tests.single";
    private const string Keyed = "tests.keyed";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void OneNode(IServiceCollection services) {
        services.AddElarionNodeHints(static options => options.SeveralNodes = false);
    }

    private static QueueWorker WorkerOf(StoreTestHost host) {
        return host.Services.GetRequiredService<QueueWorker>();
    }

    private static QueuesOptions OptionsOf(StoreTestHost host) {
        return host.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue;
    }

    private async Task<QueueTestHost> RestingAsync(Action<QueuesOptions>? configure = null, Action<IServiceCollection>? services = null) {
        var test = await fixture.StartAsync(configure: options => {
            options.LongestRest = TimeSpan.FromMinutes(10);
            configure?.Invoke(options);
        }, services: collection => {
            OneNode(collection);
            services?.Invoke(collection);
        });
        await RestsAsync(test);
        return test;
    }

    // It rests, and has nothing left to look for.
    private static async Task RestsAsync(QueueTestHost test) {
        var worker = WorkerOf(test.Host);
        await test.WaitAsync(async () => {
            if (!worker.Rests) return false;

            var polls = worker.Polls;
            await TurnsAsync(test, 3);
            return worker.Rests && worker.Polls == polls;
        });
    }

    private static async Task TurnsAsync(QueueTestHost test, int count) {
        var turns = WorkerOf(test.Host).Turns;
        await test.WaitAsync(() => Task.FromResult(WorkerOf(test.Host).Turns >= turns + count));
    }

    private static Task RanAsync(QueueTestHost test, string tag, int times = 1) {
        return test.WaitAsync(() => Task.FromResult(test.Numbers(tag).Count() >= times));
    }

    // ---- What it asks -----------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIdleWorker_AsksOnceATurnWithSeveralNodes_AndNothingOnTheOnlyOne(bool severalNodes) {
        await using var test = severalNodes ? await fixture.StartAsync() : await RestingAsync();
        // What has a rhythm of its own is not counted: it goes by the clock and not by the turns.
        var log = new LookLog(test.Host.Services.GetRequiredService<ISqlOwnStoreDatabase>().GetDataSource().ConnectionString);
        var turns = WorkerOf(test.Host).Turns;
        using (SqlCommandListeners.Add(log)) await TurnsAsync(test, 40);

        turns = WorkerOf(test.Host).Turns - turns;
        if (severalNodes) Assert.InRange(log.Looks, turns - 2, turns + 2);
        else Assert.Equal(0, log.Looks);
    }

    private sealed class LookLog(string connectionString) : ISqlCommandListener {
        private int _looks;

        public int Looks => Volatile.Read(ref _looks);

        public void OnCommand(DbCommand command) {
            if (command.Connection?.ConnectionString == connectionString && command.CommandText.Contains("next_on_utc", StringComparison.Ordinal)
                                                                         && command.CommandText.Contains("suspect", StringComparison.Ordinal))
                Interlocked.Increment(ref _looks);
        }
    }

    // ---- What starts ------------------------------------------------------------------------------

    [Fact]
    public async Task AMessageOfTheSameProcess_StartsWithoutWaitingForATurn() {
        await using var test = await RestingAsync();
        // Its next turn would be in ten minutes, so only the signal of the commit can start it.
        // It is told once: a worker that is in a turn while the interval changes would take its next one in ten minutes.
        var turns = WorkerOf(test.Host).Turns;
        OptionsOf(test.Host).PollingInterval = TimeSpan.FromMinutes(10);
        test.Host.Services.GetRequiredService<QueueWakeUp>().Signal("");
        await test.WaitAsync(() => Task.FromResult(WorkerOf(test.Host).Turns > turns));

        for (var number = 1; number <= 3; number++) {
            await test.SendAsync(new SingleMessage("now", number));
            await RanAsync(test, "now", number);
        }

        await test.EmptyAsync();
    }

    [Fact]
    public async Task AMessageThatIsDueLater_StartsThen_AndTheEarliestFirst() {
        await using var test = await RestingAsync();
        var due = DateTimeOffset.UtcNow.AddSeconds(3);
        await test.SendAsync(new SingleMessage("later", 1), due);
        await RestsAsync(test);
        // Told later and due earlier.
        await test.SendAsync(new SingleMessage("sooner", 1), due.AddSeconds(-1.5));

        await RanAsync(test, "sooner");
        Assert.Empty(test.Numbers("later"));
        await RanAsync(test, "later");
        Assert.True(DateTimeOffset.UtcNow >= due);
    }

    [Fact]
    public async Task AMessageThatWasDueLaterBeforeTheWorkerCame_StartsThen() {
        await using var test = await fixture.StartAsync(start: false, configure: static options => options.LongestRest = TimeSpan.FromMinutes(10), services: OneNode);
        await test.SendAsync(new SingleMessage("known", 1), DateTimeOffset.UtcNow.AddSeconds(5));
        await test.StartWorkerAsync();
        await RestsAsync(test);
        Assert.Empty(test.Numbers("known"));

        await RanAsync(test, "known");
    }

    [Fact]
    public async Task AFailedMessage_IsTriedAgainWhenItsTimeComes() {
        await using var test = await RestingAsync(static options => options.RetryDelay = static _ => TimeSpan.FromMilliseconds(700));
        test.Script.Behavior = static call => Task.FromResult(call.Attempt < 3 ? Result.Failure(AppError.Internal("Not yet.")) : Result.Success());
        await test.SendAsync(new SingleMessage("again", 1));

        await RanAsync(test, "again", 3);
        await test.EmptyAsync();
        Assert.Equal([1, 2, 3], test.Script.Calls.Select(static call => call.Attempt));
    }

    [Fact]
    public async Task Spec0161_FR016_AMessageThisBuildCannotRead_IsReadAgainWhenItsTimeComes() {
        var reads = 0;
        await using var test = await RestingAsync(services: collection => TwoBuilds.CannotRead<SingleMessage>(collection,
            _ => Interlocked.Increment(ref reads) == 1));
        await test.SendAsync(new SingleMessage("unread", 1));

        await RanAsync(test, "unread");
        await test.EmptyAsync();
        Assert.Equal(2, reads);
        Assert.Equal([1], test.Script.Calls.Select(static call => call.Attempt));
    }

    [Fact]
    public async Task APausedQueue_GoesOnWhenItIsResumed() {
        await using var test = await RestingAsync();
        await ControlAsync(test, static control => control.PauseAsync(Single, ct: Ct));
        await test.SendAsync(new SingleMessage("paused", 1));
        await RestsAsync(test);
        Assert.Empty(test.Numbers("paused"));

        await ControlAsync(test, static async control => Assert.True(await control.ResumeAsync(Single, Ct)));
        await RanAsync(test, "paused");
    }

    [Fact]
    public async Task AHeldQueue_GoesOnWhenItsTimeIsOver() {
        await using var test = await RestingAsync();
        await ControlAsync(test, static control => control.HoldAsync(Single, DateTimeOffset.UtcNow.AddSeconds(3), "The other system is away.", Ct));
        await test.SendAsync(new SingleMessage("held", 1));
        await RestsAsync(test);
        Assert.Empty(test.Numbers("held"));

        await RanAsync(test, "held");
    }

    [Fact]
    public async Task AHeldKey_GoesOnWhenItsTimeIsOver_AndTheEarliestHoldFirst() {
        await using var test = await RestingAsync();
        var (soon, late) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var over = DateTimeOffset.UtcNow.AddSeconds(3);
        await ControlAsync(test, control => control.HoldKeyAsync(Keyed, late, over.AddSeconds(2), ct: Ct));
        await ControlAsync(test, control => control.HoldKeyAsync(Keyed, soon, over, ct: Ct));
        await test.SendAsync(new KeyedMessage("late", 1, late));
        await test.SendAsync(new KeyedMessage("soon", 1, soon));
        await RestsAsync(test);
        Assert.Empty(test.Numbers("soon"));

        await RanAsync(test, "soon");
        Assert.True(DateTimeOffset.UtcNow >= over);
        Assert.Empty(test.Numbers("late"));
        await RanAsync(test, "late");
    }

    [Fact]
    public async Task AHeldKey_GoesOnWhenItIsResumed_AndOneThatIsOverWasNotHeld() {
        await using var test = await RestingAsync();
        var key = Guid.CreateVersion7();
        await ControlAsync(test, control => control.HoldKeyAsync(Keyed, key, DateTimeOffset.UtcNow.AddHours(1), ct: Ct));
        await test.SendAsync(new KeyedMessage("resumed", 1, key));
        await RestsAsync(test);
        Assert.Empty(test.Numbers("resumed"));

        await ControlAsync(test, async control => Assert.True(await control.ResumeKeyAsync(Keyed, key, Ct)));
        await RanAsync(test, "resumed");

        // The row stays for minutes on a worker that rests.
        await ControlAsync(test, control => control.HoldKeyAsync(Keyed, key, DateTimeOffset.UtcNow.AddMilliseconds(-1), ct: Ct));
        await ControlAsync(test, async control => Assert.False(await control.ResumeKeyAsync(Keyed, key, Ct)));
    }

    [Fact]
    public async Task AMessageOfARole_StartsWhenTheNodeGetsTheRole() {
        var lease = new MutableRoleLease { Role = "gateway" };
        await using var test = await RestingAsync(services: services => services.AddSingleton<IRoleLeaseRegistry>(new FakeRoleLeaseRegistry(lease)));
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("role", 1), new EnqueueOptions { Role = "gateway" }, Ct);
        await RestsAsync(test);
        Assert.Empty(test.Numbers("role"));

        lease.IsHeld = true;
        await RanAsync(test, "role");
    }

    [Fact]
    public async Task AMessageNobodyToldOf_IsFoundAfterTheLongestRest() {
        await using var test = await RestingAsync();
        // Another process without a worker, which nobody configured for: nothing of it is registered, and nothing here is told.
        await using (var other = new QueueTestHost(fixture.CreatePeer(test.Host, OneNode))) await other.SendAsync(new SingleMessage("untold", 1));
        await TurnsAsync(test, 5);
        Assert.Empty(test.Numbers("untold"));

        OptionsOf(test.Host).LongestRest = TimeSpan.FromMilliseconds(500);
        await RanAsync(test, "untold");
    }

    // Sent alone, as the second of two that were sent at once, and taken by a program that asked for less time later. The search
    // comes every ten seconds, so they wait together.
    [Fact]
    public async Task WhatIsOver_EndsThen() {
        await Task.WhenAll(EndsAsync([1]), EndsAsync([600, 1]), IsTakenBackAsync());

        async Task EndsAsync(int[] seconds) {
            await using var test = await RestingAsync();
            await ControlAsync(test, static control => control.PauseAsync(Single, ct: Ct));
            // The first round of the upkeep looks in any case, and is this one.
            await WorkerOf(test.Host).EndOverAsync();
            var now = DateTimeOffset.UtcNow;
            var messages = seconds.Select((after, number) => new StoredMessage {
                Id = Guid.CreateVersion7(), Name = Single, Body = $$"""{"Tag":"over","Number":{{number}}}""", ExpiresAt = now.AddSeconds(after)
            }).ToArray();
            await using (var scope = test.Host.CreateScope()) {
                var store = scope.Get<IQueueStore>();
                if (messages is [var alone]) await store.EnqueueAsync(alone, Ct);
                else await store.EnqueueManyAsync(messages, Ct);
            }

            await test.WaitAsync(async () => await test.CountAsync("waiting") == messages.Length - 1);
            Assert.Empty(test.Numbers("over"));
        }

        async Task IsTakenBackAsync() {
            await using var test = await RestingAsync();
            await using var scope = test.Host.CreateScope();
            await scope.Get<IQueue<ScanMessage>>().EnqueueAsync(new ScanMessage(1, 1), ct: Ct);
            var scans = scope.Get<IOutsideConsumer<ScanMessage>>();
            var taken = Assert.Single(await scans.TakeAsync("a", new TakeOptions { For = TimeSpan.FromMinutes(10) }, Ct));
            await WorkerOf(test.Host).EndOverAsync();
            Assert.True((await scans.ExtendAsync(taken.Id, "a", TimeSpan.FromSeconds(1), Ct)).IsSuccess);

            await test.WaitAsync(async () => await test.CountAsync("waiting") == 1);
        }
    }

    private static async Task ControlAsync(QueueTestHost test, Func<IQueueControl, ValueTask> act) {
        await using var scope = test.Host.CreateScope();
        await act(scope.Get<IQueueControl>());
    }

    // It renews less often while it rests, and must not judge the lease it has by a setting that changed since.
    [Fact]
    public async Task ALeaseThatIsMadeLonger_IsRenewedBeforeTheOldOneEnds() {
        await using var test = await RestingAsync(static options => options.LeaseDuration = TimeSpan.FromSeconds(2));
        var before = test.WorkerIds;
        OptionsOf(test.Host).LeaseDuration = TimeSpan.FromMinutes(10);
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        await test.SendAsync(new SingleMessage("longer", 1));
        await RanAsync(test, "longer");
        await test.EmptyAsync();
        Assert.Equal(before, test.WorkerIds);
    }

    // ---- Commits ----------------------------------------------------------------------------------

    [Fact]
    public async Task ACommitThatFails_MakesTheWorkerLook_BecauseItMayHaveReachedTheDatabase() {
        await using var test = await RestingAsync();
        await using (var scope = test.Host.CreateScope())
            await scope.Session.ExecuteAsync(SqlStatement.Verbatim("CREATE TABLE late_checks (id int UNIQUE DEFERRABLE INITIALLY DEFERRED)"), Ct);
        var polls = WorkerOf(test.Host).Polls;
        await using (var scope = test.Host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("unknown", 1), ct: Ct);
            await scope.Session.ExecuteAsync($"INSERT INTO late_checks VALUES (1), (1)", Ct);
            await Assert.ThrowsAnyAsync<Exception>(async () => await unit.CommitAsync(Ct));
        }

        await test.WaitAsync(() => Task.FromResult(WorkerOf(test.Host).Polls > polls));
        await RestsAsync(test);
        // A rollback tells nobody of anything.
        polls = WorkerOf(test.Host).Polls;
        await using (var scope = test.Host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("undone", 1), ct: Ct);
            await unit.RollbackAsync(Ct);
        }

        await TurnsAsync(test, 5);
        Assert.Equal(polls, WorkerOf(test.Host).Polls);
        Assert.Empty(test.Script.Calls);
    }

    [Fact]
    public async Task AMessageOfATransactionScope_StartsWhenThatCompletes() {
        await using var test = await RestingAsync();
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) {
            await test.SendAsync(new SingleMessage("ambient", 1));
            // The worker was told at once and found nothing.
            await TurnsAsync(test, 5);
            Assert.Empty(test.Numbers("ambient"));
            ambient.Complete();
        }

        await RanAsync(test, "ambient");
    }

    // ---- Other processes --------------------------------------------------------------------------

    [Fact]
    public async Task ACrashWithAMessageRunning_LosesNothing_AndTheNextProcessRestsOnceItIsAlone() {
        await using var test = await RestingAsync(static options => options.LeaseDuration = TimeSpan.FromSeconds(4));
        test.Script.Behavior = static async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        };
        await test.SendAsync(new SingleMessage("crash", 1));
        await RanAsync(test, "crash");
        WorkerOf(test.Host).Crash();

        await using var next = new QueueTestHost(fixture.CreatePeer(test.Host, OneNode));
        OptionsOf(next.Host).LongestRest = TimeSpan.FromMinutes(10);
        OptionsOf(next.Host).LeaseDuration = TimeSpan.FromSeconds(4);
        await next.StartWorkerAsync();
        await TurnsAsync(next, 3);
        Assert.False(WorkerOf(next.Host).Rests);

        await RanAsync(next, "crash");
        await RestsAsync(next);
        Assert.Equal(1, await next.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_workers"));
    }

    [Fact]
    public async Task TwoProcessesThatOverlap_BothLookAsBefore_AndTheOneThatStaysRestsAgain() {
        await using var old = await RestingAsync();
        await using var next = new QueueTestHost(fixture.CreatePeer(old.Host, OneNode));
        // It can start nothing, so what it sends is the other one's, whom it does not tell.
        OptionsOf(next.Host).ByName[Single] = new QueueOptions { PerNode = 0 };
        OptionsOf(next.Host).LongestRest = TimeSpan.FromMinutes(10);
        await next.StartWorkerAsync();
        await old.WaitAsync(() => Task.FromResult(!WorkerOf(old.Host).Rests && !WorkerOf(next.Host).Rests));

        await next.SendAsync(new SingleMessage("beside", 1));
        await RanAsync(old, "beside");

        await next.StopWorkerAsync();
        await RestsAsync(old);
    }

    [Fact]
    public async Task ALimitAcrossNodes_HoldsForTheOnlyNode_AndForAProcessThatComes() {
        static void Limit(QueuesOptions options) => options.ByName[Single] = new QueueOptions { AcrossNodes = 2 };
        await using var test = await RestingAsync(Limit);
        var gate = new SemaphoreSlim(0);
        var (running, most) = (0, 0);
        async Task<Result> RunAsync(QueueCall call) {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await gate.WaitAsync(call.Token);
            Interlocked.Decrement(ref running);
            return Result.Success();
        }

        test.Script.Behavior = RunAsync;
        for (var number = 0; number < 10; number++) await test.SendAsync(new SingleMessage("limit", number));
        await test.WaitAsync(() => Task.FromResult(Volatile.Read(ref running) == 2));
        await using var next = new QueueTestHost(fixture.CreatePeer(test.Host, OneNode));
        Limit(OptionsOf(next.Host));
        next.Script.Behavior = RunAsync;
        await next.StartWorkerAsync();
        await TurnsAsync(next, 5);
        Assert.Equal(2, Volatile.Read(ref running));

        gate.Release(10);
        await test.EmptyAsync();
        Assert.Equal(2, most);
        Assert.Equal(10, test.Numbers("limit").Concat(next.Numbers("limit")).Distinct().Count());
    }
}
