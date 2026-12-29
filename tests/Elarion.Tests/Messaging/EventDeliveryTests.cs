using System.Collections.Concurrent;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Journals;
using Elarion.Messaging;
using Elarion.Messaging.Journals;
using Elarion.Pipeline;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Events;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Elarion.Tests.Pipeline.ConcurrencyFailureClassifierTests;

namespace Elarion.Tests.Messaging;

[Trait("Category", "Integration")]
public sealed class PostgreSqlEventDeliveryTests(PostgreSqlEventFixture fixture) : EventDeliveryTests(fixture), IClassFixture<PostgreSqlEventFixture>;

public sealed class SqliteEventDeliveryTests(SqliteEventFixture fixture) : EventDeliveryTests(fixture), IClassFixture<SqliteEventFixture>;

/// <summary>
/// The durable integration events (spec 0127), with the consumers and pipelines the build writes for a module.
/// </summary>
public abstract class EventDeliveryTests(IEventFixture fixture) {
    private const string ProjectOrderName = "events.Elarion.Tests.Events.ProjectOrder";
    private const string ShipOrderName = "events.Elarion.Tests.Events.ShipOrder";
    private const string OrderMailsName = "events.Elarion.Tests.Events.OrderMails.OnPlaced";
    private const string BookPaymentName = "orders.bookPayment";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Publishing ----

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0127_FR001_APublish_WritesOneEntryWithItsTransaction_AndEveryConsumerGetsIt(StoreHost kind) {
        await using var node = await fixture.StartAsync(kind, false);
        foreach (var (tag, commit) in new[] { ("undone", false), ("done", true) }) {
            await using var scope = node.Host.CreateScope();
            await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(tag, Ct);
            await scope.Get<IIntegrationEventBus>().PublishAsync(new OrderPlaced(tag, 7), Ct);
            if (commit) await unit.CommitAsync(Ct);
        }

        Assert.Equal(1, await node.ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_inbox")));
        await node.StartAsync();
        await node.DoneAsync();

        Assert.Empty(node.Script.CallsOf("undone"));
        var calls = node.Script.CallsOf("done");
        Assert.Equal([nameof(OrderMails), nameof(ProjectOrder), nameof(ShipOrder)], calls.Select(static call => call.Consumer).Order());
        Assert.All(calls, static call => Assert.Equal(new OrderPlaced("done", 7), call.Event));
        Assert.Empty(await node.DeliveriesAsync());
    }

    [Fact]
    public async Task Spec0127_FR001_ATransactionThatRunsAgain_PublishesOnce_AndNoEventIsRefused() {
        await using var node = await fixture.StartAsync();
        await using (var scope = node.Host.CreateScope()) {
            var handler = new PublishingHandler(scope);
            var pipeline = new TransactionDecorator<PublishCommand, Result<string>>(
                handler, scope.UnitOfWork, [], [], options: new TransactionOptions { RetryDelay = TimeSpan.Zero });
            Assert.True((await pipeline.HandleAsync(new PublishCommand(), Ct)).IsSuccess);
            Assert.Equal(2, handler.Runs);
            await Assert.ThrowsAsync<ArgumentNullException>(() => scope.Get<IIntegrationEventBus>().PublishAsync<OrderPaid>(null!, Ct).AsTask());
        }

        // One nobody consumes is written too: a consumer may come later.
        await node.PublishAsync(new OrderIgnored("a"));
        await node.DoneAsync();
        Assert.Single(node.Script.CallsOf("again"));
        Assert.Equal(["Elarion.Tests.Events.OrderIgnored", "order-paid"], await NamesAsync(node));
    }

    [Fact]
    public async Task Spec0127_FR002_AnEvent_IsStoredUnderItsDeclaredName_AndReadUnderAFormerOne() {
        await using var node = await fixture.StartAsync(start: false);
        await node.PublishAsync(new OrderPaid("a"));
        await using (var scope = node.Host.CreateScope())
            await scope.Session.ExecuteAsync($"UPDATE elarion_journal_inbox SET name = 'paid' WHERE name = 'order-paid'", Ct);
        await node.StartAsync();
        await node.DoneAsync();
        Assert.Single(node.Script.CallsOf(nameof(BookPayment), "a"));
    }

    [Fact]
    public async Task Spec0127_FR002_TwoConsumedEventsOfOneName_RefuseTheStart() {
        var paid = Consumer<OrderPaid>("one");
        var error = Assert.Throws<InvalidOperationException>(() => new EventCatalog([paid, Consumer<AlsoPaid>("two")], []));
        Assert.Contains("'order-paid'", error.Message);
        Assert.Contains(nameof(AlsoPaid), error.Message);
        // Two consumers of one event are none, nor is a consumer of domain events.
        Assert.Equal(2, new EventCatalog([paid, Consumer<OrderPaid>("two"), Consumer<AlsoPaid>("three") with { Plane = EventPlane.Domain }], []).Consumers.Count);
        Assert.Throws<InvalidOperationException>(() => new EventCatalog([Consumer<OrderPaid>("")], []));
        await Task.CompletedTask;
    }

    // ---- Consumers ----

    [Fact]
    public async Task Spec0127_FR003_AConsumerAnOldBuildDoesNotKnow_GetsWhatThatBuildPublishes() {
        await using var old = await fixture.StartAsync(services: static services => EventSetup.Change(services, BookPaymentName, static _ => null));
        await old.PublishAsync(new OrderPaid("before"));
        await old.DoneAsync();
        await using var node = await fixture.JoinAsync(old);
        await node.WaitAsync(async () => {
            await using var scope = node.Host.CreateScope();
            return (await scope.Get<IJournalControl>().ListAsync(Ct)).Any(static info => info.Name == BookPaymentName);
        });
        await old.PublishAsync(new OrderPaid("after"));
        await old.PublishAsync(new OrderPlaced("both", 1));
        await node.DoneAsync();

        Assert.Empty(old.Script.CallsOf(nameof(BookPayment), "after"));
        Assert.Single(node.Script.CallsOf(nameof(BookPayment), "after"));
        // It starts at the end: what was published before nobody knew it is not its.
        Assert.Empty(node.Script.CallsOf("before"));
        Assert.Equal(3, old.Script.CallsOf("both").Count + node.Script.CallsOf("both").Count);
    }

    [Fact]
    public async Task Spec0127_FR004_AConsumerThatFails_WaitsAlone_AndItsErrorSaysWhetherItIsTriedAgain() {
        await using var node = await fixture.StartAsync();
        node.Script.Behavior = call => Task.FromResult(call.Consumer switch {
            nameof(ProjectOrder) when node.Script.CallsOf(nameof(ProjectOrder), "a").Count < 3 => Result.Failure(AppError.Internal("busy", "test.busy")),
            nameof(OrderMails) => Result.Failure(AppError.NotFound("no such order", "test.gone")),
            _ => Result.Success()
        });
        await node.PublishAsync(new OrderPlaced("a", 1));
        await node.DoneAsync();

        Assert.Single(node.Script.CallsOf(nameof(ShipOrder), "a"));
        Assert.Equal(3, node.Script.CallsOf(nameof(ProjectOrder), "a").Count);
        // An error a retry cannot heal ends the delivery, and an operator sends it again.
        var dead = Assert.Single(await node.DeliveriesAsync());
        Assert.Equal(("event:" + OrderMailsName, "events", 1, "test.gone"), (dead.Name, dead.Queue, dead.Attempts, dead.Error?.Code));
        node.Script.Behavior = static _ => Task.FromResult(Result.Success());
        await using (var scope = node.Host.CreateScope()) await scope.Get<IQueueStore>().RetryAsync(dead.Id, Ct);
        await node.WaitAsync(async () => (await node.DeliveriesAsync()).Count == 0);
        Assert.Equal(2, node.Script.CallsOf(nameof(OrderMails), "a").Count);
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0127_FR004_AHandlersTransaction_EndsItsDelivery_SoACrashAfterItRunsNothingAgain(StoreHost kind) {
        await using var node = await fixture.StartAsync(kind);
        // The process dies while the consumer runs: what its own transaction commits still counts, and no worker writes an end.
        node.Script.Behavior = async call => {
            await WriteRowAsync(kind, call);
            node.Crash();
            return Result.Success();
        };
        await node.PublishAsync(new OrderTicked("a"));
        await node.WaitAsync(async () => node.Script.CallsOf("a").Count > 0 && (await node.DeliveriesAsync()).Count == 0);
        Assert.Equal(1, await node.Host.CountBusinessRowsAsync("a"));
        Assert.Single(node.Script.CallsOf("a"));
    }

    [Fact]
    public async Task Spec0127_FR004_AFailedHandler_RollsBackWhatItWrote() {
        await using var node = await fixture.StartAsync();
        node.Script.Behavior = static async call => {
            await WriteRowAsync(StoreHost.Sql, call);
            return Result.Failure(AppError.NotFound("gone", "test.gone"));
        };
        await node.PublishAsync(new OrderPaid("a"));
        await node.DeliveryAsync(BookPaymentName, static info => info.State == MessageState.Dead);
        Assert.Equal(0, await node.Host.CountBusinessRowsAsync("a"));
    }

    [Theory]
    [InlineData(nameof(ShipOrder))]
    [InlineData(nameof(OrderMails))]
    public async Task Spec0127_FR004_AConsumerWithoutATransaction_RunsAgain_WhenItsEndWasNotWritten(string consumer) {
        await using var node = await fixture.StartAsync(services: ShortLeases);
        node.Script.Behavior = call => {
            if (call.Consumer == consumer) node.Crash();
            return Task.FromResult(Result.Success());
        };
        await node.PublishAsync(new OrderPlaced("a", 1));
        await node.WaitAsync(() => Task.FromResult(node.Script.CallsOf(consumer, "a").Count == 1));
        await using var peer = await fixture.JoinAsync(node, services: ShortLeases);
        await peer.DoneAsync();
        Assert.Single(node.Script.CallsOf(consumer, "a"));
        Assert.Single(peer.Script.CallsOf(consumer, "a"));
    }

    // For a test that waits until the lease of a node is over: the queue's is 30 seconds by default.
    private static void ShortLeases(IServiceCollection services) {
        services.Configure<QueuesOptions>(static options => options.LeaseDuration = TimeSpan.FromSeconds(5));
        services.Configure<JournalsOptions>(static options => options.LeaseDuration = TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Spec0127_FR005_TheEventsId_IsTheSameForAllConsumers_AndTheMessagesId_TheConsumersOwn() {
        await using var node = await fixture.StartAsync(services: static services => services.AddElarionIdempotency());
        ConcurrentBag<(string Consumer, Guid Id, string? Key)> seen = [];
        node.Script.Behavior = call => {
            seen.Add((call.Consumer, call.Services.GetRequiredService<IMessageContext>().Id,
                call.Services.GetRequiredService<IIdempotencyKeyAccessor>().TryGetKey(out var key) ? key : null));
            return Task.FromResult(node.Script.CallsOf(call.Consumer, "a").Count == 1 ? Result.Failure(AppError.Internal("busy")) : Result.Success());
        };
        await node.PublishAsync(new OrderPlaced("a", 1));
        await node.DoneAsync();

        var contexts = node.Script.CallsOf(nameof(OrderMails), "a").Select(static call => call.Context!).ToArray();
        Assert.Equal(2, contexts.Length);
        Assert.Equal(contexts[0].MessageId, contexts[1].MessageId);
        Assert.Equal(contexts[0].CorrelationId, contexts[1].CorrelationId);
        Assert.Equal((EventPlane.Integration, new OrderPlaced("a", 1)), (contexts[0].Plane, contexts[0].Message));
        Assert.Equal(await node.ValueAsync<Guid>(new SqlStatement($"SELECT id FROM elarion_journal_entries")), contexts[0].MessageId);
        Assert.Equal(6, seen.Count);
        Assert.Equal(3, seen.Select(static call => call.Id).Distinct().Count());
        Assert.All(seen.GroupBy(static call => call.Consumer), static calls => Assert.Single(calls.Select(static call => call.Id).Distinct()));
        Assert.All(seen, static call => Assert.Equal(call.Id.ToString("N"), call.Key));
    }

    [Fact]
    public async Task Spec0127_FR006_TheQueueOfEvents_HasPlacesOfItsOwn_AndALimit() {
        await using var node = await fixture.StartAsync(start: false, services: static services => services.Configure<QueuesOptions>(static options => {
            options.MaxConcurrency = 1;
            options.ByName["events"] = new QueueOptions { PerNode = 2 };
        }));
        Assert.Equal(10, Assert.Single(node.Host.Services.GetRequiredService<QueueCatalog>().Queues, static queue => queue.Name == "events").OwnPlaces);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (running, most) = (0, 0);
        var counting = new Lock();
        node.Script.Behavior = async call => {
            lock (counting) most = Math.Max(most, ++running);
            await gate.Task.WaitAsync(call.Token);
            lock (counting) running--;
            return Result.Success();
        };
        for (var number = 0; number < 4; number++) await node.PublishAsync(new OrderPlaced("a", number));
        await node.StartAsync();
        // On SQLite the one writer is the first consumer's transaction.
        await node.WaitAsync(() => Task.FromResult(Volatile.Read(ref running) >= 1));
        gate.SetResult();
        await node.DoneAsync();
        Assert.Equal(12, node.Script.CallsOf("a").Count);
        Assert.InRange(most, 1, 2);
    }

    [Fact]
    public async Task Spec0127_FR007_ADeliveryToARole_RunsWhereTheRoleIsHeld_TheOthersAnywhere() {
        var lease = new MutableRoleLease { Role = "gateway" };
        await using var node = await fixture.StartAsync(services: services => {
            services.AddSingleton<IRoleLeaseRegistry>(new FakeRoleLeaseRegistry(lease));
            EventSetup.Change(services, ShipOrderName, static subscription => subscription with {
                ResolveDeliveryRole = static (_, @event) => ((OrderPlaced)@event).Number == 1 ? "gateway" : null
            });
        });
        await node.PublishAsync(new OrderPlaced("bound", 1));
        await node.PublishAsync(new OrderPlaced("free", 2));
        // Of the six deliveries, five have ended. Counting the calls would not do: a call is noted when its handler starts.
        await node.WaitAsync(async () => await node.SentOnAsync() && (await node.DeliveriesAsync()).Count == 1);
        Assert.Equal((3, 2), (node.Script.CallsOf("free").Count, node.Script.CallsOf("bound").Count));
        // Several polls find nothing they may start.
        await Task.Delay(200, Ct);
        var bound = Assert.Single(await node.DeliveriesAsync());
        Assert.Equal(("event:" + ShipOrderName, MessageState.Waiting, 0), (bound.Name, bound.State, bound.Attempts));

        lease.IsHeld = true;
        await node.DoneAsync();
        Assert.Single(node.Script.CallsOf(nameof(ShipOrder), "bound"));
    }

    [Fact]
    public async Task Spec0127_FR008_ADelivery_RunsInTheTenantOfThePublish_AndContinuesItsTrace() {
        using var listener = new ActivityListener {
            ShouldListenTo = static _ => true, Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        await using var node = await fixture.StartAsync(start: false, services: static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        ConcurrentDictionary<string, (string? Tenant, string? Trace)> seen = new();
        node.Script.Behavior = call => {
            seen[call.Event.Tag] = (call.Services.GetRequiredService<ITenantContext>().TenantId, Activity.Current?.TraceId.ToHexString());
            return Task.FromResult(Result.Success());
        };
        Dictionary<string, (string?, string?)> published = [];
        foreach (var (tag, tenant) in new[] { ("a", "acme"), ("b", null), ("c", "globex"), ("d", "acme") }) {
            using var publish = new Activity("publish").SetIdFormat(ActivityIdFormat.W3C).Start();
            await using var scope = node.Host.CreateScope();
            using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
            await scope.Get<IIntegrationEventBus>().PublishAsync(new OrderPaid(tag), Ct);
            published[tag] = (tenant, publish.TraceId.ToHexString());
        }

        // One reader sends them on together, and each still belongs to its own publish.
        await node.StartAsync();
        await node.DoneAsync();
        Assert.Equal(published, seen.OrderBy(static pair => pair.Key).ToDictionary(static pair => pair.Key, static pair => pair.Value));
    }

    [Fact]
    public async Task Spec0127_FR009_ARenamedConsumer_GoesOnWhereItWas_WithTheDeliveriesThatWait() {
        await using var old = await fixture.StartAsync(services: static services =>
            EventSetup.Change(services, BookPaymentName, static subscription => subscription with { Name = subscription.Aliases[0], Aliases = [] }));
        // Runs until its node stops, so it waits again.
        old.Script.Behavior = static async call => {
            if (call.Event.Tag == "waits") await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        };
        await old.PublishAsync(new OrderPaid("done"));
        await old.DoneAsync();
        await old.PublishAsync(new OrderPaid("waits"));
        await old.WaitAsync(() => Task.FromResult(old.Script.CallsOf("waits").Count > 0));
        // Before the journals' worker, which would wait 30 seconds for the SQLite file that the running handler holds.
        await old.Queues.StopAsync(CancellationToken.None);
        await old.StopAsync();
        await old.PublishAsync(new OrderPaid("unread"));

        await using var node = await fixture.JoinAsync(old);
        await node.DoneAsync();
        Assert.Equal(["unread", "waits"], node.Script.CallsOf(nameof(BookPayment), "unread").Concat(node.Script.CallsOf(nameof(BookPayment), "waits"))
            .Select(static call => call.Event.Tag));
        Assert.Empty(node.Script.CallsOf("done"));
    }

    [Fact]
    public async Task Spec0127_FR010_AnEventOfAJournal_ReachesConsumersOfEvents_AndReadersInOrder() {
        await using var node = await fixture.StartAsync(start: false);
        await node.PublishAsync(new ParcelPacked("a", 1));
        // As the type of the journal, and by the journal itself: it is the same entry.
        await node.PublishAsync<ParcelEvent>(new ParcelPacked("a", 2));
        await using (var scope = node.Host.CreateScope()) await scope.Get<IJournal<ParcelEvent>>().AppendAsync(new ParcelPacked("a", 3), Ct);
        await node.PublishAsync(new ParcelSent("a"));
        await node.StartAsync();
        await node.DoneAsync();

        Assert.Equal([1, 2, 3], node.Script.CallsOf(nameof(LabelParcel), "a").Select(static call => ((ParcelPacked)call.Event).Number).Order());
        Assert.Equal([new ParcelPacked("a", 1), new ParcelPacked("a", 2), new ParcelPacked("a", 3), new ParcelSent("a")],
            node.Script.CallsOf(nameof(ParcelHistory), "a").Select(static call => (ParcelEvent)call.Event));
        // A [ConsumeEvent] consumer takes one type.
        var parcels = node.Host.Services.GetServices<JournalDescriptor>();
        Assert.Contains("[ConsumeJournal]", Assert.Throws<InvalidOperationException>(() => new EventCatalog([Consumer<ParcelEvent>("all")], parcels)).Message);
    }

    [Fact]
    public async Task Spec0127_FR003_AConsumerThatReadsAgain_GetsEachEventAgain_ButNotOneThatIsStillThere() {
        await using var node = await fixture.StartAsync();
        node.Script.Behavior = static call => Task.FromResult(call.Event.Tag == "bad" ? Result.Failure(AppError.NotFound("gone")) : Result.Success());
        await node.PublishAsync(new OrderPaid("good"));
        await node.PublishAsync(new OrderPaid("bad"));
        await node.DoneAsync();
        Assert.Single(await node.DeliveriesAsync());

        await using (var scope = node.Host.CreateScope())
            Assert.True(await scope.Get<IJournalControl>().ResetAsync(BookPaymentName, JournalStart.Beginning, Ct));
        await node.WaitAsync(() => Task.FromResult(node.Script.CallsOf("good").Count == 2));
        await node.DoneAsync();
        Assert.Single(node.Script.CallsOf("bad"));
        Assert.Equal(MessageState.Dead, Assert.Single(await node.DeliveriesAsync()).State);
    }

    // ---- Composition ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0127_FR011_ItIsTheBusOfTheHost_UnlessTheHostNamesAnother(bool before) {
        await using var node = await fixture.StartAsync(start: false);
        await using (var scope = node.Host.CreateScope()) Assert.IsAssignableFrom<ITransactionalEventBus>(scope.Get<IIntegrationEventBus>());

        var services = new ServiceCollection();
        services.AddSingleton(Consumer<OrderPaid>("one"));
        if (before) services.AddElarionInMemoryEventBus();
        services.AddElarionDurableEvents();
        if (!before) services.AddElarionInMemoryEventBus();
        Assert.Equal("InMemoryIntegrationEventBus",
            Assert.Single(services, static service => service.ServiceType == typeof(IIntegrationEventBus)).ImplementationType!.Name);
        // And no reader waits for events that never come.
        await using var provider = services.BuildServiceProvider();
        Assert.Empty(provider.GetRequiredService<EventCatalog>().Consumers);
    }

    private static EventSubscriptionDescriptor Consumer<TEvent>(string name) {
        return new EventSubscriptionDescriptor {
            EventType = typeof(TEvent), Plane = EventPlane.Integration, ServiceType = typeof(TEvent), Name = name,
            InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
        };
    }

    private static async Task<IReadOnlyList<string>> NamesAsync(EventNode node) {
        await using var scope = node.Host.CreateScope();
        return await scope.Session.QueryValuesAsync<string>($"SELECT name FROM elarion_journal_entries ORDER BY name", Ct);
    }

    private static async Task WriteRowAsync(StoreHost kind, EventCall call) {
        var id = Guid.NewGuid().ToString("N");
        if (kind == StoreHost.EntityFrameworkCore) {
            var context = call.Services.GetRequiredService<StoreHostDbContext>();
            context.DemoRows.Add(new StoreDemoRow { Id = id, Tag = call.Event.Tag });
            await context.SaveChangesAsync(call.Token);
            return;
        }

        await call.Services.GetRequiredService<ISqlSession>()
            .ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({id}, {call.Event.Tag})", call.Token);
    }

    [JournalEntry("order-paid")]
    private sealed record AlsoPaid : IIntegrationEvent;

    private sealed record PublishCommand : ICommand;

    // Publishes in each run; the database aborts the first one after it.
    private sealed class PublishingHandler(StoreScope scope) : IHandler<PublishCommand, Result<string>> {
        public int Runs { get; private set; }

        public async ValueTask<Result<string>> HandleAsync(PublishCommand request, CancellationToken ct) {
            Runs++;
            await scope.WriteBusinessRowAsync("again", ct);
            await scope.Get<IIntegrationEventBus>().PublishAsync(new OrderPaid("again"), ct);
            return Runs == 1 ? throw Postgres(PostgresErrorCodes.SerializationFailure) : Result<string>.Success("done");
        }
    }
}

/// <summary>The events of a host that keeps a store per tenant (spec 0127, FR-013).</summary>
public sealed class EventTenantStoreTests(SqliteMigrationsFixture sqlite) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0127_FR013_UnderAStorePerTenant_AnEventIsDeliveredInTheStoreAndTheTenantOfItsPublish_WhateverAnotherStoreDoes() {
        var catalog = sqlite.CreateConnectionString();
        var directory = Path.Combine(Path.GetTempPath(), "elarion_tenant_events_" + Guid.CreateVersion7().ToString("N"));
        await using var host = TenantHost.Create(services => {
            services.AddElarionSqliteTenantStores(catalog, directory);
            services.AddLogging();
            EventSetup.Add(services);
        });
        await host.MigrateAsync(Ct);
        ConcurrentBag<(string Tag, string? Tenant)> seen = [];
        host.Services.GetRequiredService<EventScript>().Behavior = call => {
            seen.Add((call.Event.Tag, call.Services.GetRequiredService<ITenantContext>().TenantId));
            return Task.FromResult(Result.Success());
        };
        foreach (var tenant in new[] { "acme", "broken", "globex" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        // One store without its table fails at every read; the others are delivered.
        await using (var broken = host.Enter("broken"))
            await broken.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync($"DROP TABLE elarion_queue_messages", Ct);
        // In no tenant it is the application's own store.
        foreach (var (tenant, tag) in new[] { ("acme", "wile"), ("globex", "hank"), (null, "own") }) {
            await using var scope = tenant is null ? host.Services.CreateAsyncScope() : host.Enter(tenant);
            await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>().PublishAsync(new OrderPaid(tag), Ct);
        }

        var queues = host.Services.GetRequiredService<QueueWorker>();
        var journals = host.Services.GetRequiredService<Elarion.Journals.JournalWorker>();
        await queues.StartAsync(Ct);
        await journals.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => seen.Count >= 3);
        }
        finally {
            await journals.StopAsync(CancellationToken.None);
            await queues.StopAsync(CancellationToken.None);
        }

        Assert.Equal([("hank", "globex"), ("own", null), ("wile", "acme")], seen.Order());
    }
}
