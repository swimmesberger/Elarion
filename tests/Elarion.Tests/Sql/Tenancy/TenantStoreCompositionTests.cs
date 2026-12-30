using AwesomeAssertions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Auditing.PostgreSql;
using Elarion.Hosting;
using Elarion.Idempotency.PostgreSql;
using Elarion.Jobs;
using Elarion.Messaging.Journals;
using Elarion.Migrations;
using Elarion.Settings;
using Elarion.Settings.DataProtection;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy.Steps;
using Elarion.WebPush;
using Elarion.WebPush.Sql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A store per tenant named in the composition entry (ADR-0152, ADR-0160): <c>UseTenantStores</c>
/// with <c>PostgreSqlTenantStores.On</c> or <c>SqliteTenantStores.In</c> names the tenant
/// catalog as the host's database, the package defaults put each store on
/// the database ADR-0160 places it in, and the start check names a missing catalog, directory or migration plan.
/// </summary>
public sealed class TenantStoreCompositionTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "elarion_tenants_" + Guid.CreateVersion7().ToString("N"));

    [Fact]
    public async Task UseTenantStoresOnSqlite_ComposesAHost_WhoseCatalogSessionIsTheCatalog_AndWhoseSessionIsTheTenantsStore() {
        var builder = Builder();
        var elarion = Compose(builder, e => e.UseTenantStores(SqliteTenantStores.In(_catalog, _directory)), static _ => { });
        Plan(builder.Services);

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await host.Services.GetRequiredService<ITenantStores>().ProvisionAsync("acme", cancellationToken: Ct);

        elarion.Database.Should().Be(new ElarionDatabase {
            Kind = ElarionDatabaseKind.Sqlite, ConnectionString = _catalog, IsTenantCatalog = true
        });
        await using (var scope = host.Services.CreateAsyncScope()) {
            using var _ = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope("acme");
            await scope.ServiceProvider.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({"wile"}, {"Wile"})", Ct);
            var catalog = scope.ServiceProvider.GetRequiredService<ISqlCatalogSession>();

            (await catalog.QueryValueAsync<long>($"SELECT COUNT(*) FROM elarion_tenants", Ct)).Should().Be(1);
            (await scope.ServiceProvider.GetRequiredService<ISqlSession>().GetConnectionAsync(Ct)).DataSource
                .Should().EndWith(Path.Combine(Path.GetFileName(_directory), "acme.db"));
        }

        await using (var scope = host.Services.CreateAsyncScope()) {
            var act = () => scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync($"SELECT 1", Ct);

            (await act.Should().ThrowAsync<TenantStoreUnavailableException>()).Which.Reason
                .Should().Be(TenantStoreRefusal.NoTenant, "without a tenant the session has no database");
        }

        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task UseTenantStoresOnPostgreSql_ComposesAHost_WhoseCatalogIsTheNamedDatabase_AndWhoseSessionIsTheTenantsStore() {
        var builder = Builder();
        var elarion = Compose(builder, static e => e.UseTenantStores(PostgreSqlTenantStores.On("Host=unused;Database=app")),
            static _ => { });
        Plan(builder.Services);

        using var host = builder.Build();

        elarion.Database.Should().Be(new ElarionDatabase {
            Kind = ElarionDatabaseKind.PostgreSql, ConnectionString = "Host=unused;Database=app", IsTenantCatalog = true
        });
        // Resolving opens nothing: the catalog is the named database, and a tenant's store is a database beside it.
        host.Services.GetRequiredService<ISqlCatalogDatabase>().GetDataSource().Should().BeAssignableTo<NpgsqlDataSource>()
            .Which.ConnectionString.Should().Contain("Database=app");
        host.Services.GetRequiredService<ITenantStoreProvider>().Locate("acme").Should().Be("app_acme");
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ISqlDatabase>().Should().BeOfType<TenantStoreDatabase>();
        scope.ServiceProvider.GetRequiredService<ISqlSession>().BatchDriver
            .Should().BeSameAs(PostgreSqlBatchDriver.Instance);
        scope.ServiceProvider.GetRequiredService<ISqlCatalogSession>().BatchDriver
            .Should().BeSameAs(PostgreSqlBatchDriver.Instance);
        scope.ServiceProvider.GetRequiredService<ISqlCatalogSession>()
            .Should().NotBeSameAs(scope.ServiceProvider.GetRequiredService<ISqlSession>());
    }

    // ADR-0160's table: the jobs, idempotency keys and the audit trail are the tenant's. The cached results are in no store:
    // they are in the memory of each node (ADR-0301).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePackageDefaults_PutEachStoreOnTheDatabaseItBelongsTo(bool tenantStores) {
        var builder = Builder();
        Compose(builder,
            e => {
                if (tenantStores) e.UseTenantStores(PostgreSqlTenantStores.On("Host=unused;Database=app"));
                else e.UsePostgreSql("Host=unused;Database=app");
            },
            static e => {
                Use(e, ElarionCapability.Auditing);
                Use(e, ElarionCapability.Idempotency);
                Use(e, ElarionCapability.Transactions);
                Use(e, ElarionCapability.Jobs);
                Use(e, ElarionCapability.IntegrationEvents);
                JobsPackageDefaults.Register(e);
                MessagingJournalsPackageDefaults.Register(e);
                PostgreSqlIdempotencyPackageDefaults.Register(e);
                PostgreSqlAuditingPackageDefaults.Register(e);
            });
        Plan(builder.Services);

        using var host = builder.Build();

        await using (var scope = host.Services.CreateAsyncScope()) {
            scope.ServiceProvider.GetService<IHandlerCache>().Should().NotBeNull();
            scope.ServiceProvider.GetService<IIntegrationEventBus>().Should().NotBeNull();
            scope.ServiceProvider.GetService<IIdempotencyStore>().Should().NotBeNull();
            scope.ServiceProvider.GetService<IAuditTrail>().Should().NotBeNull();
        }

        var streams = builder.Services.Select(static d => d.ImplementationInstance).OfType<MigrationStream>()
            .Where(static stream => stream.Name.StartsWith("Elarion.", StringComparison.Ordinal))
            .ToDictionary(static stream => stream.Name, static stream => stream.Store);
        streams.Should().Contain(new Dictionary<string, MigrationStore> {
            ["Elarion.Jobs"] = MigrationStore.Tenant,
            ["Elarion.Queues"] = MigrationStore.Tenant,
            ["Elarion.Journals"] = MigrationStore.Tenant,
            ["Elarion.Idempotency"] = MigrationStore.Tenant,
            ["Elarion.Auditing"] = MigrationStore.Tenant
        });
        if (tenantStores) {
            streams.Where(static stream => stream.Value == MigrationStore.Catalog).Select(static stream => stream.Key)
                .Should().BeEquivalentTo(["Elarion.Tenancy", "Elarion.Jobs.Catalog", "Elarion.Queues.Catalog", "Elarion.Journals.Catalog", "Elarion.Auditing.Catalog"],
                    "only the tenant catalog, the jobs, messages and entries of the whole application and the audit records of calls in no tenant belong to no tenant here");
        }
    }

    // The schema export builds the host without its configuration and never connects; the start refuses.
    [Fact]
    public async Task UseTenantStoresOnPostgreSqlWithoutTheCatalog_Builds_AndRefusesToStart() {
        var builder = Builder();
        Compose(builder, static e => e.UseTenantStores(PostgreSqlTenantStores.On(null)),
            static e => Use(e, ElarionCapability.Transactions));
        Plan(builder.Services);

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*The host keeps a store per tenant on PostgreSql without the tenant catalog's connection string.*");
    }

    [Fact]
    public async Task UseTenantStoresOnSqliteWithoutTheCatalogOrTheDirectory_Builds_AndRefusesToStart_NamingBoth() {
        var builder = Builder();
        Compose(builder, static e => e.UseTenantStores(SqliteTenantStores.In(null, " ")),
            static e => Use(e, ElarionCapability.Transactions));
        Plan(builder.Services);

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("The host keeps a store per tenant on Sqlite without the tenant catalog's connection string.");
        message.Should().Contain("The host keeps a store per tenant on SQLite without the directory its tenants' files are kept in.");
    }

    [Fact]
    public async Task UseTenantStoresOnSqliteWithoutTheDirectory_RefusesToStart() {
        var builder = Builder();
        Compose(builder, e => e.UseTenantStores(SqliteTenantStores.In(_catalog, null)), static _ => { });
        Plan(builder.Services);

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("without the directory its tenants' files are kept in")
            .And.NotContain("connection string");
    }

    [Fact]
    public async Task AStorePerTenantWithoutAMigrationPlan_RefusesToStart() {
        var builder = Builder();
        Compose(builder, e => e.UseTenantStores(SqliteTenantStores.In(_catalog, _directory)), static _ => { });

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*The host keeps a store per tenant without a migration plan*call AddElarionMigrations.*");
    }

    [Fact]
    public async Task WebPush_KeepsTheKeyPairInTheCatalog_AndTheSubscriptionsInTheTenantsStore() {
        var builder = Builder();
        Compose(builder, e => e.UseTenantStores(SqliteTenantStores.In(_catalog, _directory)), static _ => { });
        Plan(builder.Services);
        builder.Services.AddSingleton<ISettingValueProtector>(
            new DataProtectionSettingValueProtector(new EphemeralDataProtectionProvider()));
        builder.Services.AddElarionSqlWebPush(static options => options.Subject = "mailto:ops@example.com");

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await host.Services.GetRequiredService<ITenantStores>().ProvisionAsync("acme", cancellationToken: Ct);

        // Read without a tenant, as the sender and the warm-up do: one pair for the application, in the catalog.
        var keys = await host.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(Ct);

        keys.PublicKey.Should().NotBeNullOrEmpty();
        await using (var scope = host.Services.CreateAsyncScope()) {
            var catalog = scope.ServiceProvider.GetRequiredService<ISqlCatalogSession>();
            (await catalog.QueryValueAsync<long>($"SELECT COUNT(*) FROM elarion_vapid_keys", Ct)).Should().Be(1);
            (await catalog.QueryValueAsync<long>(
                    $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'elarion_push_subscriptions'", Ct))
                .Should().Be(0, "a subscription is a user's, and so a tenant's");
        }

        await using (var scope = host.Services.CreateAsyncScope()) {
            using var _ = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope("acme");
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            (await session.QueryValueAsync<long>(
                    $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'elarion_push_subscriptions'", Ct))
                .Should().Be(1);
            (await session.QueryValueAsync<long>(
                    $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'elarion_vapid_keys'", Ct))
                .Should().Be(0, "the key pair is the application's, not the tenant's");
        }

        await host.StopAsync(Ct);
    }

    [Fact]
    public void NamingTheTenantCatalogAndAnotherDatabase_Throws() {
        var builder = Builder();

        var act = () => Compose(builder,
            static e => e.UsePostgreSql("Host=unused;Database=app").UseTenantStores(PostgreSqlTenantStores.On("Host=unused;Database=app")),
            static _ => { });

        act.Should().Throw<InvalidOperationException>().WithMessage("The host names its database twice*");
    }

    // Without the composition entry nothing checks the host at start, so the registration itself refuses.
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void AddElarionTenantStores_WithoutTheCatalogsConnectionString_IsRefused(string? catalog) {
        var postgreSql = () => new ServiceCollection().AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
        var sqlite = () => new ServiceCollection().AddElarionTenantStores(SqliteTenantStores.In(catalog, "tenants"));

        postgreSql.Should().Throw<ArgumentException>().WithMessage("The tenant catalog has no connection string.*");
        sqlite.Should().Throw<ArgumentException>().WithMessage("The tenant catalog has no connection string.*");
    }

    // Development, so the container validates every registration on build and refuses a scoped store in a singleton.
    private static HostApplicationBuilder Builder() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Development
        });
        builder.Services.AddLogging();
        return builder;
    }

    private static IElarionBuilder Compose(
        IHostApplicationBuilder builder,
        Action<IElarionBuilder> configure,
        Action<IElarionBuilder> compose) {
        return ElarionComposition.Compose(builder, configure, compose, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }

    // The host's migration plan: the tenant's contacts table.
    private static void Plan(IServiceCollection services) {
        services.AddElarionMigrations(static options => {
            options.ApplyOnStartup = false;
            options.AddStream(TenantSteps.Stream);
        });
        services.AddCodeMigration<ContactsTableStep>();
    }

    // What a module's generated registration records for a handler that uses a capability.
    private static void Use(IElarionBuilder elarion, ElarionCapability capability) {
        elarion.Services.AddSingleton(new ElarionCapabilityUse { Capability = capability, Module = "Orders", Handler = "PlaceOrder" });
    }
}
