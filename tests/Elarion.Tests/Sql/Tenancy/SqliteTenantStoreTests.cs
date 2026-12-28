using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Actors;
using Elarion.Actors.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A store per tenant on SQLite (ADR-0160, spec 0033): a file per tenant next to the catalog's, provisioned as one
/// resumable operation, served only inside its tenant and only while active and current, suspended, exported and erased;
/// the loop across tenants; and the same application as an instance for one tenant.
/// </summary>
public sealed class SqliteTenantStoreTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "elarion_tenants_" + Guid.NewGuid().ToString("N"));

    private TenantHost Host(bool newer = false, Action<TenantStoreOptions>? configure = null) {
        return TenantHost.Create(services => services.AddElarionSqliteTenantStores(_catalog, _directory, configure), newer);
    }

    private string FileOf(string tenantId) {
        return Path.Combine(_directory, tenantId + ".db");
    }

    [Fact]
    public async Task ProvisioningCreatesTheStoreRunsTheTenantsStepsAndMarksTheTenantActive() {
        await using var host = Host();
        await host.MigrateAsync(Ct);

        var tenant = await host.Stores.ProvisionAsync("acme", "Acme Ltd", Ct);

        tenant.State.Should().Be(TenantState.Active);
        tenant.Location.Should().Be(FileOf("acme"));
        tenant.DisplayName.Should().Be("Acme Ltd");
        tenant.Position.Streams.Should().ContainKey("Contacts").WhoseValue.Should().Be("2");
        File.Exists(FileOf("acme")).Should().BeTrue();
        (await TablesAsync(FileOf("acme"))).Should().Contain("contacts").And.NotContain("elarion_tenants");
        (await TablesAsync(SqlitePath(_catalog))).Should().Contain("elarion_tenants").And.NotContain("contacts");
        // The required data ran on the new store, and a step's scope is inside the tenant.
        (await host.ContactsAsync("acme", Ct)).Should().Equal("owner");
        host.Probe.Seen.Should().ContainSingle().Which.Should().Contain(FileOf("acme"));
    }

    [Fact]
    public async Task AProvisioningThatFailedHalfWayResumesWhenCalledAgain() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        host.Probe.Failing = true;

        var failed = () => host.Stores.ProvisionAsync("acme", cancellationToken: Ct);

        await failed.Should().ThrowAsync<Exception>();
        (await host.Catalog.FindAsync("acme", Ct))!.State.Should().Be(TenantState.Provisioning);
        await AssertRefusedAsync(host, "acme", TenantStoreRefusal.NotActive);

        host.Probe.Failing = false;
        var tenant = await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);

        tenant.State.Should().Be(TenantState.Active);
        (await host.ContactsAsync("acme", Ct)).Should().Equal("owner");
        (await host.Stores.ProvisionAsync("acme", cancellationToken: Ct)).State.Should().Be(TenantState.Active);
    }

    [Fact]
    public async Task AScopeWorksOnItsTenantsStoreOnly() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);

        await host.AddContactAsync("acme", "wile", Ct);

        (await host.ContactsAsync("acme", Ct)).Should().Equal("owner", "wile");
        (await host.ContactsAsync("globex", Ct)).Should().Equal("owner");
    }

    // Spec 0103, FR-020: a statement batch takes its connection from the session, so it runs in the scope's store.
    [Fact]
    public async Task ABatchRunsInTheStoreOfTheScopesTenant() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);

        await using (var scope = host.Enter("acme")) {
            var batch = scope.ServiceProvider.GetRequiredService<ISqlSession>().CreateBatch();
            batch.Execute($"INSERT INTO contacts (id, name) VALUES ('wile', 'wile')");
            var contacts = batch.QueryValues<string>($"SELECT id FROM contacts ORDER BY id");
            await batch.RunAsync(Ct);
            contacts.Value.Should().Equal("owner", "wile");
        }

        (await host.ContactsAsync("globex", Ct)).Should().Equal("owner");
    }

    [Fact]
    public async Task WithoutATenantTheSqlSessionHasNoDatabase() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);

        await AssertRefusedAsync(host, null, TenantStoreRefusal.NoTenant);
        await AssertRefusedAsync(host, "nobody", TenantStoreRefusal.UnknownTenant);

        await using var scope = host.Enter("acme");
        using (scope.ServiceProvider.GetRequiredService<ITenantContext>().SystemScope()) {
            var act = () => scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync($"SELECT 1", Ct);
            (await act.Should().ThrowAsync<TenantStoreUnavailableException>()).Which.Reason
                .Should().Be(TenantStoreRefusal.SystemScope);
        }
    }

    // ADR-0294
    [Fact]
    public async Task ATenantEnteredInsideTheSystemScope_WorksOnItsStore() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);

        await using var scope = host.Services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        using var system = tenant.SystemScope();
        using (tenant.Scope("acme")) (await session.ExecuteAsync($"UPDATE contacts SET name = name", Ct)).Should().Be(1);

        var act = () => session.ExecuteAsync($"SELECT 1", Ct);
        (await act.Should().ThrowAsync<TenantStoreUnavailableException>()).Which.Reason.Should().Be(TenantStoreRefusal.SystemScope);
    }

    [Fact]
    public async Task AScopeStaysWithTheTenantItFirstUsed() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);

        await using var scope = host.Enter("acme");
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        await session.ExecuteAsync($"SELECT 1", Ct);
        using var _ = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope("globex");

        var act = () => session.ExecuteAsync($"SELECT 1", Ct);

        await act.Should().ThrowAsync<TenantScopeViolationException>();
    }

    [Fact]
    public async Task TheCatalogSessionIsTheCatalogInAnyScope() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);

        foreach (var tenant in new[] { null, "acme" }) {
            await using var scope = host.Enter(tenant);
            var catalog = scope.ServiceProvider.GetRequiredService<ISqlCatalogSession>();
            var count = await catalog.QueryValueAsync<long>($"SELECT COUNT(*) FROM elarion_tenants", Ct);

            count.Should().Be(1);
            catalog.Should().NotBeSameAs(scope.ServiceProvider.GetRequiredService<ISqlSession>());
        }
    }

    [Fact]
    public async Task ASuspendedTenantIsRefusedUntilItIsActivated() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.AddContactAsync("acme", "wile", Ct);

        await host.Stores.SuspendAsync("acme", Ct);

        await AssertRefusedAsync(host, "acme", TenantStoreRefusal.NotActive);
        host.Services.GetRequiredService<TenantDataSources>().Count.Should().Be(0);
        File.Exists(FileOf("acme")).Should().BeTrue();

        await host.Stores.ActivateAsync("acme", Ct);

        (await host.ContactsAsync("acme", Ct)).Should().Equal("owner", "wile");
    }

    [Fact]
    public async Task AStoreBehindTheNodesPlanIsRefusedUntilThePlanRanOnIt() {
        await using (var older = Host()) {
            await older.MigrateAsync(Ct);
            await older.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        }

        await using var newer = Host(newer: true);
        await AssertRefusedAsync(newer, "acme", TenantStoreRefusal.Behind);

        var results = await newer.Stores.MigrateAllAsync(Ct);

        results.Should().ContainSingle().Which.Succeeded.Should().BeTrue();
        (await newer.ContactsAsync("acme", Ct)).Should().Equal("owner");
        (await newer.Catalog.FindAsync("acme", Ct))!.Position.Streams["Contacts"].Should().Be("3");

        // A node still on the older plan serves the newer store: a position is only ever raised.
        await using var older2 = Host();
        (await older2.ContactsAsync("acme", Ct)).Should().Equal("owner");
    }

    [Fact]
    public async Task TheHostsPlanRunsTheCatalogAndThenEveryActiveTenantsStore() {
        await using (var older = Host()) {
            await older.MigrateAsync(Ct);
            await older.Stores.ProvisionAsync("acme", cancellationToken: Ct);
            await older.Stores.ProvisionAsync("globex", cancellationToken: Ct);
            await older.Stores.SuspendAsync("globex", Ct);
        }

        await using var newer = Host(newer: true);
        var applied = await newer.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Where(step => step.Step.Version == "3").Should().ContainSingle();
        (await ColumnsAsync(FileOf("acme"), "contacts")).Should().Contain("email");
        (await ColumnsAsync(FileOf("globex"), "contacts")).Should().NotContain("email");

        // A suspended tenant is brought up to the plan when it is activated.
        await newer.Stores.ActivateAsync("globex", Ct);
        (await ColumnsAsync(FileOf("globex"), "contacts")).Should().Contain("email");
    }

    [Fact]
    public async Task TheLoopEntersEveryActiveTenantAFewAtATimeWithAResultEach() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        foreach (var id in new[] { "a", "b", "c", "d", "e" })
            await host.Stores.ProvisionAsync(id, cancellationToken: Ct);
        await host.Stores.SuspendAsync("e", Ct);
        var running = 0;
        var most = 0;

        // The loop is scoped (spec 0088, FR-028): it is resolved in the scope of the code that loops.
        await using var looping = host.Services.CreateAsyncScope();
        var loop = looping.ServiceProvider.GetRequiredService<ITenantLoop>();
        var results = await loop.ForEachTenantAsync(async (services, token) => {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            try {
                var tenant = services.GetRequiredService<ITenantContext>().TenantId!;
                await Task.Delay(20, token);
                if (tenant == "c") throw new InvalidOperationException("c fails");
                await services.GetRequiredService<ISqlSession>()
                    .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({"loop-" + tenant}, 'x')", token);
            }
            finally {
                Interlocked.Decrement(ref running);
            }
        }, new TenantLoopOptions { MaxConcurrency = 2 }, Ct);

        results.Select(r => r.TenantId).Should().Equal("a", "b", "c", "d");
        results.Single(r => r.TenantId == "c").Error.Should().BeOfType<InvalidOperationException>();
        results.Where(r => r.TenantId != "c").Should().OnlyContain(r => r.Succeeded);
        most.Should().BeLessThanOrEqualTo(2);
        (await host.ContactsAsync("a", Ct)).Should().Equal("loop-a", "owner");
        (await host.ContactsAsync("d", Ct)).Should().Equal("loop-d", "owner");
        (await host.ContactsAsync("c", Ct)).Should().Equal("owner");
    }

    [Fact]
    public async Task AnExportIsTheWholeStoreAsADatabaseFile() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.AddContactAsync("acme", "wile", Ct);
        var exported = Path.Combine(_directory, "export.db");

        await using (var file = File.Create(exported)) await host.Stores.ExportAsync("acme", file, Ct);

        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = exported, Pooling = false }.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM contacts";
        (await command.ExecuteScalarAsync(Ct)).Should().Be(2L);
    }

    [Fact]
    public async Task ErasingDeletesTheFileAndKeepsOnlyTheTenantsIdAndDates() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", "Acme Ltd", Ct);
        await host.Catalog.AddLoginAsync("user-1", "acme", Ct);

        await host.Stores.EraseAsync("acme", Ct);

        File.Exists(FileOf("acme")).Should().BeFalse();
        var erased = (await host.Catalog.FindAsync("acme", Ct))!;
        erased.State.Should().Be(TenantState.Erased);
        erased.Location.Should().BeNull();
        erased.DisplayName.Should().BeNull();
        (await host.Catalog.GetTenantsOfLoginAsync("user-1", Ct)).Should().BeEmpty();
        await AssertRefusedAsync(host, "acme", TenantStoreRefusal.NotActive);
        var again = () => host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await again.Should().ThrowAsync<InvalidOperationException>().WithMessage("*erased*");
        // Erasing again completes nothing more and fails nothing.
        await host.Stores.EraseAsync("acme", Ct);
    }

    [Fact]
    public async Task TheCatalogRecordsWhichTenantsALoginMayEnter() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);

        await host.Catalog.AddLoginAsync("user-1", "globex", Ct);
        await host.Catalog.AddLoginAsync("user-1", "acme", Ct);
        await host.Catalog.AddLoginAsync("user-1", "acme", Ct);

        (await host.Catalog.GetTenantsOfLoginAsync("user-1", Ct)).Should().Equal("acme", "globex");
        (await host.Catalog.RemoveLoginAsync("user-1", "acme", Ct)).Should().BeTrue();
        (await host.Catalog.GetTenantsOfLoginAsync("user-1", Ct)).Should().Equal("globex");
        var unknown = () => host.Catalog.AddLoginAsync("user-1", "nobody", Ct);
        await unknown.Should().ThrowAsync<InvalidOperationException>();
        (await host.Catalog.ListAsync(cancellationToken: Ct)).Select(t => t.TenantId).Should().Equal("acme", "globex");
    }

    [Fact]
    public async Task AnIdThatCannotNameAFileIsRefused() {
        await using var host = Host();
        await host.MigrateAsync(Ct);

        foreach (var id in new[] { "Acme", "../acme", "", "-acme", new string('a', 41) }) {
            TenantIds.IsValid(id).Should().BeFalse();
            var act = () => host.Stores.ProvisionAsync(id, cancellationToken: Ct);
            await act.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task AnInstanceForOneTenantRunsTheSameApplicationOnOneDatabase() {
        await using var host = Host(configure: options => options.Tenant = "acme");

        await host.MigrateAsync(Ct);

        var tenant = (await host.Catalog.FindAsync("acme", Ct))!;
        tenant.State.Should().Be(TenantState.Active);
        tenant.Location.Should().BeNull();
        (await TablesAsync(SqlitePath(_catalog))).Should().Contain("contacts").And.Contain("elarion_tenants");
        Directory.Exists(_directory).Should().BeFalse();
        // Every scope is inside the tenant, without entering it.
        await host.AddContactAsync(null!, "wile", Ct);
        (await host.ContactsAsync(null!, Ct)).Should().Equal("owner", "wile");
        await using (var scope = host.Enter(null)) {
            scope.ServiceProvider.GetRequiredService<ISqlCatalogSession>()
                .Should().BeSameAs(scope.ServiceProvider.GetRequiredService<ISqlSession>());
        }

        var other = () => host.Stores.ProvisionAsync("globex", cancellationToken: Ct);
        await other.Should().ThrowAsync<InvalidOperationException>().WithMessage("*instance of tenant 'acme'*");
        var erase = () => host.Stores.EraseAsync("acme", Ct);
        await erase.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task OnOneDatabaseTheWholePlanRunsOnTheCatalog() {
        var services = new ServiceCollection();
        services.AddElarionSqliteTenantStores(_catalog, _directory);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddStream(Steps.TenantSteps.Stream);
        });
        services.AddCodeMigration<Steps.ContactsTableStep>();

        OneDatabaseRegistration.ApplyAll(services);
        await using var provider = services.BuildServiceProvider();

        provider.GetService<ITenantStoreMigrator>().Should().BeNull();
        provider.CreateScope().ServiceProvider.GetRequiredService<ISqlDatabase>().Should().NotBeOfType<TenantStoreDatabase>();
        await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        (await TablesAsync(SqlitePath(_catalog))).Should().Contain("contacts").And.Contain("elarion_tenants");
    }

    // An actor has no tenant: its turn writes its snapshot on the catalog, where the scope's ISqlSession has no database
    // (ADR-0166). The table is made by hand, as the snapshot store's own step runs on PostgreSQL only.
    [Fact]
    public async Task AnActorsSnapshotIsWrittenWithoutATenantAndLivesInTheCatalog() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await using (var scope = host.Services.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<ISqlCatalogSession>().ExecuteAsync(
                $"CREATE TABLE elarion_actor_snapshots (actor_name TEXT NOT NULL, actor_key TEXT NOT NULL, state TEXT NOT NULL, updated_on_utc TEXT NOT NULL, version INTEGER NOT NULL, PRIMARY KEY (actor_name, actor_key))",
                Ct);
        }

        var store = new PostgreSqlActorSnapshotStore(host.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System);
        var key = new ActorSnapshotKey("Dunning", "acme/c1");

        var etag = await store.WriteAsync(key, "1", null, Ct);

        (await store.ReadAsync(key, Ct))!.ETag.Should().Be(etag);
        (await ListAsync(SqlitePath(_catalog), "SELECT actor_key FROM elarion_actor_snapshots")).Should().Equal("acme/c1");
        (await TablesAsync(FileOf("acme"))).Should().NotContain("elarion_actor_snapshots");
    }

    private static async Task AssertRefusedAsync(TenantHost host, string? tenantId, TenantStoreRefusal reason) {
        await using var scope = host.Enter(tenantId);
        var act = () => scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync($"SELECT 1", Ct);
        (await act.Should().ThrowAsync<TenantStoreUnavailableException>()).Which.Reason.Should().Be(reason);
    }

    private static void InterlockedMax(ref int target, int value) {
        int current;
        while ((current = Volatile.Read(ref target)) < value &&
               Interlocked.CompareExchange(ref target, value, current) != current) {
        }
    }

    private static string SqlitePath(string connectionString) {
        return new SqliteConnectionStringBuilder(connectionString).DataSource;
    }

    private static async Task<List<string>> TablesAsync(string path) {
        return await ListAsync(path, "SELECT name FROM sqlite_master WHERE type = 'table'");
    }

    private static async Task<List<string>> ColumnsAsync(string path, string table) {
        return await ListAsync(path, $"SELECT name FROM pragma_table_info('{table}')");
    }

    private static async Task<List<string>> ListAsync(string path, string sql) {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }
                .ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) names.Add(reader.GetString(0));
        return names;
    }
}
