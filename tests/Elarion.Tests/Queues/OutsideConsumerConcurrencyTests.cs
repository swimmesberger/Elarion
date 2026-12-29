using System.Data;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>Expiry and consumers outside the application on PostgreSQL, with several transactions at once (spec 0142, SC-004).</summary>
[Trait("Category", "Integration")]
public sealed class OutsideConsumerConcurrencyTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0142_FR007_SC004_MessagesThatExpire_EndWhileOthersSend_WithoutADeadlock() {
        const int keys = 5_000;
        const int clients = 12;
        await using var first = await fixture.StartAsync(start: false);
        List<QueueTestHost> nodes = [first];
        for (var node = 1; node < 4; node++) nodes.Add(new QueueTestHost(fixture.CreatePeer(first.Host)));
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try {
            var upkeep = nodes.Select(node => Task.Run(async () => {
                while (!sending.IsCancellationRequested) await node.Host.Services.GetRequiredService<QueueWorker>().EndOverAsync();
            }, Ct)).ToArray();
            // A take of any key ends what expired too, in a transaction of the application's, which has no lock timeout to save it.
            var takers = nodes.Select((node, number) => Task.Run(async () => {
                var done = 0;
                while (!sending.IsCancellationRequested) {
                    await using var scope = node.Host.CreateScope();
                    var labels = scope.Get<IOutsideConsumer<LabelMessage>>();
                    var taken = await labels.TakeAsync($"taker{number}", new TakeOptions { Max = 2 }, Ct);
                    foreach (var one in taken)
                        if ((await labels.CompleteAsync(one.Id, $"taker{number}", Ct)).IsSuccess) done++;
                    await Task.Delay(5, Ct);
                }

                return done;
            }, Ct)).ToArray();
            var until = Stopwatch.StartNew();
            // Each transaction sends to several keys in an order of its own, which is what a deadlock with the upkeep would need.
            var sent = await Task.WhenAll(Enumerable.Range(0, clients).Select(client => Task.Run(async () => {
                var random = new Random(client);
                var count = 0;
                while (until.Elapsed < TimeSpan.FromSeconds(12)) {
                    await using var scope = nodes[client % nodes.Count].Host.CreateScope();
                    await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
                    // The keys of one transaction ascend, so that two senders cannot deadlock with each other.
                    foreach (var key in Enumerable.Range(0, 10).Select(_ => random.Next(keys)).Distinct().Order())
                        await scope.Get<IQueue<LabelMessage>>().EnqueueAsync(new LabelMessage($"p{key:D5}", ++count),
                            new EnqueueOptions { ExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1) }, Ct);

                    await unit.CommitAsync(Ct);
                }

                return count;
            }, Ct)));

            Assert.True(sent.Sum() > 1_000, $"Only {sent.Sum()} messages were sent.");
            await first.WaitAsync(async () => await first.Host.ScalarAsync<long>(
                "SELECT count(*) FROM elarion_queue_messages WHERE name = 'tests.labels'") == 0);
            await sending.CancelAsync();
            await Task.WhenAll(upkeep);
            var done = (await Task.WhenAll(takers)).Sum();
            Assert.Equal(sent.Sum() - done, await first.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages WHERE name = 'tests.labels.dead'"));
            Assert.Equal(0, await first.Host.ScalarAsync<long>("SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()"));
        }
        finally {
            await sending.CancelAsync();
            foreach (var node in nodes.Skip(1)) await node.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    public async Task Spec0142_FR011_ConsumersThatTakeAtOnce_NeverHaveTwoOfOneKey_NorOneMessageTwice(IsolationLevel level) {
        await using var test = await fixture.StartAsync(start: false);
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueue<ScanMessage>>().EnqueueManyAsync([.. Enumerable.Range(0, 200).Select(static n => new ScanMessage(n % 20, n))], Ct);
        var running = new int[20];
        var done = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(consumer => Task.Run(async () => {
            while (Volatile.Read(ref done) < 200) {
                IReadOnlyList<TakenMessage<ScanMessage>> taken;
                await using (var scope = test.Host.CreateScope()) {
                    await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions { IsolationLevel = level }, Ct);
                    try {
                        taken = await scope.Get<IOutsideConsumer<ScanMessage>>().TakeAsync($"c{consumer}", new TakeOptions { Max = 3 }, Ct);
                        await unit.CommitAsync(Ct);
                    }
                    catch (Npgsql.PostgresException ex) when (ex.SqlState == "40001") {
                        continue;
                    }
                }

                foreach (var one in taken) Assert.Equal(1, Interlocked.Increment(ref running[one.Message.Scanner]));
                foreach (var one in taken) {
                    await using var scope = test.Host.CreateScope();
                    Interlocked.Decrement(ref running[one.Message.Scanner]);
                    Assert.True((await scope.Get<IOutsideConsumer<ScanMessage>>().CompleteAsync(one.Id, $"c{consumer}", Ct)).IsSuccess);
                    Interlocked.Increment(ref done);
                }
            }
        }, Ct)));

        Assert.Equal(200, done);
        Assert.Equal(0, await test.CountAsync("waiting", "running", "blocked", "dead"));
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0142_FR015_FR022_AReport_CommitsWithWhatTheOperationWrote(StoreHost kind) {
        await using var test = await fixture.StartAsync(kind, false);
        var id = (await test.SendAsync(new LabelMessage("p", 1))).Id;
        foreach (var commits in new[] { false, true }) {
            await using var scope = test.Host.CreateScope();
            await using (var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                if (!commits) Assert.Single(await scope.Get<IOutsideConsumer<LabelMessage>>().TakeAsync("p", ct: Ct));
                await unit.CommitAsync(Ct);
            }

            await using var report = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync("printed", Ct);
            Assert.True((await scope.Get<IOutsideConsumer<LabelMessage>>().CompleteAsync(id, "p", Ct)).IsSuccess);
            if (commits) await report.CommitAsync(Ct);
        }

        Assert.Equal((1, 0), (await test.Host.CountBusinessRowsAsync("printed"), await test.CountAsync("waiting", "running")));
    }

    // The take holds what expired of one key and would wait for the send of the other, which waits for the first.
    [Fact]
    public async Task Spec0142_FR007_ATakeOfAnyKey_WaitsForNoSender_WhereOneOfAKeyWaits() {
        await using var test = await fixture.StartAsync(start: false);
        await test.SendAsync(new SyncMessage("lost", 1));
        await using (var scope = test.Host.CreateScope())
            Assert.Single(await scope.Get<IOutsideConsumer<SyncMessage>>().TakeAsync("a", new TakeOptions { Key = "lost" }, Ct));
        await test.SendAsync(new SyncMessage("expired", 1));
        await test.Host.ScalarAsync<int>("""
            WITH u AS (UPDATE elarion_queue_messages SET taken_until = CASE WHEN state = 'running' THEN now() - interval '1 s' END,
                expires_on_utc = CASE WHEN state = 'waiting' THEN now() - interval '1 s' END RETURNING 1) SELECT 1 FROM u LIMIT 1
            """);
        await using var sender = test.Host.CreateScope();
        await using var open = await sender.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await sender.Get<IQueue<SyncMessage>>().EnqueueAsync(new SyncMessage("lost", 2), Ct);

        await using (var scope = test.Host.CreateScope())
            Assert.Empty(await scope.Get<IOutsideConsumer<SyncMessage>>().TakeAsync("b", ct: Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct));
        await sender.Get<IQueue<SyncMessage>>().EnqueueAsync(new SyncMessage("expired", 2), Ct);
        await open.CommitAsync(Ct);

        Assert.Equal((2, 1), (await test.CountAsync("waiting"), await test.CountAsync("running")));
    }

    // A layer cancels a message in the transaction in which it sends another one of the key.
    [Fact]
    public async Task Spec0142_FR020_ACancel_AndASenderOfTheKeyThatCancelsTheSame_DoNotDeadlock() {
        await using var test = await fixture.StartAsync(start: false);
        var id = (await test.SendAsync(new LabelMessage("k", 1))).Id;
        await using var sender = test.Host.CreateScope();
        await using var open = await sender.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await sender.Get<IQueue<LabelMessage>>().EnqueueAsync(new LabelMessage("k", 2), Ct);
        var cancel = Task.Run(async () => {
            await using var scope = test.Host.CreateScope();
            return await scope.Get<IQueueStore>().CancelAsync(id, Ct);
        }, Ct);
        await test.WaitAsync(async () => await test.Host.ScalarAsync<long>(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory'") == 1);

        Assert.Equal(MessageChange.Made, await sender.Get<IQueueStore>().CancelWaitingAsync(id, Ct));
        await open.CommitAsync(Ct);

        Assert.Equal(MessageChange.NotApplicable, await cancel);
        Assert.Equal(1, await test.CountAsync("waiting"));
    }

    [Fact]
    public async Task Spec0142_FR019_OnOneDatabase_ATenantTakesItsOwn_AndALayerNamesTheTenantInTheSystemScope() {
        await using var test = await fixture.StartAsync(start: false, services: static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        await using (var scope = test.Host.CreateScope()) {
            var tenant = scope.Get<ITenantContext>();
            var store = scope.Get<IQueueStore>();
            using (tenant.SystemScope()) await store.EnqueueAsync(Label("acme"), Ct);
            using (tenant.Scope("beta")) {
                await store.EnqueueAsync(Label(null), Ct);
                await Assert.ThrowsAsync<ArgumentException>(async () => await store.EnqueueAsync(Label("acme"), Ct));
            }
        }

        foreach (var name in new[] { "acme", "beta", "gamma" }) {
            await using var scope = test.Host.CreateScope();
            using var inTenant = scope.Get<ITenantContext>().Scope(name);
            var labels = scope.Get<IOutsideConsumer<LabelMessage>>();
            Assert.Equal(name == "gamma" ? 0 : 1, (await labels.TakeAsync("p", new TakeOptions { Max = 5 }, Ct)).Count);
        }

        static StoredMessage Label(string? tenant) {
            return new StoredMessage { Id = Guid.CreateVersion7(), Name = "tests.labels", Body = """{"printer":"p","number":1}""", TenantId = tenant };
        }
    }

    [Fact]
    public async Task Spec0142_FR004_AnExpiredMessage_IsCountedWithItsOutcome_AndATakenOneAsStarted() {
        await using var test = await fixture.StartAsync(start: false);
        using var metrics = new MeterCollector(QueueTelemetry.MeterName);
        foreach (var number in new[] { 1, 2 }) await test.SendAsync(new BuildMessage("counted", number));
        await test.Host.ScalarAsync<int>("""
            WITH u AS (UPDATE elarion_queue_messages SET expires_on_utc = now() - interval '1 s' WHERE body LIKE '%1%' RETURNING 1) SELECT 1 FROM u
            """);

        await using (var scope = test.Host.CreateScope())
            Assert.Single(await scope.Get<IOutsideConsumer<BuildMessage>>().TakeAsync("m", new TakeOptions { Max = 5 }, Ct));

        Assert.Equal((1, 1), (Sum("elarion.queues.ended", "expired"), Sum("elarion.queues.started")));

        long Sum(string instrument, string? outcome = null) {
            return metrics.Measurements.Where(m => m.InstrumentName == instrument && m.HasTag(QueueTelemetry.QueueTag, "tests.builds")
                                                   && (outcome is null || m.HasTag(QueueTelemetry.OutcomeTag, outcome)))
                .Sum(static m => Convert.ToInt64(m.Value));
        }
    }

    [Fact]
    public async Task Spec0142_FR010_FR013_ATakeAndAReport_WaitForNoSenderOfTheKey_AndSkipIt() {
        await using var test = await fixture.StartAsync(start: false);
        await test.SendAsync(new LabelMessage("busy", 1), DateTimeOffset.UtcNow);
        await test.Host.ScalarAsync<int>("WITH u AS (UPDATE elarion_queue_messages SET expires_on_utc = now() - interval '1 s' RETURNING 1) SELECT 1 FROM u");
        await using var sender = test.Host.CreateScope();
        await using var open = await sender.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await sender.Get<IQueue<LabelMessage>>().EnqueueAsync(new LabelMessage("busy", 2), Ct);

        var watch = Stopwatch.StartNew();
        await using (var scope = test.Host.CreateScope())
            Assert.Empty(await scope.Get<IOutsideConsumer<LabelMessage>>().TakeAsync("p", new TakeOptions { Key = "busy" }, Ct));
        await test.Host.Services.GetRequiredService<QueueWorker>().EndOverAsync();
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));

        await open.CommitAsync(Ct);
        await using (var scope = test.Host.CreateScope())
            Assert.Equal(2, Assert.Single(await scope.Get<IOutsideConsumer<LabelMessage>>().TakeAsync("p", new TakeOptions { Key = "busy" }, Ct)).Message.Number);
    }

    [Fact]
    public async Task Spec0142_FR003_FR016_TheWorker_EndsWhatIsOver_WithinThirtySeconds() {
        await using var test = await fixture.StartAsync();
        await using (var scope = test.Host.CreateScope()) {
            var queue = scope.Get<IQueue<LabelMessage>>();
            await queue.EnqueueAsync(new LabelMessage("lost", 1), Ct);
            Assert.Single(await scope.Get<IOutsideConsumer<LabelMessage>>().TakeAsync("p", new TakeOptions { For = TimeSpan.FromSeconds(1) }, Ct));
            await queue.EnqueueAsync(new LabelMessage("late", 2), new EnqueueOptions { ExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1) }, Ct);
        }

        await test.WaitAsync(async () => await test.Host.ScalarAsync<long>(
            "SELECT count(*) FROM elarion_queue_messages WHERE name = 'tests.labels' AND state = 'waiting' AND losses = 1") == 1
            && test.Script.Calls.Any(static call => call is { Consumer: "labels.dead", Tag: QueueErrors.Expired }));
    }

    [Fact]
    public async Task Spec0142_FR026_OneTransaction_SendsInOrderToFiveThousandKeys() {
        await using var test = await fixture.StartAsync(start: false);
        await using (var scope = test.Host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IQueue<LabelMessage>>().EnqueueManyAsync([.. Enumerable.Range(0, 5_000).Select(static n => new LabelMessage($"p{n}", n))], Ct);
            await unit.CommitAsync(Ct);
        }

        Assert.Equal(5_000, await test.CountAsync("waiting"));
    }

    // Without statistics PostgreSQL expects one row of any equality, so the index of the running messages costs what the primary
    // key does, and it has no column for a consumer outside: each of these read every message that ran.
    [Fact]
    public async Task EachReport_ReadsOnlyTheMessageItIsAbout_WhileTheTableHasNoStatistics() {
        const string table = "elarion_queue_messages";
        const string me = "printer";
        await using var host = await fixture.StartAsync(start: false);
        string[] reports = ["extend", "complete", "retry", "postpone", "die"];
        foreach (var report in reports) await host.SendAsync(new LabelMessage(report, 1));
        await using var scope = host.Host.CreateScope();
        await scope.Session.ExecuteAsync(SqlStatement.Verbatim(
            """
            ALTER TABLE elarion_queue_messages SET (autovacuum_enabled = false);
            INSERT INTO elarion_queue_messages (id, name, queue, body, state, due_on_utc, attempt, losses, enqueued_on_utc, key,
                order_continues, one_waiting, started_on_utc, taken_by, taken_until)
            SELECT gen_random_uuid(), name, queue, body, 'running', due_on_utc, 1, 0, enqueued_on_utc, 'other-' || n,
                order_continues, one_waiting, now(), 'other-' || n, now() + interval '1 hour'
            FROM (SELECT * FROM elarion_queue_messages LIMIT 1) m, generate_series(1, 1000) n;
            """), Ct);
        await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var labels = scope.Get<IOutsideConsumer<LabelMessage>>();

        var read = new Dictionary<string, long>();
        foreach (var report in reports) {
            var id = Assert.Single(await labels.TakeAsync(me, new TakeOptions { Key = report }, Ct)).Id;
            read[report] = await RowsRead.OfAsync(scope.Session, table, async () => Assert.True((report switch {
                "extend" => await labels.ExtendAsync(id, me, TimeSpan.FromMinutes(1), Ct),
                "complete" => await labels.CompleteAsync(id, me, Ct),
                "retry" => await labels.FailAsync(id, me, AppError.Internal("busy"), Ct),
                "postpone" => await labels.FailAsync(id, me, AppError.RetryAfter(TimeSpan.FromMinutes(1), "warm"), Ct),
                _ => await labels.FailAsync(id, me, AppError.BusinessRule("no such label"), Ct)
            }).IsSuccess));
        }

        await RowsRead.AssertNoStatisticsAsync(scope.Session, table);
        Assert.All(read, static report => Assert.InRange(report.Value, 1, 20));
    }
}

/// <summary>What a host says when its consumers do not fit, and that every call of the registration counts.</summary>
public sealed class OutsideConsumerRegistrationTests {
    [Fact]
    public void Spec0142_FR018_AConsumerOutside_SharesNoQueueWithAHandler_AndADescriptorSaysWhichItIs() {
        var outside = new QueueHandlerDescriptor { Name = "a", Outside = true };
        var handled = new QueueHandlerDescriptor {
            Name = "b", OpenAsync = static (_, messages, _) => new ValueTask<object>(messages), DispatchAsync = static (_, _, _) => new ValueTask<AppError?>()
        };

        var catalog = new QueueCatalog([outside, handled], []);
        Assert.Equal(["b"], catalog.Names);
        Assert.Equal(["a"], catalog.OutsideNames);
        Assert.Contains("shares the queue", Refused(outside with { Queues = ["b"] }, handled));
        Assert.Contains("OpenAsync", Refused(new QueueHandlerDescriptor { Name = "c" }));
        Assert.Contains("OpenAsync", Refused(handled with { Outside = true }));
        Assert.Contains("BatchSize", Refused(outside with { BatchSize = 2 }));

        static string Refused(params QueueHandlerDescriptor[] descriptors) {
            return Assert.Throws<InvalidOperationException>(() => new QueueCatalog(descriptors, [])).Message;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheHostsOptions_Count_WhetherALayerAddedTheQueuesBeforeOrAfterIt(bool layerFirst) {
        var services = new ServiceCollection();
        if (layerFirst) services.AddElarionQueues();
        services.AddElarionQueues(configure: static options => options.RunWorker = false);
        if (!layerFirst) services.AddElarionQueues();

        Assert.False(RunsWorker());
        Assert.Single(services, static service => service.ServiceType == typeof(IQueueStore));
        Assert.Single(services, static service => service.ServiceType == typeof(QueueWorker));

        services.AddElarionQueues(configure: static options => options.RunWorker = true);
        Assert.True(RunsWorker());

        bool RunsWorker() {
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<QueuesOptions>>().Value.RunWorker;
        }
    }
}
