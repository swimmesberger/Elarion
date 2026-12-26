using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Jobs;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Events;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Jobs under a store per tenant (spec 0068, FR-045, FR-017; ADR-0164): each tenant's jobs live in its store, the worker
/// goes through every store the node serves with a lease in each, and a job runs inside the tenant it was enqueued in.
/// </summary>
public sealed class JobTenantStoreTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_tenant_jobs_" + Guid.CreateVersion7().ToString("N"));

    [Fact]
    public async Task Spec0068_FR045_UnderAStorePerTenant_EachTenantsJobsRunInItsStore_InsideTheTenant() {
        var script = new JobScript();
        var seen = new ConcurrentBag<(string Tag, string? Tenant)>();
        script.Default = async call => {
            var tenant = call.Services.GetRequiredService<ITenantContext>().TenantId;
            seen.Add((call.Command.Tag, tenant));
            await call.Services.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({"job-" + call.Command.Tag}, {call.Command.Tag})", call.Token);
            return Result.Success();
        };
        await using var host = TenantHost.Create(services => {
            services.AddElarionSqliteTenantStores(_catalog, _directory);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, script);
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);

        var acme = await EnqueueAsync(host, "acme", "wile");
        var globex = await EnqueueAsync(host, "globex", "hank");
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(async () => await StateAsync(host, "acme", acme) == JobState.Succeeded
                                              && await StateAsync(host, "globex", globex) == JobState.Succeeded);

            seen.Should().BeEquivalentTo([("wile", "acme"), ("hank", "globex")]);
            (await host.ContactsAsync("acme", Ct)).Should().Contain("job-wile").And.NotContain("job-hank");
            (await host.ContactsAsync("globex", Ct)).Should().Contain("job-hank").And.NotContain("job-wile");
            // Each store has its own job: the other tenant does not see it.
            (await StateAsync(host, "acme", globex)).Should().BeNull();
            await Wait.UntilAsync(() => worker.WorkerIds.Count == 3);
            worker.WorkerIds.Keys.Should().BeEquivalentTo("acme", "globex", "");
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0104_FR002_UnderAStorePerTenant_AnEventIsDeliveredInTheStoreAndTheTenantOfItsPublish_WhateverAnotherStoreDoes() {
        var script = new EventScript();
        var seen = new ConcurrentBag<(string Tag, string? Tenant)>();
        script.Behavior = call => {
            seen.Add((call.Event.Tag, call.Services.GetRequiredService<ITenantContext>().TenantId));
            return Task.FromResult(Result.Success());
        };
        await using var host = TenantHost.Create(services => {
            services.AddElarionSqliteTenantStores(_catalog, _directory);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, new JobScript());
            services.AddSingleton(script);
            EventTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        });
        await host.MigrateAsync(Ct);
        foreach (var tenant in new[] { "acme", "broken", "globex" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        // One store without its table fails at every read; the others are delivered.
        await using (var broken = host.Enter("broken"))
            await broken.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync($"DROP TABLE elarion_queue_messages", Ct);

        await PublishAsync("acme", "wile");
        await PublishAsync("globex", "hank");
        var worker = host.Services.GetRequiredService<QueueWorker>();
        var logs = host.Services.GetRequiredService<JobLogs>();
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => seen.Count == 2 && logs.Has(LogLevel.Error, "broken"));
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }

        seen.Should().BeEquivalentTo([("wile", "acme"), ("hank", "globex")]);
        logs.Has(LogLevel.Error, "acme").Should().BeFalse();
        logs.Has(LogLevel.Error, "globex").Should().BeFalse();
        // In no tenant there is no store the event could wait in.
        await using var none = host.Services.CreateAsyncScope();
        var act = () => none.ServiceProvider.GetRequiredService<IIntegrationEventBus>().PublishAsync(new OrderPaid("nobody"), Ct).AsTask();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tenant*");

        async Task PublishAsync(string tenant, string tag) {
            await using var scope = host.Enter(tenant);
            await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>().PublishAsync(new OrderPaid(tag), Ct);
        }
    }

    [Fact]
    public async Task Spec0093_FR017_UnderAStorePerTenant_TheSharesHoldInsideEachStore_WhateverTheOtherStoreStarts() {
        var script = new JobScript();
        var started = new ConcurrentQueue<(string? Tenant, string Tag)>();
        script.Default = call => {
            started.Enqueue((call.Services.GetRequiredService<ITenantContext>().TenantId, call.Command.Tag));
            return Task.FromResult(Result.Success());
        };
        await using var host = TenantHost.Create(services => {
            services.AddElarionSqliteTenantStores(_catalog, _directory);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, script);
            TestJobs.AddTiers(services);
            services.Configure<QueuesOptions>(static options => {
                options.MaxConcurrency = 1;
                options.ByName[BatchJob.Queue] = new QueueOptions { Weight = 3 };
                options.ByName[TierJob.Premium] = new QueueOptions { Weight = 8 };
            });
        });
        await host.MigrateAsync(Ct);
        string[] tenants = ["acme", "globex"];
        foreach (var tenant in tenants) {
            await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
            await using var scope = host.Enter(tenant);
            var jobs = scope.ServiceProvider.GetRequiredService<IJobs>();
            for (var index = 0; index < 12; index++) {
                await jobs.EnqueueAsync(new TierJob("b"), Ct);
                await jobs.EnqueueAsync(new BatchJob("n"), Ct);
                await jobs.EnqueueAsync(new TierJob("p"), new JobOptions { Queue = TierJob.Premium }, Ct);
            }
        }

        var worker = host.Services.GetRequiredService<QueueWorker>();
        await Wait.UntilAsync(async () => {
            await worker.PollOnceAsync(Ct);
            return tenants.All(tenant => Order(tenant).Length >= 12);
        });

        foreach (var tenant in tenants) Order(tenant)[..12].Should().Be("ppnpppnpppnb", "the store of {0} counts alone", tenant);
        await Wait.UntilAsync(() => worker.RunningCount == 0);

        string Order(string tenant) {
            return string.Concat(started.Where(start => start.Tenant == tenant).Select(static start => start.Tag));
        }
    }

    [Fact]
    public async Task Spec0092_FR031_AJobOfTheApplicationsOwnStore_IsPostponed_KeptAndHoldsItsQueueThere() {
        var script = new JobScript { Default = static _ => Task.FromResult(Result.Success()) };
        await using var host = TenantHost.Create(services => {
            services.AddElarionSqliteTenantStores(_catalog, _directory);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, script);
            TestJobs.AddAcross(services);
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        script.On("busy", static _ => Task.FromResult(
            Result.Failure(AppError.RetryAfter(TimeSpan.FromHours(1), "Busy.", holdQueue: true))));
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            await using var scope = host.Services.CreateAsyncScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IJobs>();
            var postponed = await jobs.EnqueueAsync(new AcrossKeepJob("busy", "one"), Ct);
            await Wait.UntilAsync(async () => (await jobs.GetAsync(postponed.Id, Ct))!.Postponement is not null);

            var kept = await jobs.EnqueueAsync(new AcrossKeepJob("now", "one"), Ct);
            var beside = await jobs.EnqueueAsync(new AcrossJob("beside"), Ct);
            // In the same queue of a tenant's store, which the hold of the application's does not reach.
            var ofTenant = await EnqueueAsync(host, "acme", "wile");
            await Wait.UntilAsync(async () => await StateAsync(host, "acme", ofTenant) == JobState.Succeeded);
            var polls = worker.Polls;
            await Wait.UntilAsync(() => worker.Polls >= polls + 5);

            kept.Outcome.Should().Be(EnqueueOutcome.Kept);
            var waiting = (await jobs.GetAsync(postponed.Id, Ct))!;
            waiting.Postponement!.Count.Should().Be(1);
            waiting.DueAt.Should().BeAfter(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30));
            (await jobs.GetAsync(beside.Id, Ct))!.State.Should().Be(JobState.Waiting);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<Guid> EnqueueAsync(TenantHost host, string tenant, string tag) {
        await using var scope = host.Enter(tenant);
        return (await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new NoTransactionJob(tag), Ct)).Id;
    }

    private static async Task<JobState?> StateAsync(TenantHost host, string tenant, Guid id) {
        await using var scope = host.Enter(tenant);
        return (await scope.ServiceProvider.GetRequiredService<IJobs>().GetAsync(id, Ct))?.State;
    }
}
