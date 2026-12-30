using Elarion.Sql.Tenancy;
using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Stores;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>Messages of an application with a store per tenant (spec 0126, FR-020).</summary>
public sealed class QueueTenantTests(SqliteMigrationsFixture sqlite) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0126_FR020_UnderAStorePerTenant_AMessageWaitsAndRunsInTheStoreItWasSentIn() {
        await using var host = await CreateAsync();
        var script = host.Services.GetRequiredService<QueueScript>();
        ConcurrentBag<(string Tag, string? Tenant)> seen = [];
        script.Behavior = async call => {
            var tenant = call.Services.GetRequiredService<ITenantContext>().TenantId;
            seen.Add((call.Tag, tenant));
            if (tenant is not null)
                await call.Services.GetRequiredService<ISqlSession>()
                    .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({"queue-" + call.Tag}, {call.Tag})", call.Token);
            return Result.Success();
        };
        foreach (var tenant in new[] { "acme", "broken", "globex" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        await using (var broken = host.Enter("broken"))
            await broken.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync($"DROP TABLE elarion_queue_messages", Ct);

        await SendAsync(host, "acme", "wile");
        await SendAsync(host, "globex", "hank");
        await SendAsync(host, null, "own");
        await using (var acme = host.Enter("acme"))
            Assert.Equal(1, await acme.ServiceProvider.GetRequiredService<ISqlSession>()
                .QueryValueAsync<long>($"SELECT count(*) FROM elarion_queue_messages", Ct));

        await RunAsync(host, () => seen.Count == 3);
        Assert.Equal([("hank", "globex"), ("own", null), ("wile", "acme")], seen.Order());
        Assert.Contains("queue-wile", await host.ContactsAsync("acme", Ct));
        Assert.DoesNotContain("queue-hank", await host.ContactsAsync("acme", Ct));
    }

    [Fact]
    public async Task Spec0126_FR020_AMessageSentInNoTenant_CommitsWithTheTransactionOfTheApplicationsOwnStore() {
        await using var host = await CreateAsync();
        await using (var scope = host.Services.GetRequiredService<IStoreLoop>().OwnStore.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            await using (var undone = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct))
                await services.GetRequiredService<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("undone", 1), Ct);
            await using var unit = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            await services.GetRequiredService<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("kept", 1), Ct);
            await unit.CommitAsync(Ct);
        }

        var script = host.Services.GetRequiredService<QueueScript>();
        await RunAsync(host, () => script.Calls.Count > 0);
        Assert.Equal(["kept"], script.Calls.Select(static call => call.Tag));
    }

    [Fact]
    public async Task Adr0314_UnderAStorePerTenant_AKeyIsHeldInTheStoreItWasHeldIn() {
        await using var host = await CreateAsync();
        foreach (var tenant in new[] { "acme", "globex" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        var held = new[] { "acme", null };
        foreach (var tenant in new[] { "acme", "globex", null }) {
            await using var scope = tenant is null ? host.Services.CreateAsyncScope() : host.Enter(tenant);
            if (held.Contains(tenant))
                await scope.ServiceProvider.GetRequiredService<IQueueControl>().HoldKeyAsync("tests.ordered", "same", DateTimeOffset.UtcNow.AddHours(1), ct: Ct);
            await scope.ServiceProvider.GetRequiredService<IQueue<OrderedMessage>>().EnqueueAsync(new OrderedMessage("same", 1), Ct);
            await scope.ServiceProvider.GetRequiredService<IQueue<OrderedMessage>>().EnqueueAsync(new OrderedMessage(tenant ?? "own", 2), Ct);
        }

        var script = host.Services.GetRequiredService<QueueScript>();
        await RunAsync(host, () => script.Calls.Count >= 4);
        Assert.Equal(["acme:2", "globex:2", "own:2", "same:1"],
            script.Calls.Select(static call => $"{call.Tag}:{call.Numbers[0]}").Order(StringComparer.Ordinal));
        foreach (var tenant in held) {
            await using var scope = tenant is null ? host.Services.CreateAsyncScope() : host.Enter(tenant);
            Assert.True(await scope.ServiceProvider.GetRequiredService<IQueueControl>().ResumeKeyAsync("tests.ordered", "same", Ct));
        }
    }

    private async Task<TenantHost> CreateAsync() {
        var catalog = sqlite.CreateConnectionString();
        var directory = Path.Combine(Path.GetTempPath(), "elarion_tenant_queues_" + Guid.CreateVersion7().ToString("N"));
        var host = TenantHost.Create(services => {
            services.AddElarionTenantStores(SqliteTenantStores.In(catalog, directory));
            services.AddLogging();
            QueueFixture.Add(services);
        });
        await host.MigrateAsync(Ct);
        return host;
    }

    private static async Task SendAsync(TenantHost host, string? tenant, string tag) {
        await using var scope = tenant is null ? host.Services.CreateAsyncScope() : host.Enter(tenant);
        await scope.ServiceProvider.GetRequiredService<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage(tag, 1), Ct);
    }

    private static async Task RunAsync(TenantHost host, Func<bool> until) {
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            while (!until()) await Task.Delay(20, limit.Token);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
