using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Jobs;
using Elarion.Pipeline;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Elarion.Tests.DurableObjects;

/// <summary>
/// The base of the durable object suites (spec 0074): nodes of their own on a fresh PostgreSQL database per test, with the
/// test objects, a fake clock, and the alarms run by the test support's drain.
/// </summary>
public abstract class DurableObjectTestBase(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    protected static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    protected FakeTimeProvider Clock { get; } = new(Start);

    /// <summary>
    /// A node with the test objects. <paramref name="lockTimeout"/> replaces the host's lock timeout; <paramref name="drain"/>
    /// false keeps the host's job worker.
    /// </summary>
    protected Task<JobTestHost> ObjectHostAsync(TimeSpan? lockTimeout = null, bool tenants = false, bool drain = true,
        bool fakeClock = true, Action<IServiceCollection>? configure = null) {
        return HostAsync(configure: Registration(lockTimeout, tenants, drain, fakeClock, configure));
    }

    /// <summary>Another node of <paramref name="host"/>'s deployment, with the same objects.</summary>
    protected JobTestHost ObjectPeer(JobTestHost host, TimeSpan? lockTimeout = null, bool tenants = false, bool drain = true,
        bool fakeClock = true) {
        return Peer(host, Registration(lockTimeout, tenants, drain, fakeClock, null));
    }

    private Action<IServiceCollection> Registration(TimeSpan? lockTimeout, bool tenants, bool drain, bool fakeClock,
        Action<IServiceCollection>? configure) {
        return services => {
            if (fakeClock) services.AddSingleton<TimeProvider>(Clock);
            if (lockTimeout is not null)
                services.AddSingleton(new TransactionOptions { LockTimeout = lockTimeout });
            if (tenants) {
                services.AddSingleton<ITenantResolver, NoTenantResolver>();
                services.AddElarionTenantScoping();
            }

            DurableObjectTestRegistration.Add(services, drain);
            configure?.Invoke(services);
        };
    }

    protected static ICounter CounterOf(StoreScope scope, string key) {
        return scope.Get<IDurableObjects>().Get<ICounter>(key);
    }

    protected static IPairing PairingOf(StoreScope scope, Guid key) {
        return scope.Get<IDurableObjects>().Get<IPairing>(key);
    }

    /// <summary>Calls <paramref name="call"/> on a scope of its own, outside a transaction, in <paramref name="tenant"/>.</summary>
    protected static async Task<T> OnScopeAsync<T>(JobTestHost host, Func<StoreScope, Task<T>> call, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await call(scope);
    }

    /// <summary>The number of rows of the object; 0 or 1.</summary>
    protected static Task<long> RowsAsync(JobTestHost host, string name, string key, string tenant = "") {
        return host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_durable_objects WHERE tenant_id = {tenant} AND name = {name} AND key = {key}");
    }

    /// <summary>The stored state's text of the object; empty without a row or a state.</summary>
    protected static Task<string> StateTextAsync(JobTestHost host, string name, string key, string tenant = "") {
        return host.ValueAsync<string>(
            $"""
             SELECT coalesce((SELECT state::text FROM elarion_durable_objects
                              WHERE tenant_id = {tenant} AND name = {name} AND key = {key}), '')
             """);
    }

    /// <summary>Writes the object's row as another version of the code left it.</summary>
    protected static Task<int> StoreRowAsync(JobTestHost host, string name, string key, string? state,
        DateTimeOffset? alarm = null, string tenant = "") {
        return host.ExecuteAsync(
            $"""
             INSERT INTO elarion_durable_objects (tenant_id, name, key, state, version, alarm_on_utc, updated_on_utc)
             VALUES ({tenant}, {name}, {key}, {state}::json, 1, {alarm}, {DateTimeOffset.UtcNow})
             """);
    }

    /// <summary>The jobs of the alarms of <paramref name="name"/>'s objects in <paramref name="state"/>.</summary>
    protected static Task<long> AlarmJobsAsync(JobTestHost host, string name, string state = "waiting") {
        return host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_jobs WHERE name = {name + ".alarm"} AND state = {state}");
    }

    /// <summary>Runs what is due by the test's clock, without a worker (FR-031).</summary>
    internal static async Task<IReadOnlyList<JobAttemptReport>> DrainAsync(JobTestHost host) {
        return await host.Services.GetRequiredService<IJobTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }
}
