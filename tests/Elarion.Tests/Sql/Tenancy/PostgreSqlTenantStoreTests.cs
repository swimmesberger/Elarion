using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings;
using Elarion.Settings.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Coordination;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A store per tenant on PostgreSQL (ADR-0160, spec 0033): a database per tenant on the catalog's server, created at
/// provisioning, served through a pool of its own, exported with <c>pg_dump</c> and dropped at erasure.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlTenantStoreTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TenantHost Host(string catalog, bool newer = false) {
        return TenantHost.Create(services => services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog)), newer);
    }

    [Fact]
    public async Task ATenantsStoreIsADatabaseOfItsOwnFromProvisioningToErasure() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        var catalogName = new NpgsqlConnectionStringBuilder(catalog).Database!;
        await using var host = Host(catalog);
        await host.MigrateAsync(Ct);

        var acme = await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);
        await host.AddContactAsync("acme", "wile", Ct);

        acme.Location.Should().Be(catalogName + "_acme");
        (await DatabasesAsync(catalog)).Should().Contain([catalogName + "_acme", catalogName + "_globex"]);
        (await host.ContactsAsync("acme", Ct)).Should().Equal("owner", "wile");
        (await host.ContactsAsync("globex", Ct)).Should().Equal("owner");

        using (var dump = new MemoryStream()) {
            await host.Stores.ExportAsync("acme", dump, Ct);
            var script = Encoding.UTF8.GetString(dump.ToArray());
            script.Should().Contain("CREATE TABLE public.contacts").And.Contain("wile");
        }

        await host.Stores.EraseAsync("acme", Ct);

        (await DatabasesAsync(catalog)).Should().NotContain(catalogName + "_acme").And.Contain(catalogName + "_globex");
        (await host.Catalog.FindAsync("acme", Ct))!.State.Should().Be(TenantState.Erased);
    }

    // Both can wait for a checkpoint, which takes longer than a command's timeout on a busy server, and a DROP DATABASE
    // that the timeout cancels can leave a database that PostgreSQL refuses to connect to.
    [Fact]
    public async Task CreatingAndDroppingAStoreOutlastTheCommandTimeout() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using var services = new ServiceCollection().AddLogging()
            .AddElarionTenantStores(PostgreSqlTenantStores.On(
                new NpgsqlConnectionStringBuilder(catalog) { CommandTimeout = 1 }.ConnectionString))
            .BuildServiceProvider();
        var stores = services.GetRequiredService<ITenantStoreProvider>();
        var store = stores.Locate("acme");
        var wait = TimeSpan.FromSeconds(2);

        await fixture.KeepWaitingAsync("template1", wait, () => stores.CreateAsync(store, Ct), Ct);
        (await DatabasesAsync(catalog)).Should().Contain(store);

        await fixture.KeepWaitingAsync(store, wait, () => stores.DropAsync(store, Ct), Ct);
        (await DatabasesAsync(catalog)).Should().NotContain(store);
    }

    [Fact]
    public async Task ANewerNodeMigratesEveryTenantDatabaseAfterTheCatalog() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using (var older = Host(catalog)) {
            await older.MigrateAsync(Ct);
            await older.Stores.ProvisionAsync("acme", cancellationToken: Ct);
            await older.Stores.ProvisionAsync("globex", cancellationToken: Ct);
        }

        await using var newer = Host(catalog, newer: true);
        await newer.MigrateAsync(Ct);

        foreach (var tenant in new[] { "acme", "globex" }) {
            (await newer.Catalog.FindAsync(tenant, Ct))!.Position.Streams["Contacts"].Should().Be("3");
            (await newer.ContactsAsync(tenant, Ct)).Should().Equal("owner");
        }
    }

    // No node listens on a tenant's database, so the hint goes through the catalog once the unit of work has committed.
    [Fact]
    public async Task Spec0150_FR018_ASettingsWriteInATenantStore_FiresTheWatchesOfAnotherNode() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
            services.AddElarionSqlSettings();
            services.AddSeveralNodes();
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await using var other = HintNode.On(catalog, configure: static services => services.AddElarionSettings());
        await other.Services.HearsSettingsAsync(Ct);
        var changed = other.Services.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.Global, "app.theme");

        await using (var scope = host.Enter("acme")) {
            await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.ServiceProvider.GetRequiredService<ISettingsStore>()
                .SetAsync(SettingsScope.Global, "app.theme", "dark", null, cancellationToken: Ct);
            (await other.Hints.CatchUpAsync(Ct)).Should().BeTrue();
            changed.HasChanged.Should().BeFalse();
            await transaction.CommitAsync(Ct);
        }

        await Wait.UntilAsync(() => changed.HasChanged);
    }

    private static async Task<List<string>> TablesAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT table_name::text FROM information_schema.tables WHERE table_schema = 'public'", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var names = new List<string>();
        while (await reader.ReadAsync(Ct)) names.Add(reader.GetString(0));
        return names;
    }

    private async Task<List<string>> DatabasesAsync(string catalog) {
        await using var connection = new NpgsqlConnection(catalog);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT datname FROM pg_database", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var names = new List<string>();
        while (await reader.ReadAsync(Ct)) names.Add(reader.GetString(0));
        return names;
    }
}
