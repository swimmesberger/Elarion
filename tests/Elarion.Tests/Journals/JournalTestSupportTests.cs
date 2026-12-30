using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Queues;
using Elarion.Hosting;
using Elarion.Journals;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Journals;

public sealed class SqliteJournalTestSupportTests : JournalTestSupportScenarios {
    protected override TestDatabaseServer Server => SqliteTestServer.Default;

    protected override void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database) {
        elarion.UseSqlite(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(SqliteTenantStores.In(database.ConnectionString, database.TenantDirectory!));
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlJournalTestSupportTests : JournalTestSupportScenarios {
    protected override TestDatabaseServer Server => PostgreSqlTestServer.Default;

    protected override void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database) {
        elarion.UsePostgreSql(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
    }
}

/// <summary>
/// The test support of journals (spec 0113, FR-030), in hosts composed as an application's is, so the package's own
/// registration is under test too (ADR-0152).
/// </summary>
public abstract class JournalTestSupportScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // PostgreSQL keeps microseconds.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
    private readonly JournalScript _script = new();

    protected abstract TestDatabaseServer Server { get; }
    protected abstract void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database);
    protected abstract void AddTenantStores(IServiceCollection services, ElarionTestDatabase database);

    [Fact]
    public async Task Spec0113_FR030_ATest_ListsTheEntries_AndRunsEveryConsumer() {
        await using var host = await StartAsync(new ComposedHost(this));
        await AppendAsync(host, new OrderPlaced("a", 1, 12.5m), new OrderPaid("a", 2));
        var entries = await host.Journals.EntriesAsync<OrderEntry>(Ct);
        Assert.Equal([new OrderPlaced("a", 1, 12.5m), new OrderPaid("a", 2)], entries.Select(static entry => entry.Entry));
        Assert.All(entries, entry => Assert.Equal(("a", null, _clock.GetUtcNow()), (entry.Key, entry.Number, entry.AppendedAt)));

        var calls = await host.Journals.RunConsumersAsync(cancellationToken: Ct);

        Assert.All(calls, static call => Assert.Null(call.Error));
        Assert.Equal(["order-paid", "order-state"], calls.Select(static call => call.Consumer).Order());
        Assert.Equal(2, Assert.IsType<Batch<OrderEntry>>(calls.Single(static call => call.Consumer == "order-state").Request).Count);
        Assert.Equal([1, 2], (await host.Journals.EntriesAsync<OrderEntry>(Ct)).Select(static entry => entry.Number));
        Assert.Empty(await host.Journals.RunConsumersAsync(cancellationToken: Ct));
        await using var scope = host.Services.CreateAsyncScope();
        Assert.All(await scope.ServiceProvider.GetRequiredService<IJournalControl>().ListAsync(Ct), static info => Assert.Equal(0, info.Behind));
    }

    [Fact]
    public async Task Spec0113_FR030_AFailure_IsInTheCall_AndItsRetryRunsByTheClock() {
        await using var host = await StartAsync(new ComposedHost(this));
        _script.Behavior = static call => call.Consumer == "order-paid" ? throw new TimeoutException("busy") : Task.FromResult(Result.Success());
        await AppendAsync(host, new OrderPaid("a", 1), new OrderPaid("a", 2));
        var failed = (await host.Journals.RunConsumersAsync(cancellationToken: Ct)).Where(static call => call.Consumer == "order-paid").ToArray();
        Assert.Contains("busy", Assert.Single(failed).Error?.Message);
        Assert.False(failed[0].IsRetry);

        _script.Behavior = static _ => Task.FromResult(Result.Success());
        Assert.Empty(await host.Journals.RunConsumersAsync(cancellationToken: Ct));
        _clock.Advance(TimeSpan.FromHours(1));
        var calls = await host.Journals.RunConsumersAsync(cancellationToken: Ct);
        Assert.Equal([(2, true), (1, true)], calls.Select(static call => (call.Attempt, call.IsRetry)));
        Assert.Equal([1, 1, 2], _script.Calls.Where(static call => call.Consumer == "order-paid").SelectMany(static call => call.Numbers));
        Assert.Equal(failed[0].Ids, calls[0].Ids);
    }

    [Fact]
    public async Task Spec0113_FR030_AResetDatabase_BeginsAnew_ForTheSameHost() {
        await using var host = await StartAsync(new ComposedHost(this));
        for (var round = 0; round < 2; round++) {
            await AppendAsync(host, new OrderPaid("a", round));
            Assert.Single(await host.Journals.EntriesAsync<OrderEntry>(Ct));
            Assert.Equal(2, (await host.Journals.RunConsumersAsync(cancellationToken: Ct)).Count);
            Assert.Equal(1, Assert.Single(await host.Journals.EntriesAsync<OrderEntry>(Ct)).Number);
            await host.ResetAsync(Ct);
        }

        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);
        await scope.GetRequiredService<IJournal<OrderEntry>>().AppendAsync(new OrderPaid("open", 1), Ct);
        Assert.Single(await scope.Journals.EntriesAsync<OrderEntry>(Ct));
        Assert.Empty(await host.Journals.EntriesAsync<OrderEntry>(Ct));
    }

    [Fact]
    public async Task Spec0113_FR030_AResetUnderARunningWorker_LetsItBeginAnew_AndATestCannotRunBesideIt() {
        await using var host = await StartAsync(new ComposedHost(this, true));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Journals.RunConsumersAsync(cancellationToken: Ct));
        Assert.Contains("Elarion:Journals:RunWorker", error.Message);

        var worker = host.Services.GetRequiredService<JournalWorker>();
        await worker.StartAsync(Ct);
        for (var round = 1; round <= 3; round++) {
            await AppendAsync(host, new OrderPaid("a", round), new OrderPaid("b", round));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            while (_script.Calls.Count(static call => call.Consumer == "order-paid") < round * 2) await Task.Delay(20, limit.Token);
            await host.ResetAsync(Ct);
        }

        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Spec0113_FR030_UnderAStorePerTenant_OneTenantsConsumersRun() {
        await using var host = await StartAsync(new TenantJournalsHost(this));
        await host.RunInScopeAsync("acme", async (services, ct) =>
            await services.GetRequiredService<IJournal<OrderEntry>>().AppendAsync(new OrderPaid("acme", 1), ct), cancellationToken: Ct);

        Assert.Empty(await host.JournalsIn("globex").RunConsumersAsync(cancellationToken: Ct));
        Assert.Single(await host.JournalsIn("acme").EntriesAsync<OrderEntry>(Ct));
        Assert.Equal(2, (await host.JournalsIn("acme").RunConsumersAsync(cancellationToken: Ct)).Count);
    }

    private static Task AppendAsync(ElarionTestFixture host, params OrderEntry[] entries) {
        return host.RunInScopeAsync(async (services, ct) => await services.GetRequiredService<IJournal<OrderEntry>>().AppendManyAsync(entries, ct),
            cancellationToken: Ct);
    }

    private static async Task<T> StartAsync<T>(T host) where T : ElarionTestFixture {
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    private sealed class ComposedHost(JournalTestSupportScenarios scenarios, bool runWorker = false) : ElarionTestFixture(scenarios.Server) {
        private IHost? _host;

        protected override string DatabasePool => $"{GetType().FullName}-{runWorker}";

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
            builder.Configuration["Elarion:Queues:RunWorker"] = "false";
            builder.Configuration["Elarion:Journals:RunWorker"] = runWorker ? "true" : "false";
            builder.Configuration["Elarion:Journals:PollingInterval"] = "00:00:00.050";
            builder.Services.AddLogging();
            builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            ElarionComposition.Compose(builder, elarion => scenarios.UseDatabase(elarion, database), elarion => {
                JournalTestsModuleElarionModuleServices.RecordUses(elarion.Services, false);
                JournalsPackageDefaults.Register(elarion);
                QueuesPackageDefaults.Register(elarion);
                elarion.Services.AddSingleton<TimeProvider>(scenarios._clock);
                elarion.Services.AddSingleton(scenarios._script);
                JournalTestsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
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

    private sealed class TenantJournalsHost(JournalTestSupportScenarios scenarios) : TenantStoreTestFixture(scenarios.Server, "acme", "globex") {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            _provider = TenantHost.Register(services => {
                services.AddLogging();
                scenarios.AddTenantStores(services, database);
                services.AddSingleton<TimeProvider>(scenarios._clock);
                services.AddSingleton(scenarios._script);
                JournalTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
                services.AddElarionQueues(configure: static options => options.RunWorker = false);
                services.AddElarionJournals(configure: static options => options.RunWorker = false);
            }).BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
