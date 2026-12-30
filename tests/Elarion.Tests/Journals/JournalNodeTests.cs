using Elarion.Sql.Tenancy;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Journals;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Journals;

/// <summary>Appends beside each other and several nodes on one PostgreSQL (spec 0113).</summary>
[Trait("Category", "Integration")]
public sealed class JournalNodeTests(JournalFixture fixture) : IClassFixture<JournalFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0113_FR008_FR009_AnOpenAppend_HoldsUpItsKeyOnly_AndNoOneElsesEntries() {
        await using var node = await fixture.StartAsync();
        await node.AppendAsync(new OrderPaid("a", 1));
        await using var scope = node.Host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await scope.Get<IJournal<OrderEntry>>().AppendAsync(new OrderPaid("a", 2), Ct);

        // Another key goes on and is consumed, also many at once; the same key waits for the commit.
        await node.AppendAsync(new OrderPaid("b", 1), new OrderPaid("c", 1));
        await node.WaitAsync(() => Task.FromResult(node.Got("order-state", "b").Count == 1 && node.Got("order-state", "c").Count == 1));
        var later = node.AppendAsync(new OrderPaid("a", 3));
        await Task.Delay(200, Ct);
        Assert.False(later.IsCompleted);
        Assert.Equal([1], node.Got("order-state", "a"));

        await unit.CommitAsync(Ct);
        await later;
        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal([1, 2, 3], node.Got("order-state", "a"));
        Assert.Equal([1, 2, 3], node.Got("order-paid", "a"));
    }

    [Fact]
    public async Task Spec0113_FR007_FR008_AppendsFromManySides_AreReadInTheOrderOfTheirCommits() {
        await using var node = await fixture.StartAsync();
        const int keys = 5, each = 60;
        // The number is read and raised in the append's transaction, so the commits of a key have an order the test knows.
        await using (var scope = node.Host.CreateScope())
            await scope.Session.ExecuteAsync(SqlStatement.Verbatim("CREATE TABLE counters (key text PRIMARY KEY, value integer NOT NULL)"), Ct);
        for (var key = 0; key < keys; key++) {
            await using var scope = node.Host.CreateScope();
            await scope.Session.ExecuteAsync($"INSERT INTO counters VALUES ({$"k{key}"}, 0)", Ct);
        }

        await Task.WhenAll(Enumerable.Range(0, 20).Select(async writer => {
            for (var i = 0; i < keys * each / 20; i++) {
                var key = $"k{(writer + i) % keys}";
                await using var scope = node.Host.CreateScope();
                await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
                var number = await scope.Session.QueryValueAsync<int>($"UPDATE counters SET value = value + 1 WHERE key = {key} RETURNING value", Ct);
                await scope.Get<IJournal<OrderEntry>>().AppendAsync(new OrderPaid(key, number), Ct);
                await unit.CommitAsync(Ct);
            }
        }));
        await node.DoneAsync("order-state", "order-paid");
        for (var key = 0; key < keys; key++)
            foreach (var consumer in new[] { "order-state", "order-paid" })
                Assert.Equal(Enumerable.Range(1, each), node.Got(consumer, $"k{key}"));
    }

    [Fact]
    public async Task Spec0113_FR032_ARenamedConsumer_GoesOnWhereItWas_AlsoBehindWhatFailed_WhileTheOldBuildStillRuns() {
        await using var old = await fixture.StartAsync();
        old.Script.Behavior = static call => Task.FromResult<Result>(call.Keys[0] == "bad" ? AppError.BusinessRule("no") : Result.Success());
        await old.AppendAsync(new OrderPaid("good", 1), new OrderPaid("bad", 1), new OrderPaid("bad", 2));
        await old.WaitAsync(async () => await old.InfoAsync("order-paid") is { End: 3, Behind: 0, Dead: 1, Waiting: 1 });

        await using var renamed = await fixture.JoinAsync(old, services: static services => {
            for (var i = 0; i < services.Count; i++)
                if (services[i].ImplementationInstance is JournalConsumerDescriptor { Name: "order-paid" } consumer)
                    services[i] = ServiceDescriptor.Singleton(consumer with { Name = "order-paid-mail", Aliases = ["order-paid"] });
        });
        await renamed.AppendAsync(new OrderPaid("good", 2), new OrderPaid("bad", 3));
        await old.AppendAsync(new OrderPaid("good", 3));
        await renamed.WaitAsync(async () => await renamed.InfoAsync("order-paid-mail") is { End: 6, Behind: 0, Dead: 1, Waiting: 2 });

        Assert.Equal([1, 2, 3], old.Got("order-paid", "good").Concat(renamed.Got("order-paid", "good")).Order());
        Assert.Equal([1], old.Got("order-paid", "good"));
        await using var scope = renamed.Host.CreateScope();
        Assert.DoesNotContain(await scope.Get<IJournalControl>().ListAsync(Ct), static consumer => consumer.Name == "order-paid");

        // Both builds may run what waits in the private queue, in the order of the key.
        old.Script.Behavior = renamed.Script.Behavior = static _ => Task.FromResult(Result.Success());
        var queue = scope.Get<IQueueStore>();
        var dead = await queue.ListAsync(new MessageFilter { NamePrefix = "journal:order-paid", States = [MessageState.Dead] }, Ct);
        Assert.Equal(MessageChange.Made, await queue.RetryAsync(dead.Single().Id, Ct));
        await renamed.WaitAsync(async () => await renamed.InfoAsync("order-paid-mail") is { Dead: 0, Waiting: 0 });
        Assert.Equal([1, 1, 2, 3], old.Got("order-paid", "bad").Concat(renamed.Got("order-paid", "bad")).Order());
    }

    [Fact]
    public async Task Spec0113_FR012_FR016_TheNodesShareAConsumer_AndEachHearsOfAnAppend() {
        await using var first = await fixture.StartAsync();
        await using var second = await fixture.JoinAsync(first);
        await using var writer = await fixture.JoinAsync(first, false);
        await first.WaitAsync(() => Task.FromResult(first.Worker.SliceCount > 0 && second.Worker.SliceCount > 0
                                                    && first.Worker.SliceCount + second.Worker.SliceCount == 64));
        // No poll helps from here on.
        first.Options.PollingInterval = second.Options.PollingInterval = TimeSpan.FromMinutes(5);
        await Task.Delay(300, Ct);
        await writer.AppendAsync([.. Enumerable.Range(1, 400).Select(static number => new OrderPaid($"k{number % 40}", number))]);
        await first.WaitAsync(() => Task.FromResult(first.Got("order-paid").Count + second.Got("order-paid").Count == 400));
        Assert.NotEmpty(first.Got("order-paid"));
        Assert.NotEmpty(second.Got("order-paid"));
        // No key ran on both.
        for (var key = 0; key < 40; key++)
            Assert.True(first.Got("order-paid", $"k{key}").Count == 0 || second.Got("order-paid", $"k{key}").Count == 0);
    }

    [Fact]
    public async Task Spec0113_FR012_ANodeThatStops_HandsItsSlicesOver() {
        await using var first = await fixture.StartAsync();
        await using var second = await fixture.JoinAsync(first);
        await first.WaitAsync(() => Task.FromResult(second.Worker.SliceCount > 0));
        await first.AppendAsync(JournalNode.Paid("a", 20));
        await first.StopAsync();
        await second.AppendAsync(JournalNode.Paid("a", 20, 21));
        await second.DoneAsync("order-state", "order-paid");
        Assert.Equal(64, second.Worker.SliceCount);
        Assert.Equal(Enumerable.Range(1, 40), first.Got("order-paid").Concat(second.Got("order-paid")));
    }

    // The renewal finds its row gone and the loop hears of the reset, so both begin anew. A registration that one of them left
    // behind would get half of the slices, and nobody would read those until its lease ends.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0113_FR030_AResetUnderARunningWorker_LeavesOneRegistration(bool atOnce) {
        await using var node = await fixture.StartAsync(services: static services =>
            services.Configure<JournalsOptions>(static options => options.LeaseDuration = TimeSpan.FromSeconds(5)));
        await node.WaitAsync(() => Task.FromResult(node.Worker.SliceCount == 64));
        var first = Assert.Single(await WorkersAsync());
        var database = node.Host.Services.GetRequiredService<JournalDatabase>();

        await using (var scope = node.Host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Session.ExecuteAsync(SqlStatement.Verbatim("LOCK TABLE elarion_journal_workers IN EXCLUSIVE MODE"), Ct);
            await scope.Session.ExecuteAsync($"DELETE FROM elarion_journal_workers", Ct);
            if (atOnce) {
                // Both are on their way to a new registration when the lock goes: the renewal comes every second.
                database.Forget();
                await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
            }

            await unit.CommitAsync(Ct);
        }

        await node.WaitAsync(async () => await WorkersAsync() is { Count: > 0 });
        if (!atOnce) {
            // The renewal was first.
            var renewed = Assert.Single(await WorkersAsync());
            Assert.NotEqual(first, renewed);
            database.Forget();
            await node.WaitAsync(async () => (await WorkersAsync()).Exists(id => id != renewed));
        }

        await Task.Delay(200, Ct);
        Assert.Single(await WorkersAsync());
        await node.WaitAsync(() => Task.FromResult(node.Worker.SliceCount == 64));
        await node.AppendAsync(JournalNode.Paid("a", 3));
        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal([1, 2, 3], node.Got("order-paid", "a"));

        async Task<List<Guid>> WorkersAsync() {
            await using var scope = node.Host.CreateScope();
            return await scope.Session.QueryValuesAsync<Guid>($"SELECT id FROM elarion_journal_workers ORDER BY id", Ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0113_FR012_WorkersThatDiedSoonAfterTheirStart_TakeNoSliceFromTheOneThatLives(bool older) {
        // What a node in a crash loop leaves: one lease after another that nobody renews.
        await using var node = await fixture.StartAsync();
        await node.WaitAsync(() => Task.FromResult(node.Worker.SliceCount == 64));
        await using (var scope = node.Host.CreateScope())
            for (var ghost = 0; ghost < 20; ghost++) {
                var id = older ? Guid.CreateVersion7(DateTimeOffset.UtcNow.AddHours(-1)) : Guid.CreateVersion7();
                var begin = DateTimeOffset.UtcNow.AddMinutes(older ? -5 : 1);
                await scope.Session.ExecuteAsync(
                    $"""
                     INSERT INTO elarion_journal_workers (id, node, consumers, started_on, counts_from, silent_from, lease_until)
                     SELECT {id}, 'ghost', consumers, {begin}, {begin.AddSeconds(5)}, {begin.AddSeconds(10)}, now() + interval '1 hour'
                     FROM elarion_journal_workers WHERE node <> 'ghost'
                     """, Ct);
            }

        node.Worker.Reassign("");
        await node.AppendAsync([.. Enumerable.Range(1, 100).Select(static number => new OrderPaid($"k{number}", number))]);
        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal(64, node.Worker.SliceCount);
    }

    [Fact]
    public async Task Spec0113_FR010_FR012_AWorkerThatDied_IsReplaced_AndItsHalfDoneCallCountsNothing() {
        await using var first = await fixture.StartAsync();
        first.Options.LeaseDuration = TimeSpan.FromSeconds(1);
        await first.StopAsync();
        using var release = new Gate();
        first.Script.Behavior = async call => {
            // Before its writes: a process that is gone holds no row that the next one waits for, and this one is not gone.
            await release.Opened;
            return await JournalNode.WriteAsync(call);
        };
        await first.StartAsync();
        await first.AppendAsync(JournalNode.Paid("a", 5));
        await first.WaitAsync(() => Task.FromResult(first.Script.Calls.Count >= 2));
        first.Worker.Crash();
        await using var second = await fixture.JoinAsync(first, false);
        second.Script.Behavior = JournalNode.WriteAsync;
        await second.StartAsync();
        await second.DoneAsync("order-state", "order-paid");
        release.Open();
        await first.StopAsync();
        Assert.Equal(Enumerable.Range(1, 5), second.Got("order-paid"));
        Assert.Equal((5, 5), (await first.Host.CountBusinessRowsAsync("order-state"), await first.Host.CountBusinessRowsAsync("order-paid")));
        // Alone at first, because the dead worker's call may have been the reason.
        Assert.Single(second.Script.Calls.First(static call => call.Consumer == "order-state").Numbers);
    }

    [Fact]
    public async Task Spec0113_FR012_ANodeThatCannotRenew_StopsItsCallsBeforeAnotherMayTakeThemOver() {
        await using var node = await fixture.StartAsync(start: false);
        node.Options.LeaseDuration = TimeSpan.FromSeconds(2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Script.Behavior = async call => {
            if (call.Consumer != "order-state" || stopped.Task.IsCompleted) return Result.Success();

            started.TrySetResult();
            try {
                await Task.Delay(Timeout.Infinite, call.Token);
            }
            catch (OperationCanceledException) {
                stopped.TrySetResult(Stopwatch.GetTimestamp());
                throw;
            }

            return Result.Success();
        };
        await node.StartAsync();
        await node.AppendAsync(new OrderPaid("a", 1));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var worker = await node.ValueAsync<Guid>(new SqlStatement($"SELECT id FROM elarion_journal_workers"));

        await using (var scope = node.Host.CreateScope())
            await PostgreSqlLeases.AssertRunStopsWithinTheLeaseAsync(scope, SqlStatement.Verbatim("elarion_journal_workers"), worker, stopped.Task, Ct);

        // The node starts anew and reads the entry again.
        await node.DoneAsync("order-state");
        Assert.Equal([1, 1], node.Got("order-state"));
    }

    [Fact]
    public async Task Spec0113_FR012_ANodeThatStartsAnew_CallsNothingForTheSlicesOfItsRegistrationBefore() {
        await using var node = await fixture.StartAsync(start: false);
        node.Options.LeaseDuration = TimeSpan.FromSeconds(1);
        await node.StartAsync();
        await node.WaitAsync(() => Task.FromResult(node.Worker.SliceCount > 0));
        var before = node.Worker.WorkerId("");

        // The loop has its slices and reads the new entry, while the renewal finds that the registration is gone.
        string database;
        await using (var scope = node.Host.CreateScope()) database = (await scope.Session.GetConnectionAsync(Ct)).Database;
        using var pause = new PauseBeforeEntries(database);
        using (SqlCommandListeners.Add(pause)) {
            await node.AppendAsync(new OrderPaid("a", 1));
            await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await using (var scope = node.Host.CreateScope())
                await scope.Session.ExecuteAsync($"DELETE FROM elarion_journal_workers WHERE id = {before}", Ct);
            await node.WaitAsync(() => Task.FromResult(node.Worker.WorkerId("") != before));
            pause.GoOn();
            await node.DoneAsync("order-state");
        }

        // A call for a slice of the registration before could not move its position, and the entry would come again.
        Assert.Equal([1], node.Got("order-state"));
    }

    [Fact]
    public async Task Spec0113_FR022_AnEntryThatKillsItsProcesses_IsDead_AndTheOthersGoOn() {
        await using var first = await fixture.StartAsync(start: false);
        await using var dead = new DeadNodes(fixture, first);
        await first.AppendAsync(new OrderPaid("poison", 1), new OrderPaid("poison", 2), new OrderPaid("fine", 3));
        for (var life = 0; life < 4; life++)
            await dead.LiveAndDieAsync(1, static call => Enumerable.Range(0, call.Numbers.Count).Any(i => call.Keys[i] == "poison" && call.Numbers[i] == 1));

        await using var last = await dead.NextAsync();
        await last.StartAsync();
        await last.WaitAsync(async () => await last.InfoAsync("order-state") is { End: 3, Behind: 0, Dead: 1, Waiting: 1 });
        Assert.Contains(3, last.Got("order-state", "fine").Concat(dead.Got("order-state", "fine")));
        Assert.DoesNotContain(1, last.Got("order-state", "poison"));
    }

    [Fact]
    public async Task Spec0113_FR022_AnEntryThatWaitedToRunAlone_WhenAnotherKilledTheProcess_IsNotDead() {
        await using var first = await fixture.StartAsync(start: false);
        await using var dead = new DeadNodes(fixture, first);
        await first.AppendAsync(new OrderPaid("poison", 1), new OrderPaid("fine", 2));
        // Both run when the first three processes die, so each may be the reason. From then on one waits for the other.
        for (var life = 0; life < 3; life++) await dead.LiveAndDieAsync(2, static _ => true);
        await dead.LiveAndDieAsync(1, static _ => true);

        await using var last = await dead.NextAsync();
        await last.StartAsync();
        await last.WaitAsync(async () => await last.InfoAsync("order-state") is { End: 2, Behind: 0, Waiting: 0 });
        Assert.Equal(1, (await last.InfoAsync("order-state")).Dead);
        Assert.Single(last.Got("order-state"));
    }

    [Fact]
    public async Task Spec0113_FR022_ANodeThatStopsInTheMiddleOfACall_CountsAsNoDeath() {
        await using var first = await fixture.StartAsync(start: false);
        await using var dead = new DeadNodes(fixture, first);
        await first.AppendAsync(new OrderPaid("a", 1));
        // From the first death on the entry runs alone, and a death would count.
        await dead.LiveAndDieAsync(1, static _ => true);
        for (var life = 0; life < 3; life++) {
            await using var stopped = await dead.NextAsync();
            var reached = new TaskCompletionSource();
            stopped.Script.Behavior = async call => {
                if (call.Consumer != "order-state") return Result.Success();

                reached.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Token);
                return Result.Success();
            };
            await stopped.StartAsync();
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await stopped.StopAsync();
        }

        await using var last = await dead.NextAsync();
        await last.StartAsync();
        await last.WaitAsync(async () => await last.InfoAsync("order-state") is { End: 1, Behind: 0, Waiting: 0 });
        Assert.Equal(0, (await last.InfoAsync("order-state")).Dead);
        Assert.Equal((1, 1), (last.Got("order-state").Single(), last.Script.Calls.Single(static call => call.Consumer == "order-state").Attempt));
    }

    [Fact]
    public async Task Spec0113_FR010_FR023_AResetInTheMiddleOfACall_TakesTheCallsWritesBack() {
        await using var node = await fixture.StartAsync();
        var reached = new TaskCompletionSource();
        using var go = new Gate();
        node.Script.Behavior = async call => {
            if (call.Consumer != "order-state") return Result.Success();

            await JournalNode.WriteAsync(call);
            if (reached.TrySetResult()) await go.Opened;
            return Result.Success();
        };
        await node.AppendAsync(JournalNode.Paid("a", 3));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await node.ControlAsync(static control => control.ResetAsync("order-state", JournalStart.Beginning, Ct));
        go.Open();
        await node.DoneAsync("order-state");
        Assert.Equal(3, await node.Host.CountBusinessRowsAsync("order-state"));
        Assert.Equal([1, 2, 3, 1, 2, 3], node.Got("order-state"));
    }

    [Fact]
    public async Task Spec0113_FR014_InARollingDeployment_AnOldNodesEntry_ReachesTheNewConsumer() {
        await using var old = await fixture.StartAsync(services: static services => {
            var known = services.Where(static service => (service.ImplementationInstance as JournalConsumerDescriptor)?.Name == "order-paid").ToArray();
            foreach (var service in known) services.Remove(service);
        });
        await old.AppendAsync(new OrderPaid("a", 1));
        await old.DoneAsync("order-state");
        await using var next = await fixture.JoinAsync(old);
        await next.WaitAsync(async () => await next.ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_consumers")) == 4);
        await old.AppendAsync(new OrderPaid("a", 2));
        await next.DoneAsync("order-paid");
        Assert.Empty(old.Got("order-paid"));
        Assert.Equal([2], next.Got("order-paid"));
        await old.WaitAsync(async () => !(await old.InfoAsync("order-paid")).IsConsumed);
    }

    [Fact]
    public async Task Spec0113_FR015_AnEntry_IsReadInItsTenant_AndABatchHoldsOneTenant() {
        await using var node = await fixture.StartAsync(start: false, services: static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        ConcurrentBag<(string? Tenant, string Numbers)> seen = [];
        node.Script.Behavior = call => {
            if (call.Consumer == "order-state")
                seen.Add((call.Services.GetRequiredService<ITenantContext>().TenantId, string.Join(',', call.Numbers)));
            return Task.FromResult<Result>(call.Consumer == "order-paid" ? AppError.BusinessRule("no") : Result.Success());
        };
        foreach (var (tenant, number) in new[] { ("acme", 1), ("acme", 2), ("globex", 3), (null, 4) }) {
            await using var scope = node.Host.CreateScope();
            using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
            await scope.Get<IJournal<OrderEntry>>().AppendAsync(new OrderPaid("same", number), Ct);
        }

        await node.StartAsync();
        await node.DoneAsync("order-state");
        Assert.Equal([(null, "4"), ("acme", "1,2"), ("globex", "3")], seen.Order());
        // A dead entry holds up the key of its tenant only, so the second entry of acme is the one that waits.
        await node.WaitAsync(async () => await node.InfoAsync("order-paid") is { End: 4, Behind: 0, Dead: 3, Waiting: 1 });
    }

    [Fact]
    public async Task Spec0113_FR003_ANameTwice_OrAConsumerOfNoJournal_RefusesTheHost() {
        await using var twice = await fixture.StartAsync(start: false, services: static services => services.AddSingleton(new JournalDescriptor { Name = "orders" }));
        Assert.Contains("Two journals have the name 'orders'", (await Assert.ThrowsAsync<InvalidOperationException>(twice.StartAsync)).Message);
    }

    /// <summary>
    /// What calls wait for until the test opens it, or ends: a call that nobody lets go on would keep its node from being
    /// disposed, and a test that failed would never end. Declare it after the node whose calls wait.
    /// </summary>
    private sealed class Gate : IDisposable {
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Opened => _opened.Task;

        public void Open() {
            _opened.TrySetResult();
        }

        public void Dispose() {
            Open();
        }
    }

    /// <summary>Holds up the loop of a node where it reads the entries of the slices it has, once.</summary>
    private sealed class PauseBeforeEntries(string database) : ISqlCommandListener, IDisposable {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _goOn = new();

        public Task Reached => _reached.Task;

        public void GoOn() {
            _goOn.Set();
        }

        public void OnCommand(DbCommand command) {
            if (command.Connection?.Database == database && command.CommandText.StartsWith("SELECT * FROM elarion_journal_entries", StringComparison.Ordinal)
                                                         && _reached.TrySetResult())
                _goOn.Wait(TimeSpan.FromSeconds(30));
        }

        public void Dispose() {
            _goOn.Set();
        }
    }

    /// <summary>Nodes on one database that live one after another and die in the middle of calls of <c>order-state</c>.</summary>
    private sealed class DeadNodes(JournalFixture fixture, JournalNode first) : IAsyncDisposable {
        private readonly List<JournalNode> _nodes = [];
        private readonly Gate _never = new();

        /// <summary>The next node, not started. A lease is short, so that the dead are replaced soon.</summary>
        public async Task<JournalNode> NextAsync() {
            var node = _nodes.Count == 0 ? first : await fixture.JoinAsync(first, false);
            node.Options.LeaseDuration = TimeSpan.FromMilliseconds(800);
            return node;
        }

        /// <summary>A node that dies as soon as <paramref name="calls"/> calls that <paramref name="kills"/> names run in it.</summary>
        public async Task LiveAndDieAsync(int calls, Func<JournalCall, bool> kills) {
            var node = await NextAsync();
            _nodes.Add(node);
            var running = 0;
            var killed = new TaskCompletionSource();
            node.Script.Behavior = async call => {
                if (call.Consumer != "order-state" || !kills(call)) return Result.Success();

                if (Interlocked.Increment(ref running) == calls) killed.TrySetResult();
                await _never.Opened;
                return Result.Success();
            };
            await node.StartAsync();
            await killed.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            node.Worker.Crash();
        }

        public IEnumerable<int> Got(string consumer, string key) {
            return _nodes.SelectMany(node => node.Got(consumer, key));
        }

        // The first one belongs to the test.
        public async ValueTask DisposeAsync() {
            _never.Dispose();
            foreach (var node in _nodes.Skip(1)) await node.DisposeAsync();
        }
    }
}

/// <summary>The journals of a host that keeps a store per tenant (spec 0113, FR-028).</summary>
public sealed class JournalTenantStoreTests(SqliteMigrationsFixture sqlite) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0113_FR028_UnderAStorePerTenant_AnEntryIsReadInTheStoreItWasAppendedIn() {
        var catalog = sqlite.CreateConnectionString();
        var directory = Path.Combine(Path.GetTempPath(), "elarion_tenant_journals_" + Guid.CreateVersion7().ToString("N"));
        await using var host = TenantHost.Create(services => {
            services.AddElarionTenantStores(SqliteTenantStores.In(catalog, directory));
            services.AddLogging();
            JournalSetup.Add(services);
        });
        await host.MigrateAsync(Ct);
        ConcurrentBag<(string Order, string? Tenant)> seen = [];
        var script = host.Services.GetRequiredService<JournalScript>();
        script.Behavior = call => {
            if (call.Consumer == "order-paid") seen.Add((call.Keys[0], call.Services.GetRequiredService<ITenantContext>().TenantId));
            return Task.FromResult(Result.Success());
        };
        foreach (var tenant in new[] { "acme", "globex" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        foreach (var (tenant, order) in new[] { ("acme", "wile"), ("globex", "hank"), (null, "own") }) {
            await using var scope = tenant is null ? host.Services.CreateAsyncScope() : host.Enter(tenant);
            await scope.ServiceProvider.GetRequiredService<IJournal<OrderEntry>>().AppendAsync(new OrderPaid(order, 1), Ct);
        }

        var worker = host.Services.GetRequiredService<Elarion.Journals.JournalWorker>();
        await worker.StartAsync(Ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (seen.Count < 3) await Task.Delay(20, limit.Token);
        await worker.StopAsync(CancellationToken.None);
        Assert.Equal([("hank", "globex"), ("own", null), ("wile", "acme")], seen.Order());
        await using var acme = host.Enter("acme");
        Assert.Equal(1, (await acme.ServiceProvider.GetRequiredService<IJournalControl>().ListAsync(Ct)).Single(static info => info.Name == "order-paid").End);
    }

    [Fact]
    public async Task Spec0124_FR013_UnderAStorePerTenant_AStreamReadsTheCallersStore() {
        var catalog = sqlite.CreateConnectionString();
        var directory = Path.Combine(Path.GetTempPath(), "elarion_tenant_streams_" + Guid.CreateVersion7().ToString("N"));
        await using var host = TenantHost.Create(services => {
            services.AddElarionTenantStores(SqliteTenantStores.In(catalog, directory));
            services.AddLogging();
            JournalSetup.Add(services);
        });
        await host.MigrateAsync(Ct);
        foreach (var tenant in new[] { "acme", "globex" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        string?[] callers = ["acme", "globex", null];
        var streams = callers.Select(async tenant => {
            await using var scope = tenant is null ? host.Services.CreateAsyncScope() : host.Enter(tenant);
            var read = await scope.ServiceProvider.GetRequiredService<IJournalReader<OrderEntry>>().ReadAsync(new JournalReadOptions { Key = "same" }, Ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            List<int> got = [];
            await foreach (var item in read.Value.WithCancellation(limit.Token)) {
                if (item.Value is null) await AppendAsync(tenant, callers.IndexOf(tenant) * 10);
                else if (got.Count == 0) await AppendAsync(tenant, item.Value.Number + 1);
                if (item.Value is { } entry) got.Add(entry.Number);
                if (got.Count == 2) break;
            }

            return got;
        }).ToArray();
        Assert.Equal([[0, 1], [10, 11], [20, 21]], await Task.WhenAll(streams));

        async Task AppendAsync(string? tenant, int number) {
            await using var scope = tenant is null ? host.Services.CreateAsyncScope() : host.Enter(tenant);
            await scope.ServiceProvider.GetRequiredService<IJournal<OrderEntry>>().AppendAsync(new OrderPaid("same", number), Ct);
        }
    }
}
