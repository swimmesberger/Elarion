using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// Schedules under a store per tenant (spec 0069, FR-022, FR-023): the worker goes through every tenant's store, so a
/// schedule runs once in each, inside the tenant; the loop across tenants refuses to run inside such a job, which already
/// runs in every tenant.
/// </summary>
public sealed class TenantScheduleTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private const string Name = "test.scheduled";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_tenant_schedules_" + Guid.CreateVersion7().ToString("N"));

    [Fact]
    public async Task Spec0069_FR022_UnderAStorePerTenant_AScheduleRunsOnceInEachTenantsStore_InsideTheTenant() {
        var script = new JobScript();
        var seen = new ConcurrentBag<(string? Store, string? Tenant)>();
        script.Default = async call => {
            var tenant = call.Services.GetRequiredService<ITenantContext>().TenantId;
            seen.Add((call.TenantId, tenant));
            await call.Services.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({"scheduled-" + tenant}, {tenant})", call.Token);
            return Result.Success();
        };
        await using var host = await StartAsync(script);

        var worker = host.Services.GetRequiredService<JobWorker>();
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => seen.Count >= 2);
            // A few more polls of every store: an interval of an hour runs once now, and not again.
            var polls = worker.Polls;
            await Wait.UntilAsync(() => worker.Polls > polls + 10);

            seen.Select(static s => s.Tenant).Should().BeEquivalentTo("acme", "globex");
            (await host.ContactsAsync("acme", Ct)).Should().Contain("scheduled-acme").And.NotContain("scheduled-globex");
            (await host.ContactsAsync("globex", Ct)).Should().Contain("scheduled-globex").And.NotContain("scheduled-acme");
            (await JobsInAsync(host, "acme")).Should().Be(1);
            (await JobsInAsync(host, "globex")).Should().Be(1);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0069_FR023_TheLoopAcrossTenants_RefusesToRunInsideAScheduledJob_SayingItRunsInEveryTenant() {
        var script = new JobScript();
        var refusals = new ConcurrentBag<string>();
        var visited = new ConcurrentBag<string?>();
        script.Default = async call => {
            try {
                await call.Services.GetRequiredService<ITenantLoop>().ForEachTenantAsync(
                    (services, _) => {
                        visited.Add(services.GetRequiredService<ITenantContext>().TenantId);
                        return Task.CompletedTask;
                    }, cancellationToken: call.Token);
            }
            catch (InvalidOperationException ex) {
                refusals.Add(ex.Message);
            }

            return Result.Success();
        };
        await using var host = await StartAsync(script);
        var worker = host.Services.GetRequiredService<JobWorker>();
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => refusals.Count >= 2);
            refusals.Should().AllSatisfy(static message => message.Should()
                .Contain($"'{Name}'").And.Contain("already runs the job in every tenant's store"));
            visited.Should().BeEmpty();

            // A job a caller enqueued in a tenant may loop: only a schedule's job runs in every tenant already.
            await using (var scope = host.Enter("acme"))
                await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new NoTransactionJob("plain"), Ct);
            await Wait.UntilAsync(() => visited.Count >= 2);
            visited.Should().BeEquivalentTo(["acme", "globex"]);
            refusals.Should().HaveCount(2);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private async Task<TenantHost> StartAsync(JobScript script) {
        var host = TenantHost.Create(services => {
            services.AddElarionSqliteTenantStores(_catalog, _directory);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, script);
            ScheduleStoreTests.AddScheduled<ScheduledJob>(services, Name,
                new JobSchedule { Every = "1h", CreateCommand = static () => new ScheduledJob() });
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);
        return host;
    }

    private static async Task<long> JobsInAsync(TenantHost host, string tenant) {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE schedule_name = {Name}", Ct);
    }
}
