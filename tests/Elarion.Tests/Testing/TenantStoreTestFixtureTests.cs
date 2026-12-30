using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>The tenant store fixture on SQLite: the catalog a file, the tenants' files in a folder beside it.</summary>
public sealed class SqliteTenantStoreTestFixtureTests : TenantStoreTestFixtureScenarios {
    protected override TestDatabaseServer Server => SqliteTestServer.Default;

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(SqliteTenantStores.In(database.ConnectionString, database.TenantDirectory!));
    }
}

/// <summary>The tenant store fixture on PostgreSQL: a database per tenant beside the catalog on the test server.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlTenantStoreTestFixtureTests : TenantStoreTestFixtureScenarios {
    protected override TestDatabaseServer Server => PostgreSqlTestServer.Default;

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
    }
}

/// <summary>
/// The test fixture for a store per tenant (ADR-0166, spec 0037) on every provider: the declared tenants are
/// provisioned with the catalog, a test scope inside a tenant rolls back, a reset empties the declared tenants' stores and
/// forgets the tenants a test provisioned, and a database from the pool comes back with its tenants clean. The plan is
/// the tenancy tests' (the contacts table and the owner contact as required data).
/// </summary>
public abstract class TenantStoreTestFixtureScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract TestDatabaseServer Server { get; }

    /// <summary>Registers a store per tenant whose catalog is <paramref name="database"/>.</summary>
    protected abstract void AddTenantStores(IServiceCollection services, ElarionTestDatabase database);

    [Fact]
    public async Task InitializeProvisionsTheDeclaredTenants() {
        await using var host = await StartAsync();

        var catalog = host.Services.GetRequiredService<ITenantCatalog>();
        (await catalog.ListAsync(TenantState.Active, Ct)).Select(t => t.TenantId).Should().Equal("acme", "globex");
        (await ContactsAsync(host, "acme")).Should().Equal("owner");
        (await ContactsAsync(host, "globex")).Should().Equal("owner");
    }

    [Fact]
    public async Task ATestScopeInsideATenantRollsBackAndTouchesNoOtherTenant() {
        await using var host = await StartAsync();

        await using (var scope = await host.BeginScopeAsync("acme", cancellationToken: Ct)) {
            var unitOfWork = scope.GetRequiredService<IUnitOfWork>();
            await using (var handler = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                await scope.GetRequiredService<ISqlSession>()
                    .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ('wile', 'Wile')", Ct);
                await handler.CommitAsync(Ct);
            }

            (await scope.GetRequiredService<ISqlSession>().QueryValueAsync<long>($"SELECT count(*) FROM contacts", Ct))
                .Should().Be(2, "the scope sees its own writes");
        }

        (await ContactsAsync(host, "acme")).Should().Equal("owner");
        (await ContactsAsync(host, "globex")).Should().Equal("owner");
    }

    [Fact]
    public async Task AResetEmptiesTheDeclaredStoresAndForgetsTheTenantsATestProvisioned() {
        await using var host = await StartAsync();
        var stores = host.Services.GetRequiredService<ITenantStores>();
        var catalog = host.Services.GetRequiredService<ITenantCatalog>();
        await host.RunInScopeAsync("acme", (services, ct) => services.GetRequiredService<ISqlSession>()
            .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ('wile', 'Wile')", ct), cancellationToken: Ct);
        await stores.ProvisionAsync("initech", cancellationToken: Ct);
        await stores.SuspendAsync("globex", Ct);

        await host.ResetAsync(Ct);

        (await ContactsAsync(host, "acme")).Should().Equal("owner");
        (await catalog.ListAsync(TenantState.Active, Ct)).Select(t => t.TenantId).Should().Equal("acme", "globex");
        (await catalog.FindAsync("initech", Ct)).Should().BeNull("a test's tenant is forgotten");
        (await stores.ProvisionAsync("initech", cancellationToken: Ct)).State.Should().Be(TenantState.Active,
            "its id can be provisioned again");
    }

    [Fact]
    public async Task ADatabaseFromThePoolComesBackWithItsTenantsClean() {
        var pool = "tenant-pool-" + Guid.CreateVersion7().ToString("N");
        string name;
        await using (var first = await StartAsync(pool)) {
            name = first.Database.Name;
            await first.RunInScopeAsync("globex", (services, ct) => services.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ('wile', 'Wile')", ct), cancellationToken: Ct);
        }

        await using var second = await StartAsync(pool);

        second.Database.Name.Should().Be(name, "the pool hands the catalog back");
        (await ContactsAsync(second, "globex")).Should().Equal("owner");
    }

    private async Task<Host> StartAsync(string? pool = null) {
        var host = new Host(this, pool ?? "tenant-pool-" + Guid.CreateVersion7().ToString("N"));
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    private static Task<List<string>> ContactsAsync(Host host, string tenantId) {
        return host.RunInScopeAsync(tenantId, async (services, ct) => {
            var connection = await services.GetRequiredService<ISqlSession>().GetConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT id FROM contacts ORDER BY id";
            await using var reader = await command.ExecuteReaderAsync(ct);
            var ids = new List<string>();
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
            return ids;
        }, cancellationToken: Ct);
    }

    /// <summary>A host with a store per tenant over the leased catalog, with the tenancy tests' plan.</summary>
    private sealed class Host(TenantStoreTestFixtureScenarios scenarios, string pool)
        : TenantStoreTestFixture(scenarios.Server, "acme", "globex") {
        private ServiceProvider? _provider;

        protected override string DatabasePool => pool;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
            CancellationToken cancellationToken) {
            var services = TenantHost.Register(s => {
                s.AddLogging();
                scenarios.AddTenantStores(s, database);
            });
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
