using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Jobs;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// Spec 0088, FR-028: the loop across tenants is a scoped service, and it reads from the scope it is resolved from whether
/// a schedule's job runs there in a tenant's store, where it refuses as spec 0069, FR-023, says. That fact belongs to the
/// job's scope (ADR-0247), not to the execution flow. The tests that run a schedule's job against a database are in
/// <see cref="TenantScheduleTests"/>.
/// </summary>
public sealed class TenantLoopScopeTests {
    private const string Schedule = "reports.daily";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0088_FR028_TheLoopAcrossTenants_IsAScopedService() {
        var services = new ServiceCollection();

        services.AddElarionTenantStores(SqliteTenantStores.In("Data Source=unused.db", "unused"));

        services.Single(static descriptor => descriptor.ServiceType == typeof(ITenantLoop)).Lifetime
            .Should().Be(ServiceLifetime.Scoped);
    }

    [Fact]
    public async Task Spec0088_FR028_InTheScopeOfAScheduledJobInATenantsStore_TheLoopRefuses_BeforeItListsATenant() {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<JobRun>();
        job.ScheduledInEveryStore = Schedule;
        var catalog = new ListingCatalog();
        var loop = new TenantLoop(scope.ServiceProvider, catalog, job, null);

        var act = async () => await loop.ForEachTenantAsync(static (_, _) => Task.CompletedTask, cancellationToken: Ct);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*'{Schedule}'*already runs the job in every tenant's store*");
        catalog.Lists.Should().Be(0);
    }

    [Fact]
    public async Task Spec0088_FR028_AnotherScope_StartedWhileTheScheduledJobRuns_IsNoJobsScope_AndItsLoopRuns() {
        // On the execution flow, a task the job started inherited the mark, and so did every scope it created, whatever
        // it did. The mark is the job's scope's now: a scope of its own is not that job's run.
        await using var provider = Provider();
        await using var jobScope = provider.CreateAsyncScope();
        jobScope.ServiceProvider.GetRequiredService<JobRun>().ScheduledInEveryStore = Schedule;
        var catalog = new ListingCatalog();

        var results = await Task.Run(async () => {
            await using var own = provider.CreateAsyncScope();
            var loop = new TenantLoop(own.ServiceProvider, catalog, own.ServiceProvider.GetRequiredService<JobRun>(), null);
            return await loop.ForEachTenantAsync(static (_, _) => Task.CompletedTask, cancellationToken: Ct);
        }, Ct);

        results.Should().BeEmpty();
        catalog.Lists.Should().Be(1);
    }

    [Fact]
    public async Task Spec0088_FR028_AJobScopeWithoutASchedule_LoopsAcrossTheTenants() {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        var catalog = new ListingCatalog();
        var loop = new TenantLoop(scope.ServiceProvider, catalog, scope.ServiceProvider.GetRequiredService<JobRun>(), null);

        await loop.ForEachTenantAsync(static (_, _) => Task.CompletedTask, cancellationToken: Ct);

        catalog.Lists.Should().Be(1);
    }

    private static ServiceProvider Provider() {
        return new ServiceCollection().AddElarionJobContext()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>A catalog with no tenant, which counts how often the loop listed the tenants.</summary>
    private sealed class ListingCatalog : ITenantCatalog {
        private int _lists;

        public int Lists => _lists;

        public Task<IReadOnlyList<TenantInfo>> ListAsync(TenantState? state = null,
            CancellationToken cancellationToken = default) {
            Interlocked.Increment(ref _lists);
            return Task.FromResult<IReadOnlyList<TenantInfo>>([]);
        }

        public Task<TenantInfo?> FindAsync(string tenantId, CancellationToken cancellationToken = default) {
            throw new NotSupportedException();
        }

        public Task AddLoginAsync(string loginId, string tenantId, CancellationToken cancellationToken = default) {
            throw new NotSupportedException();
        }

        public Task<bool> RemoveLoginAsync(string loginId, string tenantId, CancellationToken cancellationToken = default) {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<string>> GetTenantsOfLoginAsync(string loginId,
            CancellationToken cancellationToken = default) {
            throw new NotSupportedException();
        }
    }
}
