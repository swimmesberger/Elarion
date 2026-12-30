using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// The database commands on a store per tenant (ADR-0166, spec 0037): <c>--store &lt;key&gt;</c>, <c>--all-stores</c> and
/// <c>--own-store</c> pick the databases <c>db migrate</c>, <c>db status</c>, <c>db seed</c> and <c>db reset</c> act on;
/// without one they act on the catalog and every active tenant's store. The stores are SQLite files.
/// </summary>
public sealed class TenantStoreCommandTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture>, IDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "elarion_tenant_commands_" + Guid.CreateVersion7().ToString("N"));

    private string Directory => Path.Combine(_root, "tenants");

    private ServiceCollection Services(bool newer = false) {
        var services = TenantHost.Register(s => s.AddElarionTenantStores(SqliteTenantStores.In(_catalog, Directory)), newer);
        services.AddSeedData<SeededContact>();
        return services;
    }

    /// <summary>The catalog migrated, and acme and globex provisioned on the older plan (Contacts at version 2).</summary>
    private async Task ProvisionAsync() {
        await using var host = TenantHost.Create(s => s.AddElarionTenantStores(SqliteTenantStores.In(_catalog, Directory)));
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);
    }

    [Fact]
    public async Task MigrateWithATenantMigratesThatStoreAloneAndRecordsWhereItStands() {
        await ProvisionAsync();

        var (exitCode, output) = await RunAsync(Services(newer: true), "db", "migrate", "--store", "acme");

        exitCode.Should().Be(0, output);
        output.Should().Contain("Store 'acme':").And.Contain("[Contacts]").And.NotContain("globex").And.NotContain("The application's own store:");
        await using var host = TenantHost.Create(s => s.AddElarionTenantStores(SqliteTenantStores.In(_catalog, Directory)), newer: true);
        (await host.Catalog.FindAsync("acme", Ct))!.Position.Streams["Contacts"].Should().Be("3");
        (await host.Catalog.FindAsync("globex", Ct))!.Position.Streams["Contacts"].Should().Be("2");
    }

    [Fact]
    public async Task StatusWithoutATargetChecksTheCatalogAndEveryActiveTenant() {
        await ProvisionAsync();
        var services = Services(newer: true);

        var pending = await RunAsync(services, "db", "status");

        pending.ExitCode.Should().Be(1, pending.Output);
        pending.Output.Should().Contain("The application's own store:").And.Contain("Store 'acme':").And.Contain("Store 'globex':");
        pending.Output.Should().Contain("pending   [Contacts]");

        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        var clean = await RunAsync(services, "db", "status", "--all-stores");
        clean.ExitCode.Should().Be(0, clean.Output);
        clean.Output.Should().NotContain("The application's own store:").And.Contain("Store 'globex':");
    }

    [Fact]
    public async Task StatusComparesEachStoreWithItsOwnSetOfTheSnapshot() {
        await ProvisionAsync();
        var services = Services();
        (await RunAsync(services, "db", "snapshot")).ExitCode.Should().Be(0);

        var clean = await RunAsync(services, "db", "status");
        clean.ExitCode.Should().Be(0, clean.Output);
        clean.Output.Split("The database matches the schema snapshot").Should().HaveCount(4, clean.Output);

        await ExecuteAsync(Path.Combine(Directory, "globex.db"), "ALTER TABLE contacts ADD COLUMN phone TEXT");
        var drifted = await RunAsync(services, "db", "status", "--store", "globex");
        drifted.ExitCode.Should().Be(1, drifted.Output);
        drifted.Output.Should().Contain("phone is in the database but not in the snapshot");
        (await RunAsync(services, "db", "status", "--store", "acme")).ExitCode.Should().Be(0);
    }

    [Fact]
    public async Task ResetWithATenantRebuildsThatStoreAndSeedsIt() {
        await ProvisionAsync();
        await using (var host = TenantHost.Create(s => s.AddElarionTenantStores(SqliteTenantStores.In(_catalog, Directory)))) {
            await host.AddContactAsync("acme", "wile", Ct);
            await host.AddContactAsync("globex", "wile", Ct);
        }

        var (exitCode, output) = await RunAsync(Services(), "db", "reset", "--store", "acme", "--seed");

        exitCode.Should().Be(0, output);
        await using var after = TenantHost.Create(s => s.AddElarionTenantStores(SqliteTenantStores.In(_catalog, Directory)));
        (await after.ContactsAsync("acme", Ct)).Should().Equal("owner", "seeded");
        (await after.ContactsAsync("globex", Ct)).Should().Equal("owner", "wile");
    }

    [Fact]
    public async Task ResetWithoutATargetDropsEveryTenantStoreAndTheCatalog() {
        await ProvisionAsync();

        var (exitCode, output) = await RunAsync(Services(), "db", "reset");

        exitCode.Should().Be(0, output);
        output.Should().Contain("Dropped every store.");
        File.Exists(Path.Combine(Directory, "acme.db")).Should().BeFalse();
        File.Exists(Path.Combine(Directory, "globex.db")).Should().BeFalse();
        await using var host = TenantHost.Create(s => s.AddElarionTenantStores(SqliteTenantStores.In(_catalog, Directory)));
        (await host.Catalog.ListAsync(cancellationToken: Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task SeedWithAllTenantsRunsTheSeedsInsideEachTenant() {
        await ProvisionAsync();

        var (exitCode, output) = await RunAsync(Services(), "db", "seed", "--all-stores");

        exitCode.Should().Be(0, output);
        await using var host = TenantHost.Create(s => s.AddElarionTenantStores(SqliteTenantStores.In(_catalog, Directory)));
        (await host.ContactsAsync("acme", Ct)).Should().Equal("owner", "seeded");
        (await host.ContactsAsync("globex", Ct)).Should().Equal("owner", "seeded");
    }

    [Fact]
    public async Task ATargetIsOneAtATimeAndNeedsAStorePerTenant() {
        await ProvisionAsync();
        var services = Services();

        (await RunAsync(services, "db", "status", "--store", "acme", "--own-store")).ExitCode.Should().Be(2);
        (await RunAsync(services, "db", "reset", "--own-store")).ExitCode.Should().Be(2);
        var unknown = await RunAsync(services, "db", "migrate", "--store", "nobody");
        unknown.ExitCode.Should().Be(1);
        unknown.Output.Should().Contain("nobody");

        var oneDatabase = new ServiceCollection();
        oneDatabase.AddElarionSqlite(fixture.CreateConnectionString());
        oneDatabase.AddElarionMigrations(options => options.ApplyOnStartup = false);
        var refused = await RunAsync(oneDatabase, "db", "migrate", "--store", "acme");
        refused.ExitCode.Should().Be(2, refused.Output);
        refused.Output.Should().Contain("one database");
    }

    [Fact]
    public async Task StatusReportsAnOrphanedStreamPerStoreAndDropStreamDropsItWhereverItIsRecorded() {
        await ProvisionAsync();
        await ExecuteAsync(Path.Combine(Directory, "acme.db"), "CREATE TABLE legacy_elarion_schema_history (id INTEGER)");
        var services = Services();

        var status = await RunAsync(services, "db", "status");
        status.ExitCode.Should().Be(0, status.Output);
        var acme = status.Output[status.Output.IndexOf("Store 'acme':", StringComparison.Ordinal)..status.Output.IndexOf("Store 'globex':", StringComparison.Ordinal)];
        acme.Should().Contain("orphaned  legacy.elarion_schema_history").And.Contain("'db drop-stream legacy'");
        status.Output.Split("orphaned").Should().HaveCount(2, "only acme's store records the stream");

        var (exitCode, output) = await RunAsync(services, "db", "drop-stream", "legacy");

        exitCode.Should().Be(0, output);
        output.Should().Contain("The application's own store:").And.Contain("No migration history is recorded in schema 'legacy' here")
            .And.Contain("Dropped the migration history of the stream in schema 'legacy'");
        (await RunAsync(services, "db", "status", "--store", "acme")).Output.Should().NotContain("orphaned");
        (await RunAsync(services, "db", "drop-stream", "legacy", "--store", "acme")).ExitCode.Should().Be(1);
    }

    [Fact]
    public async Task AnInstancePerTenantTakesItsOneTenantAndKeepsTheConfiguredDatabase() {
        var instance = TenantHost.Register(
            s => s.AddElarionTenantStores(SqliteTenantStores.In(_catalog, Directory), options => options.Tenant = "acme"));

        (await RunAsync(instance, "db", "migrate", "--own-store")).ExitCode.Should().Be(0);
        var migrated = await RunAsync(instance, "db", "migrate", "--store", "acme");
        migrated.ExitCode.Should().Be(0, migrated.Output);
        (await RunAsync(instance, "db", "status", "--all-stores")).Output.Should().Contain("Store 'acme':");

        var other = await RunAsync(instance, "db", "migrate", "--store", "globex");
        other.ExitCode.Should().Be(1);
        other.Output.Should().Contain("instance of tenant 'acme'");
        var reset = await RunAsync(instance, "db", "reset", "--store", "acme");
        reset.ExitCode.Should().Be(1);
        reset.Output.Should().Contain("configured database");
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        try {
            System.IO.Directory.Delete(_root, true);
        }
        catch (IOException) {
            // Best-effort temp cleanup.
        }
    }

    private async Task<(int ExitCode, string Output)> RunAsync(IServiceCollection services, params string[] args) {
        System.IO.Directory.CreateDirectory(_root);
        var output = new StringWriter();
        var environment = new CommandEnvironment { ContentRootPath = _root };
        var exitCode = await ElarionCommands.RunAsync(services, environment, args, output, Ct);
        return (exitCode ?? -1, output.ToString());
    }

    private static async Task ExecuteAsync(string path, string sql) {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Seed data that adds a contact to the store of the scope it runs in.</summary>
    private sealed class SeededContact : ISeedData {
        public string Description => "a seeded contact";

        public async Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
            await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"INSERT INTO contacts (id, name) VALUES ('seeded', 'Seeded') ON CONFLICT (id) DO NOTHING",
                cancellationToken);
        }
    }

    private sealed class CommandEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "Elarion.Tests";

        public string ContentRootPath { get; set; } = "";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
