using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Webhooks;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Jobs;
using Elarion.Tests.Mail;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Elarion.Webhooks;
using Elarion.Webhooks.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Webhooks;

/// <summary>One instance that serves several tenants (spec 0159, FR-004, FR-008 and FR-038).</summary>
[Trait("Category", "Integration")]
public sealed class WebhookTenantTests(WebhookFixture fixture) : IClassFixture<WebhookFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0159_FR004_FR035_AnEvent_ReachesTheEndpointsOfItsTenantOnly_AndThatOfNoneReachesThoseOfNone() {
        await using var test = await WebhookTestHost.StartAsync(fixture, AddTenants);
        var acme = await AddAsync(test, "acme");
        await AddAsync(test, "globex");
        await AddAsync(test, null);

        await PublishAsync(test, "acme");
        await test.RunAsync();
        var request = Assert.Single(test.Servers.All);
        Assert.Equal("acme.example", request.Host);
        Assert.Equal(1, await test.CountAsync("SELECT count(*) FROM elarion_webhook_deliveries WHERE tenant_id = 'acme' AND state = 'Delivered'"));

        await PublishAsync(test, null);
        await test.RunAsync();
        Assert.Equal("none.example", test.Servers.All[^1].Host);
        Assert.Equal(2, test.Servers.All.Count);

        Assert.Null(await InTenantAsync(test, "globex", endpoints => endpoints.FindAsync(acme.Endpoint.Id, Ct)));
        Assert.False(await InTenantAsync(test, "globex", endpoints => endpoints.DeleteAsync(acme.Endpoint.Id, Ct)));
        Assert.Null(await InTenantAsync(test, "globex", endpoints => endpoints.DisableAsync(acme.Endpoint.Id, Ct)));
        Assert.Equal(WebhookEndpointState.Enabled, (await InTenantAsync(test, "acme", endpoints => endpoints.FindAsync(acme.Endpoint.Id, Ct)))!.State);
    }

    [Fact]
    public async Task Spec0159_FR008_TheEndpointsOfEachTenant_AreCountedAlone() {
        await using var test = await WebhookTestHost.StartAsync(fixture, services => {
            AddTenants(services);
            services.AddElarionWebhooks(configure: static options => options.MaxEndpoints = 1);
        });
        await AddAsync(test, "acme");
        await AddAsync(test, "globex");
        await AddAsync(test, null);
        foreach (var tenant in new[] { "acme", null }) {
            var refused = await InTenantAsync(test, tenant, static endpoints =>
                endpoints.CreateAsync(new WebhookEndpointInput("https://second.example/", "Second", ["invoice.paid"]), Ct));
            Assert.Equal(WebhookErrorCodes.TooManyEndpoints, refused.Error.Code);
        }
    }

    [Fact]
    public async Task Spec0159_FR020_TheEndOfAnEndpoint_IsPublishedInItsTenant() {
        var tenants = new List<string?>();
        await using var test = await WebhookTestHost.StartAsync(fixture, services => {
            AddTenants(services);
            services.AddScoped<Elarion.Abstractions.Messaging.IIntegrationEventBus>(provider =>
                new TenantBus(provider.GetRequiredService<ITenantContext>(), tenants));
        });
        test.Servers.Always("acme.example", new WebhookBehavior(410));
        await AddAsync(test, "acme");
        await PublishAsync(test, "acme");
        await test.RunAsync();
        Assert.Equal(["acme"], tenants);
    }

    private static void AddTenants(IServiceCollection services) {
        services.AddSingleton<ITenantResolver, NoTenantResolver>();
        services.AddElarionTenantScoping();
    }

    private static async Task<WebhookEndpointWithSecret> AddAsync(WebhookTestHost test, string? tenant) {
        return (await InTenantAsync(test, tenant, endpoints =>
            endpoints.CreateAsync(new WebhookEndpointInput($"https://{tenant ?? "none"}.example/", "Test", ["invoice.paid"]), Ct))).Value;
    }

    private static Task PublishAsync(WebhookTestHost test, string? tenant) {
        return test.InScopeAsync(async services => {
            if (tenant is not null) services.GetRequiredService<ITenantContext>().Scope(tenant);
            await services.GetRequiredService<IWebhookPublisher>().PublishAsync(WebhookTestHost.Paid(), Ct);
        });
    }

    private static Task<T> InTenantAsync<T>(WebhookTestHost test, string? tenant, Func<WebhookEndpoints, Task<T>> work) {
        return test.InScopeAsync(services => {
            if (tenant is not null) services.GetRequiredService<ITenantContext>().Scope(tenant);
            return work(services.GetRequiredService<WebhookEndpoints>());
        });
    }

    private sealed class TenantBus(ITenantContext tenant, List<string?> tenants) : Elarion.Abstractions.Messaging.IIntegrationEventBus {
        public ValueTask PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : Elarion.Abstractions.Messaging.IIntegrationEvent {
            tenants.Add(tenant.TenantId);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A store per tenant: an endpoint, its events and its messages are in the store of its tenant.</summary>
[Trait("Category", "Integration")]
public sealed class WebhookTenantStoreTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0159_FR038_WithAStorePerTenant_EachHasItsEndpoints_AndTheUpkeepServesEveryStore() {
        await using var host = new TenantWebhookHost();
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        foreach (var tenant in new[] { "acme", "globex" })
            await host.RunInScopeAsync(tenant, async (services, ct) =>
                Assert.True((await services.GetRequiredService<WebhookEndpoints>()
                    .CreateAsync(new WebhookEndpointInput($"https://{tenant}.example/", tenant, ["invoice.paid"]), ct)).IsSuccess), cancellationToken: Ct);

        await host.RunInScopeAsync("acme", static async (services, ct) =>
            await services.GetRequiredService<IWebhookPublisher>().PublishAsync(WebhookTestHost.Paid(), ct), cancellationToken: Ct);
        await host.QueuesIn("acme").RunDueAsync(cancellationToken: Ct);
        await host.QueuesIn("globex").RunDueAsync(cancellationToken: Ct);

        Assert.Equal("acme.example", Assert.Single(host.Servers.All).Host);
        await host.RunInScopeAsync("acme", static async (services, ct) =>
            await services.GetRequiredService<ISqlSession>().ExecuteAsync($"UPDATE elarion_webhook_deliveries SET created_at = created_at - interval '31 days'", ct),
            cancellationToken: Ct);
        await host.Services.GetRequiredService<WebhookUpkeep>().RunAsync(Ct);
        await host.RunInScopeAsync("acme", static async (services, ct) =>
            Assert.Equal(0, await services.GetRequiredService<ISqlSession>().QueryValueAsync<long>($"SELECT count(*) FROM elarion_webhook_deliveries", ct)),
            cancellationToken: Ct);
    }

    [Fact]
    public async Task TheFixtureOfATest_ListsWhatWasPublished_WithoutAnEndpoint_AndNotWhatWasRolledBack() {
        await using var host = new TenantWebhookHost();
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await host.RunInScopeAsync("acme", static async (services, ct) => {
            var publisher = services.GetRequiredService<IWebhookPublisher>();
            await publisher.PublishAsync(WebhookTestHost.Paid("1"), ct);
            await publisher.PublishAsync(new ClientRenamedWebhook("Grace"), ct);
        }, cancellationToken: Ct);
        await host.RunInScopeAsync("acme", static async (services, ct) => {
            await using var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct);
            await services.GetRequiredService<IWebhookPublisher>().PublishAsync(WebhookTestHost.Paid("2"), ct);
        }, cancellationToken: Ct);
        await host.QueuesIn("acme").RunDueAsync(cancellationToken: Ct);

        var paid = Assert.Single(await host.WebhooksIn("acme").ListAsync("invoice.paid", Ct));
        Assert.Equal(("invoice.paid", "1"), (paid.Type, paid.Data.GetProperty("number").GetString()));
        Assert.Equal(2, (await host.WebhooksIn("acme").ListAsync(cancellationToken: Ct)).Count);
        Assert.Empty(await host.WebhooksIn("globex").ListAsync(cancellationToken: Ct));
        Assert.Empty(host.Servers.All);
    }

    [Fact]
    public async Task Spec0159_FR035_WithAStorePerTenant_ACallInNoTenant_IsToldToNameOne() {
        await using var host = new TenantWebhookHost();
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        var id = Guid.CreateVersion7();
        await using var scope = host.Services.CreateAsyncScope();
        T New<T>() {
            return ActivatorUtilities.CreateInstance<T>(scope.ServiceProvider, new NoAudit());
        }

        T Query<T>() {
            return ActivatorUtilities.CreateInstance<T>(scope.ServiceProvider);
        }

        AppError?[] refused = [
            (await Query<ListWebhookEndpointsHandler>().HandleAsync(new ListWebhookEndpoints(), Ct)).Error,
            (await Query<GetWebhookEndpointHandler>().HandleAsync(new GetWebhookEndpoint { Id = id }, Ct)).Error,
            (await New<CreateWebhookEndpointHandler>().HandleAsync(
                new CreateWebhookEndpoint { Url = "https://acme.example/", Description = "", EventTypes = ["client.renamed"] }, Ct)).Error,
            (await New<UpdateWebhookEndpointHandler>().HandleAsync(
                new UpdateWebhookEndpoint { Id = id, Url = "https://acme.example/", Description = "", EventTypes = ["client.renamed"] }, Ct)).Error,
            (await New<EnableWebhookEndpointHandler>().HandleAsync(new EnableWebhookEndpoint { Id = id }, Ct)).Error,
            (await New<DisableWebhookEndpointHandler>().HandleAsync(new DisableWebhookEndpoint { Id = id }, Ct)).Error,
            (await New<DeleteWebhookEndpointHandler>().HandleAsync(new DeleteWebhookEndpoint { Id = id }, Ct)).Error,
            (await New<RotateWebhookSecretHandler>().HandleAsync(new RotateWebhookSecret { Id = id }, Ct)).Error,
            (await New<TestWebhookEndpointHandler>().HandleAsync(new TestWebhookEndpoint { Id = id }, Ct)).Error,
            (await New<ReplayWebhookEndpointHandler>().HandleAsync(new ReplayWebhookEndpoint { Id = id, Since = DateTimeOffset.UnixEpoch }, Ct)).Error,
            (await Query<ListWebhookDeliveriesHandler>().HandleAsync(new ListWebhookDeliveries(), Ct)).Error,
            (await Query<GetWebhookDeliveryHandler>().HandleAsync(new GetWebhookDelivery { Id = id }, Ct)).Error,
            (await New<ReplayWebhookDeliveryHandler>().HandleAsync(new ReplayWebhookDelivery { Id = id }, Ct)).Error
        ];
        Assert.All(refused, static error => Assert.Equal((ErrorKind.BusinessRule, WebhookErrorCodes.TenantRequired), (error!.Kind, error.Code)));
    }

    private sealed class NoAudit : IAuditScope {
        public bool IsActive => false;

        public void SetResource(string type, string id, string? parentType = null, string? parentId = null) {
        }

        public void SetResourceId(string id) {
        }

        public void AddChange(AuditChange change) {
        }

        public void AddDetail(string name, string value) {
        }
    }

    private sealed class TenantWebhookHost() : TenantStoreTestFixture(PostgreSqlTestServer.Default, "acme", "globex") {
        private ServiceProvider? _provider;

        public WebhookServers Servers { get; } = new(TimeProvider.System);

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var plan = WebhookTestHost.Plan(time: TimeProvider.System, shared: Servers);
            _provider = TenantHost.Register(services => {
                services.AddElarionPostgreSqlTenantStores(database.ConnectionString);
                plan.Configure(services);
            }).BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
