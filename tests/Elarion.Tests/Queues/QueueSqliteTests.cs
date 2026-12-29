using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Queues;

public sealed class QueueSqliteFixture : SqliteStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        QueueFixture.Add(services);
    }
}

/// <summary>The queue's guarantees on SQLite (spec 0126, FR-015 to FR-019), whose statements and triggers are its own.</summary>
public sealed class QueueSqliteTests(QueueSqliteFixture fixture) : IClassFixture<QueueSqliteFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0126_FR016_MessagesAndBatches_RunOnce_WithTheirEffect() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        Script(host).Behavior = static async call => {
            await QueueTestHost.WriteAsync(call);
            return Result.Success();
        };
        for (var number = 0; number < 10; number++) await SendAsync(host, new SingleMessage("single", number));
        await using (var scope = host.CreateScope())
            await scope.Get<IQueue<BatchMessage>>().EnqueueManyAsync([.. Enumerable.Range(0, 100).Select(static n => new BatchMessage("batch", n))], Ct);
        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("undone", 1), Ct);
        }

        await RunAsync(host, async () => await CountAsync(host) == 0);
        Assert.Equal((10, 100, 0),
            (await host.CountBusinessRowsAsync("single"), await host.CountBusinessRowsAsync("batch"), await host.CountBusinessRowsAsync("undone")));
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0142_FR015_FR022_AReportOfAConsumerOutside_CommitsWithWhatTheOperationWrote(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        var id = (await SendAsync(host, new LabelMessage("p", 1))).Id;
        await using (var scope = host.CreateScope())
            Assert.Equal(id, Assert.Single(await scope.Get<IOutsideConsumer<LabelMessage>>().TakeAsync("p", ct: Ct)).Id);

        foreach (var commits in new[] { false, true }) {
            await using var scope = host.CreateScope();
            await using var report = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync("printed", Ct);
            Assert.True((await scope.Get<IOutsideConsumer<LabelMessage>>().CompleteAsync(id, "p", Ct)).IsSuccess);
            if (commits) await report.CommitAsync(Ct);
        }

        Assert.Equal((1, 0), (await host.CountBusinessRowsAsync("printed"), await CountAsync(host)));
    }

    [Fact]
    public async Task Spec0126_FR018_TheMessagesOfAKey_RunInOrder_AndADeadOneHoldsThem_UntilItIsRetriedOrCancelled() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var script = Script(host);
        script.Behavior = static call => Task.FromResult<Result>(call.Numbers[0] == 1 ? AppError.BusinessRule("no") : Result.Success());
        List<Guid> ids = [];
        for (var number = 1; number <= 4; number++) ids.Add((await SendAsync(host, new OrderedMessage("a", number))).Id);
        await SendAsync(host, new OrderedMessage("b", 2));
        await RunAsync(host, async () => await CountAsync(host, "dead") == 1 && await CountAsync(host, "blocked") == 3
                                                                         && await CountAsync(host) == 4);

        script.Behavior = static _ => Task.FromResult(Result.Success());
        await using (var scope = host.CreateScope()) {
            var store = scope.Get<IQueueStore>();
            Assert.Equal(MessageChange.Made, await store.CancelAsync(ids[1], Ct));
            Assert.Equal(MessageChange.Made, await store.RetryAsync(ids[0], Ct));
        }

        await RunAsync(host, async () => await CountAsync(host) == 0);
        Assert.Equal([1, 1, 3, 4], script.Calls.Where(static call => call.Tag == "a").SelectMany(static call => call.Numbers));
    }

    [Fact]
    public async Task Spec0126_FR035_FR036_AMessageThatFailedAlready_HoldsItsKey_WhichIsFound_UntilTheNameIsEmptied() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var scope = host.CreateScope();
        var store = scope.Get<IQueueStore>();
        StoredMessage[] messages = [
            Failed("dead", AppError.BusinessRule("no")), Failed("dead", null), Failed("waits", AppError.Internal("busy")), Failed("free", null)
        ];
        await store.EnqueueManyAsync(messages, Ct);

        Assert.Equal([MessageState.Dead, MessageState.Blocked, MessageState.Waiting, MessageState.Waiting],
            (await store.FindAsync([.. messages.Select(static message => message.Id)], Ct)).OrderBy(message => Array.FindIndex(messages, m => m.Id == message.Id))
            .Select(static message => message.State));
        Assert.Equal(["dead", "waits"], (await store.FindKeysAsync("layer.sqlite", ["dead", "waits", "none"], Ct)).Order(StringComparer.Ordinal));
        Assert.Equal(4, await store.RemoveAllAsync("layer.sqlite", Ct));
        Assert.Equal(0, await CountAsync(host));

        static StoredMessage Failed(string key, AppError? failure) =>
            new() { Id = Guid.CreateVersion7(), Name = "layer.sqlite", Body = "x", Key = key, InOrder = true, Failure = failure };
    }

    [Fact]
    public async Task Spec0126_FR018_AQueueThatGoesOn_LetsTheNextRun_AndADeadOneSentAgainGoesBehind() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var script = Script(host);
        script.Behavior = static call => Task.FromResult<Result>(call.Numbers[0] == 1 ? AppError.BusinessRule("no") : Result.Success());
        var first = await SendAsync(host, new GoesOnMessage("on", 1));
        await SendAsync(host, new GoesOnMessage("on", 2));
        await RunAsync(host, async () => await CountAsync(host) == 1 && await CountAsync(host, "dead") == 1);

        script.Behavior = static _ => Task.FromResult(Result.Success());
        await SendAsync(host, new GoesOnMessage("on", 3));
        await using (var scope = host.CreateScope()) Assert.Equal(MessageChange.Made, await scope.Get<IQueueStore>().RetryAsync(first.Id, Ct));
        Assert.Equal(1, await CountAsync(host, "blocked"));
        await RunAsync(host, async () => await CountAsync(host) == 0);
        Assert.Equal([1, 2, 3, 1], script.Calls.SelectMany(static call => call.Numbers));
    }

    [Fact]
    public async Task Spec0126_FR017_OneWaitingMessageOfAKey_IsKeptOrReplaced() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var kept = await SendAsync(host, new KeepMessage("a", 1));
        var again = await SendAsync(host, new KeepMessage("a", 2));
        Assert.Equal((kept.Id, EnqueueOutcome.Added, EnqueueOutcome.Kept), (again.Id, kept.Outcome, again.Outcome));
        await SendAsync(host, new ReplaceMessage("a", 1));
        Assert.Equal(EnqueueOutcome.Replaced, (await SendAsync(host, new ReplaceMessage("a", 2))).Outcome);

        await RunAsync(host, async () => await CountAsync(host) == 0);
        Assert.Equal([("keep", 1), ("replace", 2)], Script(host).Calls.Select(static call => (call.Consumer, call.Numbers[0])).Order());
    }

    [Fact]
    public async Task Spec0126_FR019_TwoNodesOnOneFile_KeepKeysAndLimitsAcrossNodes() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var peer = fixture.CreatePeer(host);
        var keys = Enumerable.Range(0, 3).Select(static _ => Guid.CreateVersion7()).ToArray();
        ConcurrentDictionary<string, int> running = new();
        var broken = 0;
        foreach (var node in new[] { host, peer }) {
            node.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue.ByName["limits.first"] = new QueueOptions { AcrossNodes = 2 };
            Script(node).Behavior = async call => {
                var (group, limit) = call.Consumer == "first" ? ("limited", 2) : (keys[call.Numbers[0] % keys.Length].ToString(), 1);
                if (running.AddOrUpdate(group, 1, static (_, count) => count + 1) > limit) Interlocked.Increment(ref broken);
                await Task.Delay(5, call.Token);
                running.AddOrUpdate(group, 0, static (_, count) => count - 1);
                return Result.Success();
            };
        }

        for (var number = 0; number < 30; number++) {
            await SendAsync(host, new KeyedMessage("keyed", number, keys[number % keys.Length]));
            await SendAsync(host, new FirstMessage("first", number));
        }

        var other = peer.Services.GetRequiredService<QueueWorker>();
        await other.StartAsync(Ct);
        await RunAsync(host, async () => await CountAsync(host) == 0);
        await other.StopAsync(CancellationToken.None);
        Assert.Equal(0, broken);
        Assert.Equal(60, Script(host).Calls.Count + Script(peer).Calls.Count);
    }

    [Fact]
    public async Task AMessageThatWaitedForAnotherWriter_StartsWhenItWasClaimed_NotWhenTheClaimBeganToWait() {
        // It stands still, so that the message is due only once this test is the writer, however long that takes.
        var clock = new FakeTimeProvider(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, services => services.AddSingleton<TimeProvider>(clock));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script(host).Behavior = async call => {
            await gate.Task.WaitAsync(call.Token);
            return Result.Success();
        };
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            DateTimeOffset released;
            Guid id;
            await using (var scope = host.CreateScope()) {
                id = (await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("late", 1),
                    new EnqueueOptions { DueAt = clock.GetUtcNow().AddSeconds(1) }, Ct)).Id;
                // The one writer of the file is this transaction while the message becomes due.
                await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
                await scope.WriteBusinessRowAsync("writer", Ct);
                clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(600, Ct);
                clock.Advance(TimeSpan.FromSeconds(1));
                released = clock.GetUtcNow();
                await unit.CommitAsync(Ct);
            }

            MessageInfo? running = null;
            await Wait.UntilAsync(async () => {
                await using var scope = host.CreateScope();
                return (running = (await scope.Get<IQueueStore>().FindAsync([id], Ct)).SingleOrDefault())?.State == MessageState.Running;
            });
            Assert.True(running!.StartedAt >= released, $"It started at {running.StartedAt:O}, and the writer ended at {released:O}.");
        }
        finally {
            gate.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Adr0314_AHeldKey_Waits_UntilItsHoldEnds_AndTheOthersGoOn() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using (var scope = host.CreateScope()) {
            var control = scope.Get<IQueueControl>();
            await control.HoldKeyAsync("tests.ordered", "away", DateTimeOffset.UtcNow.AddHours(1), "away", Ct);
            await control.HoldKeyAsync("tests.ordered", "away", DateTimeOffset.UtcNow.AddMinutes(1), "shorter", Ct);
            await control.HoldKeyAsync("tests.ordered", "soon", DateTimeOffset.UtcNow.AddMilliseconds(400), ct: Ct);
        }

        foreach (var key in new[] { "away", "soon", "here" }) await SendAsync(host, new OrderedMessage(key, 1));
        await RunAsync(host, async () => await CountAsync(host) == 1);

        Assert.Equal(["here", "soon"], Script(host).Calls.Select(static call => call.Tag));
        await using var after = host.CreateScope();
        Assert.Equal("away", Assert.Single(await after.Get<IQueueControl>().FindHeldKeysAsync("tests.ordered", ["away", "soon"], Ct)).Reason);
        Assert.Equal(1, (await after.Get<IQueueControl>().ListAsync(Ct)).Single(static queue => queue.Queue == "tests.ordered").HeldKeys);
        var worker = new QueueStoreWorker("", host.Services.GetRequiredService<IServiceScopeFactory>(),
            await host.Services.GetRequiredService<QueueDatabase>().DialectAsync(after.Session, Ct), QueueTables.Default,
            host.Services.GetRequiredService<QueueCatalog>(), host.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>(), TimeProvider.System,
            host.Services.GetRequiredService<QueueHints>(), NullLogger.Instance, []);
        Assert.Equal((1, 0), (await worker.ForgetHoldsAsync(), await worker.ForgetHoldsAsync()));
        Assert.True(await after.Get<IQueueControl>().ResumeKeyAsync("tests.ordered", "away", Ct));
    }

    [Fact]
    public async Task Spec0126_FR016_TheMessagesOfALostWorker_RunElsewhere() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var sent = await SendAsync(host, new SingleMessage("lost", 1));
        await using (var scope = host.CreateScope()) {
            var worker = Guid.CreateVersion7();
            var ago = DateTimeOffset.UtcNow.AddMinutes(-1);
            await scope.Session.ExecuteAsync($"INSERT INTO elarion_queue_workers (id, node, lease_until) VALUES ({worker}, {"gone"}, {ago})", Ct);
            await scope.Session.ExecuteAsync(
                $"UPDATE elarion_queue_messages SET state = 'running', attempt = 1, worker_id = {worker} WHERE id = {sent.Id}", Ct);
        }

        await RunAsync(host, async () => await CountAsync(host) == 0);
        Assert.Equal(2, Assert.Single(Script(host).Calls).Attempt);
    }

    [Fact]
    public async Task Spec0126_FR015_ARenewalThatWaitedForTheWriter_LastsALeaseFromThen() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var lease = TimeSpan.FromSeconds(2);
        host.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue.LeaseDuration = lease;
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            await SqliteLeases.AssertRenewalLastsAsync(StoreHostView.Of(host), new SqlStatement($"SELECT lease_until FROM elarion_queue_workers"), lease, Ct);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // The renewal waits for the file as every writer does, and in no order: beside handlers that write one after the other it may
    // not get it for many leases. What the worker writes meanwhile keeps the lease.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0126_FR015_AClaimAndAnEnd_RenewTheLeaseAlong(bool transactional) {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        // The renewal itself comes after twelve minutes, so it is not what this test sees.
        host.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue.LeaseDuration = TimeSpan.FromHours(1);
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => worker.WorkerIds.Count == 1);
            await EndLeaseAsync(host);
            var claimed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Script(host).Behavior = async call => {
                claimed.TrySetResult(await HoldsLeaseAsync(host));
                // In the handler's transaction where it has one, which the end of the message is part of.
                await call.Services.GetRequiredService<ISqlSession>().ExecuteAsync(
                    $"UPDATE elarion_queue_workers SET lease_until = {DateTimeOffset.UtcNow.AddMinutes(-1)}", call.Token);
                return Result.Success();
            };
            if (transactional) await SendAsync(host, new SingleMessage("along", 1));
            else await SendAsync(host, new OutsideMessage("along", 1));
            await Wait.UntilAsync(async () => await CountAsync(host) == 0);

            Assert.True(await claimed.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct), "The claim renewed the lease.");
            Assert.True(await HoldsLeaseAsync(host), "The end of the message renewed the lease.");
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // A node whose handlers write one after the other has the file again before the others ask for it, so a worker that is silent
    // may live. The node lets it have the file, and takes its messages when it stays silent all the same.
    [Fact]
    public async Task Spec0126_FR015_WhileAnotherWorkerIsSilent_NothingStarts_UntilItHadItsTurn() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        host.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue.LeaseDuration = TimeSpan.FromSeconds(5);
        var worker = host.Services.GetRequiredService<QueueWorker>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script(host).Behavior = async call => {
            if (call.Tag == "long") await ended.Task;
            return Result.Success();
        };
        await worker.StartAsync(Ct);
        try {
            await SendAsync(host, new OutsideMessage("long", 0));
            await Wait.UntilAsync(() => Script(host).Calls.Count == 1);
            var silent = Guid.CreateVersion7();
            await using (var scope = host.CreateScope())
                await scope.Session.ExecuteAsync(
                    $"INSERT INTO elarion_queue_workers (id, node, lease_until) VALUES ({silent}, {"silent"}, {DateTimeOffset.UtcNow})", Ct);

            // Until one waits: the node looks at the others twice in the time of a renewal.
            var sent = 0;
            await Wait.UntilAsync(async () => {
                await SendAsync(host, new SingleMessage("short", ++sent));
                await Task.Delay(500, Ct);
                return Script(host).Calls.Count < 1 + sent;
            });
            ended.SetResult();
            await Wait.UntilAsync(async () => await CountAsync(host) == 0);
            Assert.Equal(1 + sent, Script(host).Calls.Count);
            await Wait.UntilAsync(async () => {
                await using var scope = host.CreateScope();
                return await scope.Session.QueryValueAsync<long>($"SELECT count(*) FROM elarion_queue_workers WHERE id = {silent}", Ct) == 0;
            });
        }
        finally {
            ended.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0126_FR030_ARunningMessage_IsAskedToStop_AndIsGone() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var sent = await SendAsync(host, new OutsideMessage("stop", 1));
        Script(host).Behavior = async call => {
            await using (var scope = host.CreateScope())
                Assert.Equal(MessageChange.Requested, await scope.Get<IQueueStore>().CancelAsync(sent.Id, Ct));
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        };
        await RunAsync(host, async () => await CountAsync(host) == 0);
        Assert.Single(Script(host).Calls);
    }

    private static async Task EndLeaseAsync(SqliteStoreTestHost host) {
        await using var scope = host.CreateScope();
        await scope.Session.ExecuteAsync($"UPDATE elarion_queue_workers SET lease_until = {DateTimeOffset.UtcNow.AddMinutes(-1)}", Ct);
    }

    private static async Task<bool> HoldsLeaseAsync(SqliteStoreTestHost host) {
        await using var scope = host.CreateScope();
        return await scope.Session.QueryValueAsync<DateTimeOffset>($"SELECT lease_until FROM elarion_queue_workers", Ct) > DateTimeOffset.UtcNow;
    }

    private static QueueScript Script(SqliteStoreTestHost host) {
        return host.Services.GetRequiredService<QueueScript>();
    }

    private static async Task<EnqueuedMessage> SendAsync<T>(SqliteStoreTestHost host, T message) where T : class {
        await using var scope = host.CreateScope();
        return await scope.Get<IQueue<T>>().EnqueueAsync(message, Ct);
    }

    private static async Task<long> CountAsync(SqliteStoreTestHost host, string? state = null) {
        return (long)(await host.ScalarAsync("SELECT count(*) FROM elarion_queue_messages" + (state is null ? "" : $" WHERE state = '{state}'")))!;
    }

    private static async Task RunAsync(SqliteStoreTestHost host, Func<Task<bool>> until) {
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            while (!await until()) await Task.Delay(20, limit.Token);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
