using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Messaging;
using Elarion.Hosting;
using Elarion.Messaging.Journals;
using Elarion.Migrations;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Testing.Sql;
using Elarion.Tests.Events;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// The test support of integration events (spec 0127, FR-012), in a host composed as an application's is, so the package's own
/// registration is under test too (ADR-0152). What the journal and the queue do below it, their tests cover on PostgreSQL.
/// </summary>
public sealed class EventTestSupportTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
    private readonly EventScript _script = new();

    [Fact]
    public async Task Spec0127_FR012_ATest_ListsWhatWasPublished_AndDeliversIt_AlsoWhatAConsumerPublishes() {
        await using var host = await StartAsync(new ComposedHost(this));
        _script.Behavior = static async call => {
            if (call.Consumer == nameof(ProjectOrder))
                await call.Services.GetRequiredService<IIntegrationEventBus>().PublishAsync(new OrderPaid("next"), call.Token);
            return Result.Success();
        };
        await PublishAsync(host, new OrderPlaced("a", 1));
        await PublishAsync(host, new ParcelPacked("a", 2));
        var published = Assert.Single(await host.Events.PublishedAsync<OrderPlaced>(Ct));
        Assert.Equal((new OrderPlaced("a", 1), _clock.GetUtcNow()), (published.Event, published.PublishedAt));
        Assert.Equal(new ParcelPacked("a", 2), Assert.Single(await host.Events.PublishedAsync<ParcelPacked>(Ct)).Event);
        Assert.Empty(await host.Events.PublishedAsync<OrderPaid>(Ct));

        var deliveries = await host.Events.DeliverAsync(cancellationToken: Ct);

        Assert.All(deliveries, static delivery => Assert.Null(delivery.Error));
        Assert.Equal(["events.Elarion.Tests.Events.OrderMails.OnPlaced", "events.Elarion.Tests.Events.ProjectOrder",
            "events.Elarion.Tests.Events.ShipOrder", "orders.bookPayment", "parcels.label"], deliveries.Select(static delivery => delivery.Consumer).Order(StringComparer.Ordinal));
        Assert.Equal(new OrderPaid("next"), deliveries.Single(static delivery => delivery.Consumer == "orders.bookPayment").Event);
        Assert.Equal(published.Id, _script.CallsOf(nameof(OrderMails), "a")[0].Context!.MessageId);
        Assert.Empty(await host.Events.DeliverAsync(cancellationToken: Ct));
        // The reader of the journal is not a consumer of events.
        Assert.Empty(_script.CallsOf(nameof(ParcelHistory), "a"));
        Assert.Contains(await host.Journals.RunConsumersAsync(cancellationToken: Ct), static call => call.Consumer == "parcel-history");
    }

    [Fact]
    public async Task Spec0127_FR012_AFailure_IsInTheDelivery_AndItsRetryRunsByTheClock() {
        await using var host = await StartAsync(new ComposedHost(this));
        _script.Behavior = static _ => Task.FromResult(Result.Failure(AppError.Internal("busy", "test.busy")));
        await PublishAsync(host, new OrderPaid("a"));
        var failed = Assert.Single(await host.Events.DeliverAsync(cancellationToken: Ct));
        Assert.Equal((1, "test.busy"), (failed.Attempt, failed.Error?.Code));
        _script.Behavior = static _ => Task.FromResult(Result.Success());
        Assert.Empty(await host.Events.DeliverAsync(cancellationToken: Ct));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal((2, null), (Assert.Single(await host.Events.DeliverAsync(cancellationToken: Ct)) is var again ? again.Attempt : 0, again.Error));
    }

    [Fact]
    public async Task Spec0127_FR012_AnEndlessChain_IsToldApart_AndAScopeSeesWhatItPublished() {
        await using var host = await StartAsync(new ComposedHost(this));
        _script.Behavior = static async call => {
            await call.Services.GetRequiredService<IIntegrationEventBus>().PublishAsync(new OrderPaid("again"), call.Token);
            return Result.Success();
        };
        await PublishAsync(host, new OrderPaid("a"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Events.DeliverAsync(5, Ct));
        Assert.Contains("orders.bookPayment", error.Message);

        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);
        await scope.GetRequiredService<IIntegrationEventBus>().PublishAsync(new OrderPaid("open"), Ct);
        Assert.Equal(new OrderPaid("open"), Assert.Single(await scope.Events.PublishedAsync<OrderPaid>(Ct)).Event);
        Assert.Empty(await host.Events.PublishedAsync<OrderPaid>(Ct));
    }

    [Fact]
    public async Task Spec0127_FR012_UnderAStorePerTenant_OneTenantsEventsAreDelivered() {
        await using var host = await StartAsync(new TenantEventsHost(this));
        await host.RunInScopeAsync("acme", async (services, ct) =>
            await services.GetRequiredService<IIntegrationEventBus>().PublishAsync(new OrderPaid("a"), ct), cancellationToken: Ct);
        Assert.Empty(await host.EventsIn("globex").DeliverAsync(cancellationToken: Ct));
        Assert.Single(await host.EventsIn("acme").PublishedAsync<OrderPaid>(Ct));
        Assert.Single(await host.EventsIn("acme").DeliverAsync(cancellationToken: Ct));
    }

    private static Task PublishAsync<TEvent>(ElarionTestFixture host, TEvent @event) where TEvent : IIntegrationEvent {
        return host.RunInScopeAsync(async (services, ct) => await services.GetRequiredService<IIntegrationEventBus>().PublishAsync(@event, ct),
            cancellationToken: Ct);
    }

    private static async Task<T> StartAsync<T>(T host) where T : ElarionTestFixture {
        await host.InitializeAsync();
        return host;
    }

    private sealed class ComposedHost(EventTestSupportTests tests) : ElarionTestFixture(SqliteTestServer.Default) {
        private IHost? _host;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
            builder.Configuration["Elarion:Queues:RunWorker"] = "false";
            builder.Configuration["Elarion:Journals:RunWorker"] = "false";
            builder.Services.AddLogging();
            builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            ElarionComposition.Compose(builder, elarion => elarion.UseSqlite(database.ConnectionString), elarion => {
                EventTestsModuleElarionModuleServices.RecordUses(elarion.Services, false);
                MessagingJournalsPackageDefaults.Register(elarion);
                elarion.Services.AddSingleton<TimeProvider>(tests._clock);
                elarion.Services.AddSingleton(tests._script);
                EventTestsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            }, static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
            _host = builder.Build();
            return ValueTask.FromResult(_host.Services);
        }

        protected override ValueTask StopHostAsync() {
            _host?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TenantEventsHost(EventTestSupportTests tests) : TenantStoreTestFixture(SqliteTestServer.Default, "acme", "globex") {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            _provider = TenantHost.Register(services => {
                services.AddLogging();
                services.AddElarionTenantStores(SqliteTenantStores.In(database.ConnectionString, database.TenantDirectory!));
                services.AddSingleton<TimeProvider>(tests._clock);
                services.AddSingleton(tests._script);
                EventTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
                services.AddElarionQueues(configure: static options => options.RunWorker = false);
                services.AddElarionJournals(configure: static options => options.RunWorker = false);
                services.AddElarionDurableEvents();
            }).BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
