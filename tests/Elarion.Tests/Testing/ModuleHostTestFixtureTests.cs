using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.SqlMapping.BoundarySteps;
using Elarion.Tests.SqlMapping.BoundarySteps.Billing;
using Elarion.Tests.SqlMapping.BoundarySteps.Shipping;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>
/// The SQL test fixtures over a host that runs as a module (spec 0089, FR-030; Docker-gated): the host's connections
/// start with Shipping's role, which may not empty Billing's tables, and the fixture still migrates a new database, resets
/// it, and resets a database an earlier fixture used; on a store per tenant it resets the tenant's store.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ModuleHostTestFixtureTests {
    private const string InsufficientPrivilege = "42501";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnElarionTestFixtureOverAHostThatRunsAsAModule_MigratesAndResets_OnANewDatabaseAndOnAReusedOne() {
        var pool = "pool-" + Guid.CreateVersion7().ToString("N");
        // Roles belong to the server, which every test shares: this test names its own.
        var prefix = "fixture_" + Guid.CreateVersion7().ToString("N")[^10..];
        string name;

        await using (var first = new ShippingHost(pool, prefix)) {
            await first.InitializeAsync();
            Assert.SkipWhen(first.UnavailableReason is not null, first.UnavailableReason ?? "");
            name = first.Database.Name;
            (await CountAsync(first, "SELECT count(*) FROM billing.invoices")).Should().Be(1, "the new database is migrated");

            await first.RunInScopeAsync(async (services, ct) => {
                var session = services.GetRequiredService<ISqlSession>();
                (await session.QueryValueAsync<string>($"SELECT current_user::text", ct)).Should().Be(prefix + "_shipping");
                await session.ExecuteAsync($"INSERT INTO shipping.parcels (id, invoice) VALUES (1, 1)", ct);
                var refused = () => session.QueryValueAsync<long>($"SELECT count(*) FROM billing.invoices", ct);
                (await refused.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(InsufficientPrivilege);
            }, cancellationToken: Ct);

            await first.ResetAsync(Ct);

            (await CountAsync(first, "SELECT count(*) FROM shipping.parcels")).Should().Be(0);
            (await CountAsync(first, "SELECT count(*) FROM billing.invoices")).Should().Be(0,
                "the reset empties Billing's tables, which Shipping's role may not");
            (await CountAsync(first, "SELECT count(*) FROM app_statuses")).Should().Be(1, "the required data is written again");
            await first.RunInScopeAsync((services, ct) => services.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"INSERT INTO shipping.parcels (id, invoice) VALUES (2, 1)", ct), cancellationToken: Ct);
        }

        await using var second = new ShippingHost(pool, prefix);
        await second.InitializeAsync();

        second.Database.Name.Should().Be(name, "the pool hands the database back");
        (await CountAsync(second, "SELECT count(*) FROM shipping.parcels")).Should().Be(0, "a reused database is reset");
        (await CountAsync(second, "SELECT count(*) FROM app_statuses")).Should().Be(1);
        await using var scope = await second.BeginScopeAsync(cancellationToken: Ct);
        (await scope.GetRequiredService<ISqlSession>().QueryValueAsync<string>($"SELECT current_user::text", Ct))
            .Should().Be(prefix + "_shipping");
    }

    // Spec 0089, FR-030, on a store per tenant: the fixture empties a tenant's store as the login, because the host's
    // connections to the store start with Shipping's role, which may not empty Billing's tables.
    [Fact]
    public async Task ATenantStoreTestFixtureOverAHostThatRunsAsAModule_ResetsTheTenantsStore() {
        var prefix = "fixture_" + Guid.CreateVersion7().ToString("N")[^10..];
        await using var host = new TenantShippingHost("pool-" + Guid.CreateVersion7().ToString("N"), prefix);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");

        await host.RunInScopeAsync("acme", async (services, ct) => {
            var session = services.GetRequiredService<ISqlSession>();
            (await session.QueryValueAsync<string>($"SELECT current_user::text", ct)).Should().Be(prefix + "_shipping");
            await session.ExecuteAsync($"INSERT INTO shipping.parcels (id, invoice) VALUES (1, 1)", ct);
        }, cancellationToken: Ct);

        await host.ResetAsync(Ct);

        var location = (await host.Services.GetRequiredService<ITenantCatalog>().FindAsync("acme", Ct))!.Location!;
        var store = new NpgsqlConnectionStringBuilder(host.Database.ConnectionString) { Database = location }
            .ConnectionString;
        (await CountAsync(store, "SELECT count(*) FROM shipping.parcels")).Should().Be(0);
        (await CountAsync(store, "SELECT count(*) FROM billing.invoices")).Should().Be(0,
            "the reset empties Billing's tables in the store, which Shipping's role may not");
        (await CountAsync(store, "SELECT count(*) FROM app_statuses")).Should().Be(1, "the required data is written again");
    }

    // Counts as the login, on a connection of the test's own.
    private static Task<long> CountAsync(ElarionTestFixture host, string sql) {
        return CountAsync(host.Database.ConnectionString, sql);
    }

    private static async Task<long> CountAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The plan of a host that runs as Shipping: Billing keeps its invoices private, the application keeps the statuses
    /// as required data.
    /// </summary>
    private static void AddPlan(IServiceCollection services, string prefix) {
        var assembly = typeof(ModuleHostTestFixtureTests).Assembly;
        services.AddPostgreSqlModuleRoles(new PostgreSqlModuleRoleOptions { RolePrefix = prefix, RunAs = "Shipping" });
        services.AddSingleton(new ElarionCompositionDescription {
            Application = Assembly("Host"),
            Modules = [
                new ElarionComposedModule { Name = "Billing", Assembly = Assembly("Billing"), Schema = "billing" },
                new ElarionComposedModule { Name = "Shipping", Assembly = Assembly("Shipping"), Schema = "shipping" }
            ]
        });
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddStream(new MigrationStream {
                Name = "Billing", Schema = "billing", ReadSurface = ["billing.invoice_totals"],
                Scopes = [new MigrationStreamScope(assembly, typeof(BillingStep).Namespace)]
            });
            options.AddStream(new MigrationStream {
                Name = "Shipping", Schema = "shipping",
                Scopes = [new MigrationStreamScope(assembly, typeof(ShippingStep).Namespace)]
            });
            options.AddCodeMigrations(
                new BillingStep("1",
                    """
                    CREATE TABLE billing.invoices (id int PRIMARY KEY, total numeric NOT NULL);
                    CREATE VIEW billing.invoice_totals AS SELECT id, total FROM billing.invoices;
                    INSERT INTO billing.invoices (id, total) VALUES (1, 10);
                    """),
                new ShippingStep("2", "CREATE TABLE shipping.parcels (id int PRIMARY KEY, invoice int NOT NULL)"),
                new ApplicationStep("1", "CREATE TABLE app_statuses (code text PRIMARY KEY)"));
        });
        services.AddRequiredData<Statuses>();

        static ElarionComposedAssembly Assembly(string name) {
            return new ElarionComposedAssembly { Name = name, Version = "1.0.0" };
        }
    }

    /// <summary>A host built by hand that runs as Shipping, with its services redirected to the test database.</summary>
    private sealed class ShippingHost(string pool, string prefix) : ElarionTestFixture(PostgreSqlTestServer.Default) {
        private ServiceProvider? _provider;

        protected override string DatabasePool => pool;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
            CancellationToken cancellationToken) {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionPostgreSql("Host=localhost;Database=not_the_test_database;Username=test;Password=test");
            AddPlan(services, prefix);
            database.Redirect(services);
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }

    /// <summary>The same host on a store per tenant whose catalog is the test database, with the tenant acme.</summary>
    private sealed class TenantShippingHost(string pool, string prefix)
        : TenantStoreTestFixture(PostgreSqlTestServer.Default, "acme") {
        private ServiceProvider? _provider;

        protected override string DatabasePool => pool;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
            CancellationToken cancellationToken) {
            var services = new ServiceCollection();
            services.AddLogging();
            // No resolver: each scope of the fixture enters its tenant itself.
            services.AddSingleton<ITenantResolver>(new NoTenant());
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
            AddPlan(services, prefix);
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }

        private sealed class NoTenant : ITenantResolver {
            public string? Resolve() {
                return null;
            }
        }
    }

    // The application's required data: a repeatable step of the application's stream, run on the plan's connection.
    private sealed class Statuses : IRequiredData {
        public string Revision => "1";

        public string Description => "the statuses";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return context.ExecuteSqlAsync("INSERT INTO app_statuses (code) VALUES ('open') ON CONFLICT DO NOTHING",
                cancellationToken);
        }
    }
}
