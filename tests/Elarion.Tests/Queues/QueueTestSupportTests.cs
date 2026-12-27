using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Queues;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Queues;

public sealed class SqliteQueueTestSupportTests : QueueTestSupportScenarios {
    protected override TestDatabaseServer Server => SqliteTestServer.Default;

    protected override void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database) {
        elarion.UseSqlite(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionSqliteTenantStores(database.ConnectionString, database.TenantDirectory!);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlQueueTestSupportTests : QueueTestSupportScenarios {
    protected override TestDatabaseServer Server => PostgreSqlTestServer.Default;

    protected override void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database) {
        elarion.UsePostgreSql(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionPostgreSqlTenantStores(database.ConnectionString);
    }
}

/// <summary>
/// The test support of queues (spec 0126, FR-029), in hosts composed as an application's is, so the package's own
/// registration is under test too (ADR-0152).
/// </summary>
public abstract class QueueTestSupportScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // PostgreSQL keeps microseconds.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
    private readonly QueueScript _script = new();

    protected abstract TestDatabaseServer Server { get; }
    protected abstract void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database);
    protected abstract void AddTenantStores(IServiceCollection services, ElarionTestDatabase database);

    [Fact]
    public async Task Spec0126_FR029_ATest_ListsWhatWaits_AndRunsWhatIsDueByItsClock() {
        await using var host = await StartAsync(new ComposedHost(this));
        await SendAsync(host, new SingleMessage("now", 1));
        await SendAsync(host, new SingleMessage("later", 2), TimeSpan.FromMinutes(10));
        await host.RunInScopeAsync(async (services, ct) => await services.GetRequiredService<IQueue<BatchMessage>>()
            .EnqueueManyAsync([.. Enumerable.Range(0, 100).Select(static number => new BatchMessage("many", number))], ct), cancellationToken: Ct);
        Assert.Equal(["now", "later"], (await host.Queues.MessagesAsync<SingleMessage>(Ct)).OrderBy(static m => m.DueAt).Select(static m => m.Message.Tag));
        Assert.Equal(100, (await host.Queues.MessagesAsync<BatchMessage>(Ct)).Count);

        var calls = await host.Queues.RunDueAsync(cancellationToken: Ct);

        Assert.All(calls, static call => Assert.Null(call.Error));
        Assert.Equal([1, 64, 36], calls.OrderBy(static call => call.Queue == "tests.batch").Select(static call => call.Ids.Count));
        Assert.Equal(1, Assert.IsType<SingleMessage>(calls.Single(static call => call.Queue == "tests.single").Request).Number);
        Assert.Equal(MessageState.Waiting, Assert.Single(await host.Queues.MessagesAsync<SingleMessage>(Ct)).State);

        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Single(await host.Queues.RunDueAsync(cancellationToken: Ct));
        Assert.Empty(await host.Queues.MessagesAsync<SingleMessage>(Ct));
    }

    [Fact]
    public async Task Spec0126_FR029_AFailure_IsInTheCall_AndTheNextAttemptAndTheDeadMessageRunByTheClock() {
        await using var host = await StartAsync(new ComposedHost(this));
        _script.Behavior = static call => call.Consumer == "fragile" ? throw new TimeoutException("busy") : Task.FromResult(Result.Success());
        await SendAsync(host, new FragileMessage("f", 1));

        Assert.Contains("busy", Assert.Single(await host.Queues.RunDueAsync(cancellationToken: Ct)).Error?.Message);
        Assert.Empty(await host.Queues.RunDueAsync(cancellationToken: Ct));
        _clock.Advance(TimeSpan.FromHours(1));
        var calls = await host.Queues.RunDueAsync(cancellationToken: Ct);

        Assert.Equal(["tests.fragile", "tests.fragile.dead"], calls.Select(static call => call.Name));
        Assert.Equal(2, Assert.IsType<DeadMessage<FragileMessage>>(calls[1].Request).Attempts);
        Assert.Equal(MessageState.Dead, Assert.Single(await host.Queues.MessagesAsync<FragileMessage>(Ct)).State);
    }

    [Fact]
    public async Task Spec0126_FR029_MessagesOfAKeyInOrder_AllRun_AndPrioritiesDecideWhatIsFirst() {
        await using var host = await StartAsync(new ComposedHost(this));
        await SendAsync(host, new FirstMessage("low", 0));
        for (var number = 1; number <= 3; number++) await SendAsync(host, new OrderedMessage("a", number));
        await SendAsync(host, new SecondMessage("high", 0));

        await host.Queues.RunDueAsync(cancellationToken: Ct);

        Assert.Equal("high", _script.Calls[0].Tag);
        Assert.Equal([1, 2, 3], _script.Calls.Where(static call => call.Tag == "a").Select(static call => call.Numbers[0]));
    }

    [Fact]
    public async Task Spec0126_FR029_AMessageThatSendsItself_EndsTheRun_AndAScopeListsItsOwn() {
        await using var host = await StartAsync(new ComposedHost(this));
        _script.Behavior = static async call => {
            await call.Services.GetRequiredService<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("again", 1), call.Token);
            return Result.Success();
        };
        await SendAsync(host, new SingleMessage("again", 1));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Queues.RunDueAsync(5, Ct));
        Assert.Contains("tests.single", error.Message);

        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);
        await scope.GetRequiredService<IQueue<OutsideMessage>>().EnqueueAsync(new OutsideMessage("open", 1), Ct);
        Assert.Single(await scope.Queues.MessagesAsync<OutsideMessage>(Ct));
        Assert.Empty(await host.Queues.MessagesAsync<OutsideMessage>(Ct));
    }

    [Fact]
    public async Task Spec0126_FR029_AHostThatRunsItsOwnWorker_IsRefused() {
        await using var host = await StartAsync(new ComposedHost(this, true));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Queues.RunDueAsync(cancellationToken: Ct));
        Assert.Contains("Elarion:Queues:RunWorker", error.Message);
    }

    [Fact]
    public async Task Spec0126_FR029_UnderAStorePerTenant_OneTenantsMessagesRun() {
        await using var host = await StartAsync(new TenantQueuesHost(this));
        await host.RunInScopeAsync("acme", async (services, ct) =>
            await services.GetRequiredService<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("acme", 1), ct), cancellationToken: Ct);

        Assert.Empty(await host.QueuesIn("globex").RunDueAsync(cancellationToken: Ct));
        Assert.Single(await host.QueuesIn("acme").MessagesAsync<SingleMessage>(Ct));
        Assert.Single(await host.QueuesIn("acme").RunDueAsync(cancellationToken: Ct));
    }

    private static Task SendAsync<T>(ElarionTestFixture host, T message, TimeSpan? delay = null) where T : class {
        return host.RunInScopeAsync(async (services, ct) => await services.GetRequiredService<IQueue<T>>().EnqueueAsync(message,
                new EnqueueOptions { DueAt = delay is { } by ? services.GetRequiredService<TimeProvider>().GetUtcNow() + by : null }, ct),
            cancellationToken: Ct);
    }

    private static async Task<T> StartAsync<T>(T host) where T : ElarionTestFixture {
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    private sealed class ComposedHost(QueueTestSupportScenarios scenarios, bool runWorker = false) : ElarionTestFixture(scenarios.Server) {
        private IHost? _host;

        protected override string DatabasePool => $"{GetType().FullName}-{runWorker}";

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
            builder.Configuration["Elarion:Queues:RunWorker"] = runWorker ? "true" : "false";
            builder.Configuration["Elarion:Queues:ByName:limits.second:Priority"] = "1";
            builder.Services.AddLogging();
            builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            ElarionComposition.Compose(builder, elarion => scenarios.UseDatabase(elarion, database), elarion => {
                QueuesPackageDefaults.Register(elarion);
                elarion.Services.AddSingleton<TimeProvider>(scenarios._clock);
                elarion.Services.AddSingleton(scenarios._script);
                QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
                foreach (var job in elarion.Services.Where(static d => d.ImplementationInstance is ElarionCapabilityUse {
                             Capability: ElarionCapability.Jobs
                         }).ToArray())
                    elarion.Services.Remove(job);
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

    private sealed class TenantQueuesHost(QueueTestSupportScenarios scenarios) : TenantStoreTestFixture(scenarios.Server, "acme", "globex") {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            _provider = TenantHost.Register(services => {
                services.AddLogging();
                scenarios.AddTenantStores(services, database);
                services.AddSingleton<TimeProvider>(scenarios._clock);
                services.AddSingleton(scenarios._script);
                QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
                services.AddElarionQueues(configure: static options => options.RunWorker = false);
            }).BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
