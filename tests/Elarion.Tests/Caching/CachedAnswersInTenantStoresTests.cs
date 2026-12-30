using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Identity;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Authorization;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Caching;

/// <summary>
/// Two nodes with a database per tenant (spec 0150, FR-018, FR-022, FR-023): nobody listens on a tenant's database, so the eviction goes
/// out on the catalog's once the command has committed, and reaches the results of its tenant only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CachedAnswersInTenantStoresTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture>, IAsyncLifetime {
    private readonly CacheProbe _probeHere = new(), _probeThere = new();
    private TenantHost _here = null!, _there = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        (_here, _there) = (Create(_probeHere), Create(_probeThere));
        await _here.MigrateAsync(Ct);
        string[] tenants = ["acme", "globex"];
        foreach (var tenant in tenants) {
            await _here.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
            await using var scope = _here.Enter(tenant);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            await session.ExecuteAsync($"CREATE TABLE cache_notes (id text PRIMARY KEY, name text NOT NULL)", Ct);
            await session.ExecuteAsync($"INSERT INTO cache_notes (id, name) VALUES ({"1"}, {"old"})", Ct);
        }

        foreach (var tenant in tenants)
        foreach (var (host, probe) in ((TenantHost, CacheProbe)[])[(_here, _probeHere), (_there, _probeThere)])
            await Wait.UntilAsync(async () => {
                await QueryAsync(host, tenant);
                var reads = probe.Reads;
                await QueryAsync(host, tenant);
                return probe.Reads == reads;
            });

        TenantHost Create(CacheProbe probe) {
            return TenantHost.Create(services => {
                services.AddLogging();
                services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
                services.AddSeveralNodes();
                services.AddElarionHandlerCaching();
                services.AddElarionHandlerSender();
                services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
                services.AddSingleton(probe);
                Fixtures.ElarionAssemblyServices.Register(services);
                CacheTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
            });
        }
    }

    public async ValueTask DisposeAsync() {
        if (_here is not null) await _here.DisposeAsync();
        if (_there is not null) await _there.DisposeAsync();
    }

    [Fact]
    public async Task Spec0150_FR023_ACommandInATenant_EvictsOnBothNodes_AndOnlyInThatTenant() {
        (await RenameAsync("acme", "new")).IsSuccess.Should().BeTrue();

        (await QueryAsync(_here, "acme")).Should().Be("new", "the command waits until its own node has evicted");
        await Wait.UntilAsync(async () => await QueryAsync(_there, "acme") == "new");
        var (here, there) = (_probeHere.Reads, _probeThere.Reads);
        (await QueryAsync(_here, "globex")).Should().Be("old");
        (await QueryAsync(_there, "globex")).Should().Be("old");
        (_probeHere.Reads, _probeThere.Reads).Should().Be((here, there), "the other tenant keeps its results");
    }

    [Fact]
    public async Task Spec0150_FR002_ACommandInATenantThatIsRolledBack_EvictsNothing() {
        (await RenameAsync("acme", "never", CommandEnd.Fails)).IsSuccess.Should().BeFalse();

        (await _here.Services.GetRequiredService<INodeHints>().CatchUpAsync(Ct)).Should().BeTrue();
        (await _there.Services.GetRequiredService<INodeHints>().CatchUpAsync(Ct)).Should().BeTrue();
        var (here, there) = (_probeHere.Reads, _probeThere.Reads);
        (await QueryAsync(_here, "acme")).Should().Be("old");
        (await QueryAsync(_there, "acme")).Should().Be("old");
        (_probeHere.Reads, _probeThere.Reads).Should().Be((here, there));
    }

    private async Task<Result<string>> RenameAsync(string tenant, string name, CommandEnd end = CommandEnd.Succeeds) {
        await using var scope = _here.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<IHandler<RenameCacheNote.Command, Result<string>>>()
            .HandleAsync(new RenameCacheNote.Command("1", name, end), Ct);
    }

    private static async Task<string?> QueryAsync(TenantHost host, string tenant) {
        await using var scope = host.Enter(tenant);
        return (await scope.ServiceProvider.GetRequiredService<IHandler<GetCacheNote.Query, Result<string>>>()
            .HandleAsync(new GetCacheNote.Query("1"), Ct)).Value;
    }
}
