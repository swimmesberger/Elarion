using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Webhooks;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Jobs;
using Elarion.Tests.Mail;
using Elarion.Tests.Migrations;
using Elarion.Tests.MultiTenancy;
using Elarion.Tests.SqlTenancy;
using Elarion.Webhooks;
using Elarion.Webhooks.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Webhooks;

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
    public async Task Spec0159_FR035_WithAStorePerTenant_ACallInNoTenant_IsToldToNameOne_AlsoWhoHoldsEveryPermission() {
        await using var host = new TenantWebhookHost();
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await using var scope = host.Services.CreateAsyncScope();
        Assert.Equal(OperationsInNoStore.Of(typeof(WebhooksModule)).Where(static name => name != WebhooksModule.ListEventTypes),
            await OperationsInNoStore.RefusedAsync(scope.ServiceProvider, typeof(WebhooksModule), WebhookErrorCodes.StoreRequired, Ct));
    }

    private sealed class TenantWebhookHost() : TenantStoreTestFixture(PostgreSqlTestServer.Default, "acme", "globex") {
        private ServiceProvider? _provider;

        public WebhookServers Servers { get; } = new(TimeProvider.System);

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var plan = WebhookTestHost.Plan(time: TimeProvider.System, shared: Servers);
            _provider = TenantHost.Register(services => {
                services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
                services.AddSingleton<IPermissionChecker, HoldsEverything>();
                plan.Configure(services);
            }).BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
