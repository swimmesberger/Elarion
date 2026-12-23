using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Events;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static Elarion.Tests.Pipeline.ConcurrencyFailureClassifierTests;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The delivery of integration events as jobs (spec 0104, FR-001 to FR-009 and FR-013), with the consumers and pipelines
/// the build writes for a module.
/// </summary>
public abstract class EventDeliveryTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string ProjectOrderName = "events.Elarion.Tests.Events.ProjectOrder";
    private const string ShipOrderName = "events.Elarion.Tests.Events.ShipOrder";
    private const string OrderMailsName = "events.Elarion.Tests.Events.OrderMails.OnPlaced";
    private const string CountTickName = "events.Elarion.Tests.Events.CountTick";
    private const string BookPaymentName = "orders.bookPayment";

    private readonly EventScript _script = new();

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0104_FR001_APublish_WritesOneJobPerConsumer_WithTheUnitOfWork(StoreHost kind) {
        var node = await HostAsync(kind, Module);
        var tag = Tag();
        await using (var scope = node.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.WriteBusinessRowAsync(tag, Ct);
            await PublishAsync(scope, new OrderPlaced(tag, 7));
            await unit.CommitAsync(Ct);
        }

        var rows = await DeliveriesAsync(node);
        rows.Select(static row => row.Name).Should().BeEquivalentTo(ProjectOrderName, ShipOrderName, OrderMailsName);
        rows.Should().AllSatisfy(static row => {
            row.Queue.Should().Be("events");
            row.State.Should().Be(JobStates.Waiting);
            row.JobKey.Should().BeNull();
        });

        await node.StartWorkerAsync();
        await EndedAsync(node, 3);

        _script.CallsOf(tag).Select(static call => call.Consumer)
            .Should().BeEquivalentTo(nameof(ProjectOrder), nameof(ShipOrder), nameof(OrderMails));
        _script.CallsOf(tag).Should().AllSatisfy(call => call.Event.Should().Be(new OrderPlaced(tag, 7)));
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0104_FR001_APublishThatRollsBack_WritesNothing(StoreHost kind) {
        var node = await HostAsync(kind, Module);
        var tag = Tag();
        await using (var scope = node.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.WriteBusinessRowAsync(tag, Ct);
            await PublishAsync(scope, new OrderPlaced(tag, 1));
            await unit.RollbackAsync(Ct);
        }

        (await DeliveriesAsync(node)).Should().BeEmpty();
        (await node.CountBusinessRowsAsync(tag)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0104_FR001_ATransactionThatRunsAgain_PublishesOnce() {
        var node = await HostAsync(configure: Module);
        var tag = Tag();
        await using var scope = node.CreateScope();
        var handler = new PublishingHandler(scope, tag);
        var pipeline = new TransactionDecorator<PublishCommand, Result<string>>(
            handler, scope.UnitOfWork, [], [], options: new TransactionOptions { RetryDelay = TimeSpan.Zero });

        (await pipeline.HandleAsync(new PublishCommand(), Ct)).IsSuccess.Should().BeTrue();

        handler.Runs.Should().Be(2);
        (await DeliveriesAsync(node)).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0104_FR001_AnEventNobodyConsumes_WritesNothing_AndNoEventIsRefused() {
        var node = await HostAsync(configure: Module);

        await PublishAsync(node, new OrderIgnored(Tag()));
        await using var scope = node.CreateScope();
        var none = () => scope.Get<IIntegrationEventBus>().PublishAsync<OrderPaid>(null!, Ct).AsTask();

        await none.Should().ThrowAsync<ArgumentNullException>();
        (await DeliveriesAsync(node)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0104_FR002_AConsumerThatFails_WaitsAlone_AndItsErrorSaysWhetherItIsTriedAgain() {
        var node = await RunningHostAsync(configure: Module);
        var tag = Tag();
        _script.Behavior = static call => call.Consumer switch {
            nameof(ProjectOrder) => Task.FromResult(Result.Failure(AppError.Internal("busy", "test.busy"))),
            nameof(OrderMails) => Task.FromResult(Result.Failure(AppError.NotFound("no such order", "test.gone"))),
            _ => Task.FromResult(Result.Success())
        };

        await PublishAsync(node, new OrderPlaced(tag, 1));

        var ship = await RowOfAsync(node, ShipOrderName, JobStates.Succeeded);
        ship.Attempt.Should().Be(1);
        // An error a retry cannot heal ends the delivery, and an operator finds it among the failed jobs.
        var mail = await RowOfAsync(node, OrderMailsName, JobStates.Failed);
        mail.Attempt.Should().Be(1);
        (await node.GetAsync(mail.Id)).LastError!.Code.Should().Be("test.gone");
        // The other one waits for its next attempt.
        await Wait.UntilAsync(async () => (await node.GetAsync(await IdOfAsync(node, ProjectOrderName))).LastError is not null);
        var project = await RowOfAsync(node, ProjectOrderName, JobStates.Waiting);
        project.Failures.Should().Be(1);
        project.DueOnUtc.Should().BeAfter(DateTimeOffset.UtcNow.AddSeconds(-1));

        _script.Behavior = static _ => Task.FromResult(Result.Success());
        await using (var scope = node.CreateScope())
            (await scope.Get<IJobs>().RetryAsync(mail.Id, Ct)).Should().Be(JobRetryOutcome.Waiting);
        await node.WaitForStateAsync(mail.Id, JobState.Succeeded);
        _script.CallsOf(nameof(ShipOrder), tag).Should().ContainSingle();
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0104_FR003_AHandlersTransaction_EndsItsDelivery_SoACrashAfterItRunsNothingAgain(StoreHost kind) {
        var node = await RunningHostAsync(kind, Module);
        var tag = Tag();
        // The process dies while the consumers run: what their own transactions commit still counts, and no worker writes an end.
        _script.Behavior = async call => {
            await WriteRowAsync(kind, call);
            node.Crash();
            return Result.Success();
        };

        await PublishAsync(node, new OrderTicked(tag));
        await RowOfAsync(node, CountTickName, JobStates.Succeeded);

        (await node.CountBusinessRowsAsync(tag)).Should().Be(1);
        _script.CallsOf(tag).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0104_FR003_AFailedHandler_RollsBackWhatItWrote() {
        var node = await RunningHostAsync(configure: Module);
        var tag = Tag();
        _script.Behavior = async call => {
            await WriteRowAsync(StoreHost.Sql, call);
            return Result.Failure(AppError.NotFound("gone", "test.gone"));
        };

        await PublishAsync(node, new OrderPaid(tag));
        await RowOfAsync(node, BookPaymentName, JobStates.Failed);

        (await node.CountBusinessRowsAsync(tag)).Should().Be(0);
    }

    [Theory]
    [InlineData(nameof(ShipOrder), ShipOrderName)]
    [InlineData(nameof(OrderMails), OrderMailsName)]
    public async Task Spec0104_FR003_AConsumerWithoutATransaction_RunsAgain_WhenItsEndWasNotWritten(string consumer, string name) {
        var node = await RunningHostAsync(configure: Module);
        var tag = Tag();
        _script.Behavior = call => {
            if (call.Consumer == consumer && _script.CallsOf(consumer, tag).Count == 1) node.Crash();
            return Task.FromResult(Result.Success());
        };

        await PublishAsync(node, new OrderPlaced(tag, 1));
        await Wait.UntilAsync(() => _script.CallsOf(consumer, tag).Count == 1);
        await RunningPeerAsync(node, Module);

        var row = await RowOfAsync(node, name, JobStates.Succeeded);
        row.Attempt.Should().Be(2);
        _script.CallsOf(consumer, tag).Should().HaveCount(2);
    }

    [Fact]
    public async Task Spec0104_FR004_EveryDeliveryAndEveryAttempt_CarriesTheSameIds() {
        var node = await RunningHostAsync(configure: Module);
        var tag = Tag();
        _script.Behavior = call => Task.FromResult(_script.CallsOf(call.Consumer, tag).Count == 1 && call.Consumer == nameof(OrderMails)
            ? Result.Failure(AppError.NotFound("gone", "test.gone"))
            : Result.Success());

        await PublishAsync(node, new OrderPlaced(tag, 1));
        var mail = await RowOfAsync(node, OrderMailsName, JobStates.Failed);
        await using (var scope = node.CreateScope()) await scope.Get<IJobs>().RetryAsync(mail.Id, Ct);
        await node.WaitForStateAsync(mail.Id, JobState.Succeeded);

        var contexts = _script.CallsOf(nameof(OrderMails), tag).Select(static call => call.Context!).ToList();
        contexts.Should().HaveCount(2);
        contexts[0].MessageId.Should().NotBeNull().And.Be(contexts[1].MessageId);
        contexts[0].CorrelationId.Should().NotBeEmpty().And.Be(contexts[1].CorrelationId);
        contexts[0].Plane.Should().Be(EventPlane.Integration);
        contexts[0].Message.Should().Be(new OrderPlaced(tag, 1));
        // The deliveries of the other consumers store the same command, ids included.
        (await DeliveriesAsync(node)).Select(static row => row.Command).Distinct().Should().ContainSingle()
            .Which.Should().Contain(contexts[0].MessageId!.Value.ToString());
    }

    [Fact]
    public async Task Spec0104_FR004_AConsumerInTheHandlerForm_ReadsTheMessageIdAsItsIdempotencyKey() {
        var node = await RunningHostAsync(configure: services => {
            Module(services);
            services.AddElarionIdempotency();
        });
        var keys = new ConcurrentBag<string?>();
        _script.Behavior = call => {
            keys.Add(call.Services.GetRequiredService<IIdempotencyKeyAccessor>().TryGetKey(out var key) ? key : null);
            return Task.FromResult(Result.Success());
        };

        var tag = Tag();
        await PublishAsync(node, new OrderPlaced(tag, 1));
        await EndedAsync(node, 3);

        var messageId = _script.CallsOf(tag).Select(static call => call.Context?.MessageId).First(static id => id is not null);
        keys.Should().HaveCount(3).And.AllBe(messageId!.Value.ToString("N"));
    }

    [Fact]
    public async Task Spec0104_FR005_AnEvent_DoesNotWaitForAPlaceOfAJob() {
        var node = await RunningHostAsync(configure: services => {
            Module(services);
            services.Configure<JobsOptions>(static options => options.MaxConcurrentJobs = 1);
        });
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await node.EnqueueAsync(new NoTransactionJob(tag));
        await node.WaitForStateAsync(job.Id, JobState.Running);

        await PublishAsync(node, new OrderPaid(tag));

        await RowOfAsync(node, BookPaymentName, JobStates.Succeeded);
        (await node.GetAsync(job.Id)).State.Should().Be(JobState.Running);
        Script.Release(tag);
        await node.WaitForStateAsync(job.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0104_FR005_TheQueuesLimit_HoldsForEvents_AndWaitingEventsKeepNoJobFromStarting() {
        var node = await HostAsync(configure: services => {
            Module(services);
            services.Configure<JobsOptions>(static options => {
                options.MaxConcurrentJobs = 1;
                options.Queues["events"] = new JobQueueOptions { PerNode = 2 };
            });
        });
        var tag = Tag();
        var running = 0;
        var most = 0;
        _script.Behavior = async call => {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            await Script.GateAsync(tag, call.Token);
            Interlocked.Decrement(ref running);
            return Result.Success();
        };
        // Not in a transaction, whose write lock would keep the others from starting on SQLite.
        for (var number = 0; number < 6; number++) await PublishAsync(node, new OrderPlaced(tag, number));
        await node.StartWorkerAsync();
        await Wait.UntilAsync(() => Volatile.Read(ref running) >= (IsPostgreSql ? 2 : 1));

        if (IsPostgreSql) {
            var job = await node.EnqueueAsync(new PlainJob(Tag()));
            await node.WaitForStateAsync(job.Id, JobState.Succeeded);
        }

        node.Worker.CanStart("events").Should().Be(Volatile.Read(ref running) < 2);
        Script.Release(tag);
        await EndedAsync(node, 18);
        most.Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task Spec0104_FR005_ANodeWithoutAWorker_OnlyPublishes() {
        var node = await HostAsync(configure: services => {
            Module(services);
            services.RemoveAll<JobWorker>();
        });
        var tag = Tag();
        await PublishAsync(node, new OrderPaid(tag));

        await RunningPeerAsync(node, Module);

        await RowOfAsync(node, BookPaymentName, JobStates.Succeeded);
        _script.CallsOf(tag).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0104_FR006_ADeliveryUnderAFormerName_RunsInTheRenamedConsumer() {
        var node = await HostAsync(configure: Module);
        var tag = Tag();
        await PublishAsync(node, new OrderPaid(tag));
        await node.ExecuteAsync($"UPDATE elarion_jobs SET name = {"events.Elarion.Tests.Events.BookPaid"}");

        await node.StartWorkerAsync();
        await EndedAsync(node, 1);

        _script.CallsOf(nameof(BookPayment), tag).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0104_FR008_TheJobStoreIsTheBus_UnlessTheHostNamesAnother(bool before) {
        var node = await HostAsync(configure: Module);
        await using (var scope = node.CreateScope())
            scope.Get<IIntegrationEventBus>().Should().BeAssignableTo<IJobEventBus>();

        var services = new ServiceCollection();
        if (before) services.AddElarionInMemoryEventBus();
        services.AddElarionJobs();
        if (!before) services.AddElarionInMemoryEventBus();

        services.Where(static service => service.ServiceType == typeof(IIntegrationEventBus))
            .Should().ContainSingle().Which.ImplementationType!.Name.Should().Be("InMemoryIntegrationEventBus");
    }

    [Fact]
    public async Task Spec0104_FR013_ADeliveryToARole_RunsWhereTheRoleIsHeld_TheOthersAnywhere() {
        var lease = new MutableRoleLease { Role = "gateway" };
        var node = await RunningHostAsync(configure: services => {
            Module(services);
            services.AddSingleton<IRoleLeaseRegistry>(new FakeRoleLeaseRegistry(lease));
            for (var index = 0; index < services.Count; index++)
                if (services[index].ImplementationInstance is EventSubscriptionDescriptor { Name: ShipOrderName } subscription)
                    services[index] = ServiceDescriptor.Singleton(subscription with {
                        ResolveDeliveryRole = static (_, @event) => "gate" + (((OrderPlaced)@event).Number == 1 ? "way" : "")
                    });
        });
        var tag = Tag();

        await PublishAsync(node, new OrderPlaced(tag, 1));

        await RowOfAsync(node, ProjectOrderName, JobStates.Succeeded);
        await RowOfAsync(node, OrderMailsName, JobStates.Succeeded);
        var bound = await RowOfAsync(node, ShipOrderName, JobStates.Waiting);
        bound.Role.Should().Be("gateway");
        bound.Attempt.Should().Be(0);

        lease.IsHeld = true;
        await node.WaitForStateAsync(bound.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0104_FR002_ADelivery_RunsInTheTenantOfThePublish() {
        var node = await RunningHostAsync(configure: services => {
            Module(services);
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        var (inTenant, inNone) = (Tag(), Tag());
        var tenants = new ConcurrentDictionary<string, string>();
        _script.Behavior = call => {
            tenants[call.Event.Tag] = call.Services.GetRequiredService<ITenantContext>().TenantId ?? "none";
            return Task.FromResult(Result.Success());
        };

        await using (var scope = node.CreateScope()) {
            using (scope.Get<ITenantContext>().Scope("acme")) await PublishAsync(scope, new OrderPaid(inTenant));
            await PublishAsync(scope, new OrderPaid(inNone));
        }

        await EndedAsync(node, 2);
        (await DeliveriesAsync(node)).Select(static row => row.TenantId).Should().BeEquivalentTo("acme", null);
        tenants[inTenant].Should().Be("acme");
        tenants[inNone].Should().Be("none");
    }

    [Fact]
    public async Task Spec0104_FR002_ADelivery_ContinuesTheTraceOfThePublish() {
        using var listener = new ActivityListener {
            ShouldListenTo = static _ => true, Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        var node = await RunningHostAsync(configure: Module);
        var tag = Tag();
        var traces = new List<string?>();
        _script.Behavior = _ => {
            traces.Add(Activity.Current?.TraceId.ToHexString());
            return Task.FromResult(Result.Success());
        };

        using var publish = new Activity("publish").Start();
        await PublishAsync(node, new OrderPaid(tag));
        await EndedAsync(node, 1);

        traces.Should().Equal(publish.TraceId.ToHexString());
    }

    private void Module(IServiceCollection services) {
        services.AddSingleton(_script);
        EventTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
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

    private static async Task PublishAsync<TEvent>(JobTestHost node, TEvent @event) where TEvent : IIntegrationEvent {
        await using var scope = node.CreateScope();
        await PublishAsync(scope, @event);
    }

    private static ValueTask PublishAsync<TEvent>(StoreScope scope, TEvent @event) where TEvent : IIntegrationEvent {
        return scope.Get<IIntegrationEventBus>().PublishAsync(@event, Ct);
    }

    private static async Task<List<JobRow>> DeliveriesAsync(JobTestHost node) {
        await using var scope = node.CreateScope();
        return await scope.Session.QueryAsync<JobRow>(
            $"SELECT {JobStatements.Columns} FROM elarion_jobs WHERE queue = 'events' ORDER BY enqueued_on_utc, id", Ct);
    }

    private static async Task<Guid> IdOfAsync(JobTestHost node, string name) {
        return (await DeliveriesAsync(node)).Single(row => row.Name == name).Id;
    }

    // The one delivery stored under the name, once it is in the state.
    private static async Task<JobRow> RowOfAsync(JobTestHost node, string name, string state) {
        JobRow? found = null;
        await Wait.UntilAsync(async () => {
            found = (await DeliveriesAsync(node)).SingleOrDefault(row => row.Name == name);
            return found?.State == state;
        }, describe: () => $"{name} is {found?.State ?? "not there"} after {found?.Attempt} attempt(s): {found?.Error}");
        return found!;
    }

    private static Task EndedAsync(JobTestHost node, int count) {
        return Wait.UntilAsync(async () =>
            (await DeliveriesAsync(node)).Count(static row => row.State == JobStates.Succeeded) == count);
    }

    private static void InterlockedMax(ref int target, int value) {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    private sealed record PublishCommand : ICommand;

    // Writes a business row and publishes in each run; the database aborts the first run after both.
    private sealed class PublishingHandler(StoreScope scope, string tag) : IHandler<PublishCommand, Result<string>> {
        public int Runs { get; private set; }

        public async ValueTask<Result<string>> HandleAsync(PublishCommand request, CancellationToken ct) {
            Runs++;
            await scope.WriteBusinessRowAsync(tag, ct);
            await PublishAsync(scope, new OrderPaid(tag));
            return Runs == 1 ? throw Postgres(PostgresErrorCodes.SerializationFailure) : Result<string>.Success("done");
        }
    }
}

/// <summary>The delivery of events on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlEventDeliveryTests(PostgreSqlJobStoreFixture fixture)
    : EventDeliveryTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The delivery of events on SQLite.</summary>
public sealed class SqliteEventDeliveryTests(SqliteJobStoreFixture fixture)
    : EventDeliveryTests(fixture), IClassFixture<SqliteJobStoreFixture>;
