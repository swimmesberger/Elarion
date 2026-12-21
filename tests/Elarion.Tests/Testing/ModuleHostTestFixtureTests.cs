using AwesomeAssertions;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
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
/// The SQL test fixture over a host that runs as a module (spec 0089, FR-030; Docker-gated): the host's connections start
/// with Shipping's role, which may not empty Billing's tables, and the fixture still migrates a new database, resets it,
/// and resets a database an earlier fixture used.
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

    // Counts as the login, on a connection of the test's own.
    private static async Task<long> CountAsync(ElarionTestFixture host, string sql) {
        await using var connection = new NpgsqlConnection(host.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A host built by hand that runs as Shipping: Billing keeps its invoices private, the application keeps the statuses
    /// as required data, and the services are redirected to the test database.
    /// </summary>
    private sealed class ShippingHost(string pool, string prefix) : ElarionTestFixture(PostgreSqlTestServer.Default) {
        private ServiceProvider? _provider;

        protected override string DatabasePool => pool;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
            CancellationToken cancellationToken) {
            var assembly = typeof(ModuleHostTestFixtureTests).Assembly;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionPostgreSql("Host=localhost;Database=not_the_test_database;Username=test;Password=test");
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
            database.Redirect(services);
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }

        private static ElarionComposedAssembly Assembly(string name) {
            return new ElarionComposedAssembly { Name = name, Version = "1.0.0" };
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
