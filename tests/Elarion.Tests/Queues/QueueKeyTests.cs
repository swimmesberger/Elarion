using System.Collections.Concurrent;
using System.Data;
using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>Keys, their order, and one waiting message per key (spec 0126), on a real PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class QueueKeyTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- One at a time ----------------------------------------------------------------------------

    [Fact]
    public async Task Spec0126_FR017_MessagesOfOneKey_NeverRunBesideEachOther_OnTwoNodes() {
        await using var test = await fixture.StartAsync(start: false);
        await using var peer = fixture.CreatePeer(test.Host);
        var running = new ConcurrentDictionary<Guid, int>();
        var mostAtOnce = 0;
        var together = 0;
        var overlaps = 0;
        var keys = Enumerable.Range(0, 5).Select(static _ => Guid.CreateVersion7()).ToArray();
        Func<QueueCall, Task<Result>> behavior = async call => {
            var key = keys[call.Numbers[0] % keys.Length];
            if (running.AddOrUpdate(key, 1, static (_, count) => count + 1) > 1) Interlocked.Increment(ref overlaps);
            var now = Interlocked.Increment(ref together);
            for (var most = mostAtOnce; now > most; most = mostAtOnce) Interlocked.CompareExchange(ref mostAtOnce, now, most);
            await Task.Delay(3, call.Token);
            Interlocked.Decrement(ref together);
            running.AddOrUpdate(key, 0, static (_, count) => count - 1);
            return Result.Success();
        };
        test.Script.Behavior = behavior;
        peer.Services.GetRequiredService<QueueScript>().Behavior = behavior;
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueue<KeyedMessage>>().EnqueueManyAsync(
                [.. Enumerable.Range(0, 100).Select(number => new KeyedMessage("keyed", number, keys[number % keys.Length]))], Ct);

        var other = peer.Services.GetRequiredService<QueueWorker>();
        await Task.WhenAll(test.StartWorkerAsync(), other.StartAsync(Ct));
        await test.EmptyAsync();
        await other.StopAsync(Ct);

        Assert.Equal(0, overlaps);
        Assert.InRange(mostAtOnce, 2, keys.Length);
        Assert.Equal(100, test.Script.Calls.Count + peer.Services.GetRequiredService<QueueScript>().Calls.Count);
    }

    [Fact]
    public async Task Spec0126_FR017_ABatch_HoldsOneMessageOfAKey() {
        await using var test = await fixture.StartAsync(start: false);
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueue<KeyedBatchMessage>>().EnqueueManyAsync(
                [.. Enumerable.Range(0, 40).Select(static number => new KeyedBatchMessage("", number, number % 8))], Ct);
        await test.StartWorkerAsync();
        await test.EmptyAsync();

        Assert.Equal(40, test.Script.Calls.Sum(static call => call.Numbers.Count));
        Assert.All(test.Script.Calls, static call => Assert.Equal(call.Numbers.Count, call.Tag.Split(',').Distinct().Count()));
        Assert.Contains(test.Script.Calls, static call => call.Numbers.Count > 1);
    }

    // ---- In order ---------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0126_FR018_MessagesOfAKey_RunInTheOrderOfTheirCommits_OnTwoNodes() {
        await using var test = await fixture.StartAsync();
        await using var peer = fixture.CreatePeer(test.Host);
        var other = peer.Services.GetRequiredService<QueueWorker>();
        await other.StartAsync(Ct);
        var handled = new ConcurrentQueue<(string Key, int Number)>();
        Func<QueueCall, Task<Result>> behavior = async call => {
            await Task.Yield();
            handled.Enqueue((call.Tag, call.Numbers[0]));
            return Result.Success();
        };
        test.Script.Behavior = behavior;
        peer.Services.GetRequiredService<QueueScript>().Behavior = behavior;

        await Task.WhenAll(Enumerable.Range(0, 6).Select(async key => {
            for (var number = 0; number < 25; number++) await test.SendAsync(new OrderedMessage($"key-{key}", number));
        }));
        await test.EmptyAsync();
        await other.StopAsync(Ct);

        Assert.Equal(150, handled.Count);
        foreach (var key in handled.GroupBy(static message => message.Key))
            Assert.Equal(Enumerable.Range(0, 25), key.Select(static message => message.Number));
    }

    [Fact]
    public async Task Spec0126_FR018_AMessageSentFirstButCommittedLast_RunsLast() {
        await using var test = await fixture.StartAsync(start: false);
        await using (var early = test.Host.CreateScope()) {
            await using var unit = await early.UnitOfWork.BeginAsync(default, Ct);
            // The key's lock makes the second send wait for this transaction, so its number is the higher one.
            await early.Get<IQueue<OrderedMessage>>().EnqueueAsync(new OrderedMessage("commit", 1), Ct);
            var late = test.SendAsync(new OrderedMessage("commit", 2));
            await Task.Delay(100, Ct);
            Assert.False(late.IsCompleted);
            await unit.CommitAsync(Ct);
            await late;
        }

        await test.StartWorkerAsync();
        await test.EmptyAsync();
        Assert.Equal([1, 2], test.Numbers("commit"));
    }

    [Fact]
    public async Task Spec0126_FR018_ADeadMessage_HoldsItsKeyBack_UntilItIsSentAgainOrSkipped() {
        await using var test = await fixture.StartAsync(start: false);
        test.Script.Behavior = static call => call.Numbers[0] is 1 or 3 && call.Attempt == 1
            ? Task.FromResult<Result>(AppError.BusinessRule("not yet"))
            : Task.FromResult(Result.Success());
        var ids = new List<Guid>();
        for (var number = 1; number <= 4; number++) ids.Add((await test.SendAsync(new OrderedMessage("held", number))).Id);
        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.CountAsync("dead") == 1);
        await Task.Delay(200, Ct);

        Assert.Equal([1], test.Numbers("held"));
        Assert.Equal(3, await test.CountAsync("blocked"));
        await using (var scope = test.Host.CreateScope()) {
            var found = await scope.Get<IQueueStore>().FindAsync(ids, Ct);
            Assert.Equal(3, found.Count(static message => message.State == MessageState.Blocked));
            test.Script.Behavior = static call => Task.FromResult<Result>(call.Numbers[0] == 3 ? AppError.BusinessRule("never") : Result.Success());
            Assert.Equal(MessageChange.Made, await scope.Get<IQueueStore>().RetryAsync(ids[0], Ct));
        }

        await test.WaitAsync(async () => await test.CountAsync("dead") == 1 && await test.CountAsync("blocked") == 1);
        await using (var scope = test.Host.CreateScope())
            Assert.Equal(MessageChange.Made, await scope.Get<IQueueStore>().CancelAsync(ids[2], Ct));
        await test.EmptyAsync();
        Assert.Equal([1, 1, 2, 3, 4], test.Numbers("held"));
    }

    [Fact]
    public async Task Spec0126_FR018_AWaitingRetry_HoldsTheLaterOnesBack() {
        await using var test = await fixture.StartAsync(start: false);
        test.Script.Behavior = static call => call.Numbers[0] == 1 && call.Attempt == 1
            ? throw new TimeoutException("once")
            : Task.FromResult(Result.Success());
        for (var number = 1; number <= 3; number++) await test.SendAsync(new OrderedMessage("retry", number));
        await test.StartWorkerAsync();
        await test.EmptyAsync();

        Assert.Equal([1, 1, 2, 3], test.Numbers("retry"));
    }

    [Fact]
    public async Task Spec0126_FR018_AQueueThatGoesOn_RunsTheNext_AndADeadOneSentAgainGoesBehind() {
        await using var test = await fixture.StartAsync(start: false);
        test.Script.Behavior = static call => Task.FromResult<Result>(call.Numbers[0] == 1 ? AppError.BusinessRule("no") : Result.Success());
        var first = await test.SendAsync(new GoesOnMessage("on", 1));
        await test.SendAsync(new GoesOnMessage("on", 2));
        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.CountAsync("waiting", "blocked", "running") == 0);
        Assert.Equal([1, 2], test.Numbers("on"));
        await test.StopWorkerAsync();

        test.Script.Behavior = static _ => Task.FromResult(Result.Success());
        await test.SendAsync(new GoesOnMessage("on", 3));
        await using (var scope = test.Host.CreateScope())
            Assert.Equal(MessageChange.Made, await scope.Get<IQueueStore>().RetryAsync(first.Id, Ct));
        Assert.Equal(1, await test.CountAsync("blocked"));
        await test.StartWorkerAsync();
        await test.EmptyAsync();
        Assert.Equal([1, 2, 3, 1], test.Numbers("on"));
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Spec0126_FR018_AMessageSentAboveReadCommitted_IsNotLeftBehind(IsolationLevel isolation) {
        await using var test = await fixture.StartAsync(start: false);
        await using (var scope = test.Host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions { IsolationLevel = isolation }, Ct);
            await scope.Get<IQueue<OrderedMessage>>().EnqueueAsync(new OrderedMessage("snapshot", 1), Ct);
            await unit.CommitAsync(Ct);
        }

        // Such a transaction cannot see whether another message is before it, so it is blocked until the worker looks.
        Assert.Equal(1, await test.CountAsync("blocked"));
        await using (var scope = test.Host.CreateScope())
            Assert.Equal(1, await MessageOrder.FreeBlockedAsync(scope.Session, await scope.Get<QueueDatabase>().DialectAsync(scope.Session, Ct), QueueTables.Default, Ct));
        await test.StartWorkerAsync();
        await test.EmptyAsync();
        Assert.Equal([1], test.Numbers("snapshot"));
    }

    // ---- One waiting message ----------------------------------------------------------------------

    [Fact]
    public async Task Spec0126_FR008_Keep_LeavesTheWaitingMessage_AtTheEarlierTime() {
        await using var test = await fixture.StartAsync(start: false);
        var tomorrow = DateTimeOffset.UtcNow.AddDays(1);
        var first = await test.SendAsync(new KeepMessage("a", 1), tomorrow);
        var second = await test.SendAsync(new KeepMessage("a", 2), tomorrow.AddHours(-1));
        var third = await test.SendAsync(new KeepMessage("a", 3), tomorrow.AddHours(1));
        var other = await test.SendAsync(new KeepMessage("b", 4), tomorrow);

        Assert.Equal([EnqueueOutcome.Added, EnqueueOutcome.Kept, EnqueueOutcome.Kept, EnqueueOutcome.Added],
            [first.Outcome, second.Outcome, third.Outcome, other.Outcome]);
        Assert.Equal([first.Id, first.Id], [second.Id, third.Id]);
        await using var scope = test.Host.CreateScope();
        var waiting = Assert.Single(await scope.Get<IQueueStore>().FindAsync([first.Id], Ct));
        Assert.Equal(tomorrow.AddHours(-1), waiting.DueAt, TimeSpan.FromMilliseconds(1));
        Assert.Contains("\"number\":1", await test.Host.ScalarAsync<string>("SELECT body FROM elarion_queue_messages WHERE key = 'tests.keep:a'"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Spec0126_FR008_Replace_TakesTheNewMessage_AlsoUnderConcurrentSends() {
        await using var test = await fixture.StartAsync(start: false);
        var sent = await Task.WhenAll(Enumerable.Range(0, 20).Select(number => test.SendAsync(new ReplaceMessage("a", number))));

        Assert.Single(sent, static message => message.Outcome == EnqueueOutcome.Added);
        Assert.Single(sent.Select(static message => message.Id).Distinct());
        Assert.Equal(1, await test.CountAsync("waiting"));
        await test.SendAsync(new ReplaceMessage("a", 99));
        await test.StartWorkerAsync();
        await test.EmptyAsync();
        Assert.Equal([99], test.Numbers("a"));
    }

    [Fact]
    public async Task Spec0126_FR008_AMessageSentWhileOneRuns_RunsAfterIt() {
        await using var test = await fixture.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Script.Behavior = async call => {
            if (call.Numbers[0] == 1) await release.Task.WaitAsync(call.Token);
            return Result.Success();
        };
        await test.SendAsync(new KeepMessage("a", 1));
        await test.WaitAsync(() => Task.FromResult(test.Script.Calls.Count == 1));
        Assert.Equal(EnqueueOutcome.Added, (await test.SendAsync(new KeepMessage("a", 2))).Outcome);
        await Task.Delay(200, Ct);
        Assert.Single(test.Script.Calls);
        release.SetResult();
        await test.EmptyAsync();
        Assert.Equal([1, 2], test.Numbers("a"));
    }

    [Fact]
    public async Task Spec0126_FR008_AMessageThatWouldWaitAgain_EndsWhileANewerOneWaits() {
        await using var test = await fixture.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Script.Behavior = async call => {
            if (call.Numbers[0] != 1) return Result.Success();

            await release.Task.WaitAsync(call.Token);
            throw new TimeoutException("fails once the newer one waits");
        };
        await test.SendAsync(new ReplaceMessage("a", 1));
        await test.WaitAsync(() => Task.FromResult(test.Script.Calls.Count == 1));
        await test.SendAsync(new ReplaceMessage("a", 2));
        release.SetResult();
        await test.EmptyAsync();
        Assert.Equal([1, 2], test.Numbers("a"));
    }

    [Fact]
    public async Task Spec0126_FR008_AMessageOfAFormerNameThatWouldWaitAgain_EndsWhileANewerOneWaits() {
        await using var test = await fixture.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Script.Behavior = async call => {
            if (call.Numbers[0] != 1) return Result.Success();

            await release.Task.WaitAsync(call.Token);
            throw new TimeoutException("fails once the newer one waits");
        };
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueueStore>().EnqueueAsync(new StoredMessage {
                Id = Guid.CreateVersion7(), Name = "tests.keep-before", Key = "tests.keep:a", OneWaiting = OneWaiting.Keep,
                Body = """{"Key":"a","Number":1}"""
            }, Ct);
        await test.WaitAsync(() => Task.FromResult(test.Script.Calls.Count == 1));
        await test.SendAsync(new KeepMessage("a", 2));
        release.SetResult();
        await test.EmptyAsync();
        Assert.Equal([1, 2], test.Numbers("a"));
    }

    [Fact]
    public async Task Spec0126_FR008_ADeadMessage_IsNotSentAgain_WhileANewerOneWaits() {
        await using var test = await fixture.StartAsync();
        test.Script.Behavior = static _ => Task.FromResult<Result>(AppError.BusinessRule("no"));
        var dead = await test.SendAsync(new KeepMessage("a", 1));
        await test.WaitAsync(async () => await test.CountAsync("dead") == 1);
        await test.SendAsync(new KeepMessage("a", 2), DateTimeOffset.UtcNow.AddHours(1));

        await using var scope = test.Host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(default, Ct);
        Assert.Equal(MessageChange.AnotherWaits, await scope.Get<IQueueStore>().RetryAsync(dead.Id, Ct));
        // The caller's transaction is still usable.
        Assert.Equal(MessageChange.Made, await scope.Get<IQueueStore>().CancelAsync(dead.Id, Ct));
        await unit.CommitAsync(Ct);
        Assert.Equal(0, await test.CountAsync("dead"));
    }

    // ADR-0294. The refused retry goes back to its savepoint. The tenant for row-level security is not taken back with it: the
    // statements after it would see the rows of every tenant.
    [Fact]
    public async Task Spec0126_FR008_ARefusedRetry_InATenantInsideTheSystemScope_LeavesTheTenantSet() {
        await using var test = await fixture.StartAsync(start: false, services: static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
            services.AddPostgreSqlTenantRows();
        });
        await using var scope = test.Host.CreateScope();
        var tenant = scope.Get<ITenantContext>();
        EnqueuedMessage dead;
        using (tenant.Scope("acme")) {
            dead = await scope.Get<IQueue<KeepMessage>>().EnqueueAsync(new KeepMessage("a", 1), Ct);
            await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET state = 'dead' WHERE id = {dead.Id}", Ct);
            await scope.Get<IQueue<KeepMessage>>().EnqueueAsync(new KeepMessage("a", 2), Ct);
        }

        using var system = tenant.SystemScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(default, Ct);
        Assert.Equal("*", await SettingAsync());
        using (tenant.Scope("acme")) {
            Assert.Equal(MessageChange.AnotherWaits, await scope.Get<IQueueStore>().RetryAsync(dead.Id, Ct));
            Assert.Equal("acme", await SettingAsync());
        }

        Assert.Equal("*", await SettingAsync());

        async Task<string> SettingAsync() {
            return await scope.Session.QueryValueAsync<string>($"SELECT current_setting('elarion.tenant', true)", Ct);
        }
    }

    [Fact]
    public async Task Spec0126_FR008_AMessageUnderAFormerName_IsTheOneThatWaits() {
        await using var test = await fixture.StartAsync(start: false);
        var old = Guid.CreateVersion7();
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueueStore>().EnqueueAsync(new StoredMessage {
                Id = old, Name = "tests.keep-before", Key = "tests.keep:a", OneWaiting = OneWaiting.Keep, Body = """{"Key":"a","Number":1}"""
            }, Ct);

        Assert.Equal(new EnqueuedMessage(old, EnqueueOutcome.Kept), await test.SendAsync(new KeepMessage("a", 2)));
        Assert.Equal(1, await test.CountAsync("waiting"));
    }

    [Fact]
    public async Task Spec0126_FR024_ALayer_FindsTheMessagesOfAKey_UnderEveryNameOfTheirConsumer() {
        await using var test = await fixture.StartAsync(start: false);
        await using var scope = test.Host.CreateScope();
        var store = scope.Get<IQueueStore>();
        var ids = Enumerable.Range(0, 3).Select(static _ => Guid.CreateVersion7()).ToArray();
        var now = DateTimeOffset.UtcNow;
        await store.EnqueueAsync(new StoredMessage { Id = ids[0], Name = "tests.fragile", Key = "k", DueAt = now.AddHours(2), Body = "{}" }, Ct);
        await store.EnqueueAsync(new StoredMessage { Id = ids[1], Name = "tests.fragile-before", Key = "k", DueAt = now.AddHours(1), Body = "{}" }, Ct);
        await store.EnqueueAsync(new StoredMessage { Id = ids[2], Name = "tests.fragile", Key = "other", Body = "{}" }, Ct);

        var found = await store.FindAsync("tests.fragile", "k", Ct);

        Assert.Equal([ids[1], ids[0]], found.Select(static message => message.Id));
        Assert.All(found, static message => Assert.Equal(MessageState.Waiting, message.State));
        Assert.Empty(await store.FindAsync("tests.single", "k", Ct));
    }

    [Fact]
    public async Task Spec0126_FR009_AKey_IsBroughtForward_AndNeverPutOff() {
        await using var test = await fixture.StartAsync();
        var key = Guid.CreateVersion7();
        var tomorrow = DateTimeOffset.UtcNow.AddDays(1);
        var sent = await test.SendAsync(new KeyedMessage("forward", 1, key), tomorrow);
        await using (var scope = test.Host.CreateScope()) {
            var queue = scope.Get<IQueue<KeyedMessage>>();
            Assert.True(await queue.BringForwardAsync(key, tomorrow.AddDays(1), Ct));
            Assert.Equal(tomorrow, Assert.Single(await scope.Get<IQueueStore>().FindAsync([sent.Id], Ct)).DueAt, TimeSpan.FromMilliseconds(1));
            Assert.False(await queue.BringForwardAsync(Guid.CreateVersion7(), ct: Ct));
            Assert.True(await queue.BringForwardAsync(key, ct: Ct));
        }

        await test.EmptyAsync();
        Assert.Equal([1], test.Numbers("forward"));
        await using (var scope = test.Host.CreateScope())
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await scope.Get<IQueue<SingleMessage>>().BringForwardAsync("a", ct: Ct));
    }

    [Fact]
    public async Task Spec0126_FR009_BringingForward_RollsBackWithTheCaller() {
        await using var test = await fixture.StartAsync(start: false);
        var key = Guid.CreateVersion7();
        var tomorrow = DateTimeOffset.UtcNow.AddDays(1);
        var sent = await test.SendAsync(new KeyedMessage("rolled-back", 1, key), tomorrow);
        await using (var scope = test.Host.CreateScope()) {
            await using var unit = await scope.Get<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            Assert.True(await scope.Get<IQueue<KeyedMessage>>().BringForwardAsync(key, ct: Ct));
        }

        await using var after = test.Host.CreateScope();
        Assert.Equal(tomorrow, Assert.Single(await after.Get<IQueueStore>().FindAsync([sent.Id], Ct)).DueAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Spec0126_FR009_AMessageThatWaitsForItsRetry_IsBroughtForward_AndKeepsItsAttempts() {
        await using var test = await fixture.StartAsync(configure: static options => options.RetryDelay = static _ => TimeSpan.FromDays(1));
        var key = Guid.CreateVersion7();
        test.Script.Behavior = static call => Task.FromResult<Result>(
            call.Attempt == 1 ? AppError.Internal("busy") : Result.Success());
        var sent = await test.SendAsync(new KeyedMessage("retry", 1, key));
        await test.WaitAsync(async () => {
            await using var scope = test.Host.CreateScope();
            return (await scope.Get<IQueueStore>().FindAsync([sent.Id], Ct)).SingleOrDefault() is { State: MessageState.Waiting, Attempts: 1 };
        });

        await using (var scope = test.Host.CreateScope())
            Assert.True(await scope.Get<IQueue<KeyedMessage>>().BringForwardAsync(key, ct: Ct));

        await test.EmptyAsync();
        Assert.Equal([1, 2], test.Script.Calls.Select(static call => call.Attempt));
    }
}
