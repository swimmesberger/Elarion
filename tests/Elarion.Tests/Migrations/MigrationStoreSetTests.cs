using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Migrations.StreamSteps.Billing;
using Elarion.Tests.Migrations.StreamSteps.Contacts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The two sets of steps of a plan (ADR-0160): a stream says whether it runs on the catalog or on the tenant's store,
/// a runner of one set runs that set only, and the runner of <c>AddElarionMigrations</c> runs the catalog's set and then
/// hands over to the tenant stores when a store per tenant is registered.
/// </summary>
public sealed class MigrationStoreSetTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly MigrationStream CatalogStream = new() {
        Name = "Billing",
        HistoryTableName = "billing_history",
        Store = MigrationStore.Catalog,
        Scopes = [new MigrationStreamScope(typeof(BillingStep).Assembly, typeof(BillingStep).Namespace)]
    };

    private static readonly MigrationStream TenantStream = new() {
        Name = "Contacts",
        HistoryTableName = "contacts_history",
        Scopes = [new MigrationStreamScope(typeof(ContactsStep).Assembly, typeof(ContactsStep).Namespace)]
    };

    [Fact]
    public async Task ARunnerOfOneSetRunsTheStreamsOfThatSetOnly() {
        var catalog = fixture.CreateConnectionString();
        var tenant = fixture.CreateConnectionString();
        await using var provider = Services(catalog);
        var factory = provider.GetRequiredService<MigrationRunnerFactory>();

        var catalogSteps = await factory.Create(Database(catalog, factory), MigrationStore.Catalog).MigrateAsync(Ct);
        var tenantSteps = await factory.Create(Database(tenant, factory), MigrationStore.Tenant).MigrateAsync(Ct);

        catalogSteps.Select(s => s.Step.Stream).Should().AllBe("Billing");
        tenantSteps.Select(s => s.Step.Stream).Should().BeEquivalentTo(["Contacts", null]);
        (await TablesAsync(catalog)).Should().Contain("billing_history").And.NotContain("contacts_history");
        (await TablesAsync(tenant)).Should().Contain("contacts_history").And.NotContain("billing_history");
    }

    [Fact]
    public async Task ARunnerOfBothSetsRunsEveryStreamOnOneDatabase() {
        var database = fixture.CreateConnectionString();
        await using var provider = Services(database);

        var applied = await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(s => s.Step.Stream).Distinct().Should().BeEquivalentTo(["Billing", "Contacts", null]);
        provider.GetRequiredService<IMigrationRunner>().DescribePlan()
            .Single(s => s.Name == "Billing").Store.Should().Be(MigrationStore.Catalog);
    }

    [Fact]
    public async Task ABaselineOfAStreamOfTheOtherSetIsRefused() {
        var database = fixture.CreateConnectionString();
        await using var provider = Services(database);
        var factory = provider.GetRequiredService<MigrationRunnerFactory>();
        var runner = factory.Create(Database(database, factory), MigrationStore.Tenant);

        var act = () => runner.BaselineAsync("1", stream: "Billing", cancellationToken: Ct);

        await act.Should().ThrowAsync<MigrationException>().WithMessage("*Billing*catalog's steps*tenant store's*");
    }

    [Fact]
    public async Task WithTenantStores_TheRunnerRunsTheCatalogAndThenTheTenantStores() {
        var catalog = fixture.CreateConnectionString();
        var migrator = new RecordingMigrator();
        await using var provider = Services(catalog, services => services.AddSingleton<ITenantStoreMigrator>(migrator));

        var applied = await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        applied.Select(s => s.Step.Stream).Should().AllBe("Billing");
        migrator.Calls.Should().Be(1);
        (await TablesAsync(catalog)).Should().NotContain("contacts_history");
        provider.GetRequiredService<IMigrationRunner>().DescribePlan().Select(s => s.Name).Should().Equal("Billing");
    }

    [Fact]
    public void APositionCoversWhatItsPlanRequires() {
        var plan = new List<MigrationStreamInfo> {
            Stream("Billing", "1", "2"),
            Stream(null, "20260101", "20260301")
        };
        var required = MigrationPosition.Of(plan);

        required.ToString().Should().Be("=20260301\nBilling=2");
        MigrationPosition.Parse(required.ToString()).Should().Be(required);
        MigrationPosition.Parse("=20260301\nBilling=2\nNewer=7").Covers(required).Should().BeTrue();
        MigrationPosition.Parse("=20260101\nBilling=2").Covers(required).Should().BeFalse();
        MigrationPosition.Parse("=20260301").Covers(required).Should().BeFalse();
        MigrationPosition.Empty.Covers(MigrationPosition.Empty).Should().BeTrue();
    }

    [Fact]
    public void AMergeNeverLowersAStream() {
        var newer = MigrationPosition.Parse("=3\nBilling=1.10");
        var older = MigrationPosition.Parse("=2\nBilling=1.9\nContacts=4");

        newer.Merge(older).ToString().Should().Be("=3\nBilling=1.10\nContacts=4");
    }

    private static MigrationStreamInfo Stream(string? name, params string[] versions) {
        return new MigrationStreamInfo {
            Name = name,
            History = new MigrationHistoryLocation { TableName = "h" },
            Steps = [
                .. versions.Select(v => new MigrationStepInfo { Kind = "code", Name = v, Version = v, Description = v }),
                new MigrationStepInfo { Kind = "sql", Name = "R__x", Description = "repeatable" }
            ]
        };
    }

    private static ServiceProvider Services(string connectionString, Action<IServiceCollection>? configure = null) {
        var services = new ServiceCollection();
        services.AddElarionSqlite(connectionString);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddStream(CatalogStream);
            options.AddStream(TenantStream);
            options.AddCodeMigrations(
                new BillingStep("1"),
                new ContactsStep("1", "CREATE TABLE contacts (id TEXT PRIMARY KEY)"),
                new ApplicationStep());
        });
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static IMigrationDatabase Database(string connectionString, MigrationRunnerFactory factory) {
        return new SqliteMigrationDatabaseFactory(connectionString).Create(factory.Options, NullLogger.Instance);
    }

    private static async Task<List<string>> TablesAsync(string connectionString) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) tables.Add(reader.GetString(0));
        return tables;
    }

    private sealed class ApplicationStep : ICodeMigration {
        public string Version => "1";

        public string Description => "application step";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingMigrator : ITenantStoreMigrator {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<MigrationStepResult>> MigrateTenantStoresAsync(CancellationToken cancellationToken) {
            Calls++;
            return Task.FromResult<IReadOnlyList<MigrationStepResult>>([]);
        }

        public Task<IReadOnlyList<string>> ListTenantsAsync(CancellationToken cancellationToken) {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<IReadOnlyList<string>> ListInactiveTenantsAsync(CancellationToken cancellationToken) {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<TenantStoreTarget> OpenAsync(string tenantId, CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }

        public Task DropStoresAsync(CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }
    }
}
