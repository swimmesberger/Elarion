using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Pipeline;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlMapping.BoundarySteps;
using Elarion.Tests.SqlMapping.BoundarySteps.Billing;
using Elarion.Tests.SqlMapping.BoundarySteps.Shipping;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Module roles in PostgreSQL (ADR-0172, ADR-0248, Docker-gated): <c>db migrate</c> gives Billing and Shipping a role
/// each that owns its schema's objects, runs each stream under its role, so a migration of Shipping that reads Billing's
/// private table is refused, grants the read surfaces, makes the login inherit every role and hands a role what the login
/// created in its schema. While the host serves it sends no role statement.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlModuleRoleTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture>, IAsyncDisposable {
    private const string InsufficientPrivilege = "42501";

    // Roles belong to the server, which every test of the class shares: each test names its own.
    private readonly string _prefix = "boundary_" + Guid.CreateVersion7().ToString("N")[^10..];
    private readonly List<ServiceProvider> _providers = [];

    // The migrated database's connection string with its password: the data source's own string drops the password once
    // it has opened a connection.
    private string? _connectionString;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() {
        foreach (var provider in _providers) await provider.DisposeAsync();
    }

    // Spec 0089, FR-009: a code step's own session runs as the login, and the hand-over when the stream completes makes the
    // stream's role the owner of what it created; the application's stream keeps its own as the application role's.
    [Fact]
    public async Task ACodeStepWithASessionOfItsOwn_LeavesObjectsItsStreamsRoleOwns() {
        await MigratedAsync();

        (await ScalarAsync(_connectionString!,
                "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'billing.notes'::regclass"))
            .Should().Be(_prefix + "_billing");
        (await ScalarAsync(_connectionString!,
                "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'app_notes'::regclass"))
            .Should().Be(_prefix + "$app");
    }

    // Spec 0089, FR-009: a table the login created in Billing's schema while the stream ran is Billing's role's once the
    // stream completed, and the other roles hold on it what they hold on any table of the schema that is not on the read
    // surface: nothing.
    [Fact]
    public async Task AnObjectTheLoginCreatedInAModulesSchema_IsTheModulesRoles_WhenItsStreamCompleted() {
        await MigratedAsync();

        (await ScalarAsync(_connectionString!,
                "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'billing.login_notes'::regclass"))
            .Should().Be(_prefix + "_billing");
        (await ScalarAsync(_connectionString!,
                $"SELECT has_table_privilege('{_prefix}_shipping', 'billing.login_notes', 'SELECT')"))
            .Should().Be(false);
    }

    // Spec 0089, FR-007: a database migrated when the login did not inherit a module's role (the version before granted
    // it INHERIT FALSE) keeps its roles, and the next migrate makes the login inherit every one of them.
    [Fact]
    public async Task Migrate_MakesTheLoginInheritARoleItDidNotInherit() {
        var services = await MigratedAsync();
        var connectionString = _connectionString!;
        (await InheritedAsync(connectionString)).Should().BeEquivalentTo(
            $"{_prefix}$app True", $"{_prefix}_billing True", $"{_prefix}_shipping True");
        await ScalarAsync(connectionString,
            $"GRANT \"{_prefix}_billing\" TO CURRENT_USER WITH INHERIT FALSE, SET TRUE");
        (await InheritedAsync(connectionString)).Should().Contain($"{_prefix}_billing False");

        await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        (await InheritedAsync(connectionString)).Should().BeEquivalentTo(
            $"{_prefix}$app True", $"{_prefix}_billing True", $"{_prefix}_shipping True");
    }

    [Fact]
    public async Task Migrate_GivesEachModuleItsObjects_AndASecondRunChangesNothing() {
        var services = await MigratedAsync();
        var connectionString = _connectionString!;
        var before = await GrantsAsync(connectionString);

        var second = await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        second.Should().BeEmpty();
        (await GrantsAsync(connectionString)).Should().Equal(before);
        (await ScalarAsync(connectionString,
                "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'billing.invoices'::regclass"))
            .Should().Be(_prefix + "_billing");
        (await ScalarAsync(connectionString,
                $"SELECT has_table_privilege('{_prefix}_shipping', 'billing.invoice_totals', 'SELECT')"))
            .Should().Be(true);
        (await ScalarAsync(connectionString,
                $"SELECT has_table_privilege('{_prefix}_shipping', 'billing.invoices', 'SELECT')"))
            .Should().Be(false);
    }

    // Spec 0106, FR-017: handing a table to its role takes the table's lock, which the plan waits for in short runs.
    [Fact]
    public async Task Migrate_WaitsInRuns_ForATableTheApplicationHolds_ToHandItToItsRole() {
        var services = await MigratedAsync();
        await ScalarAsync(_connectionString!, "CREATE TABLE billing.by_hand (id int)");
        await using var application = new NpgsqlConnection(_connectionString!);
        await application.OpenAsync(Ct);
        await using var transaction = await application.BeginTransactionAsync(Ct);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM billing.by_hand", application, transaction))
            await read.ExecuteScalarAsync(Ct);
        var clock = new PauseClock(pause => pause == 2 ? transaction.CommitAsync(Ct) : Task.CompletedTask);
        var options = services.GetRequiredService<MigrationRunnerFactory>().Options;
        options.StepLockTimeout = TimeSpan.FromMilliseconds(150);
        options.Time = clock;

        await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        clock.Failure.Should().BeNull();
        clock.Pauses.Should().HaveCount(2);
        (await ScalarAsync(_connectionString!,
                "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'billing.by_hand'::regclass"))
            .Should().Be(_prefix + "_billing");
    }

    [Fact]
    public async Task DropStream_DropsTheModulesRole() {
        var services = await MigratedAsync();
        var connectionString = _connectionString!;
        var options = services.GetRequiredService<MigrationRunnerFactory>().Options;
        var database = services.GetRequiredService<IMigrationDatabaseFactory>().Create(options, null);

        await using (var session = await database.ConnectAsync(true, Ct)) {
            var history = new MigrationHistoryLocation { Schema = "billing", TableName = options.HistoryTableName };
            (await session.DropStreamAsync(history, Ct)).Should().BeTrue();
        }

        (await ScalarAsync(connectionString, $"SELECT count(*) FROM pg_roles WHERE rolname = '{_prefix}_billing'"))
            .Should().Be(0L);
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM pg_roles WHERE rolname = '{_prefix}_shipping'"))
            .Should().Be(1L);
    }

    [Fact]
    public async Task Migrate_WithALoginThatMayNotCreateRoles_StopsAndSaysSo() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var server = await fixture.CreateDatabaseAsync(Ct);
        var login = _prefix + "_login";
        await ScalarAsync(server, $"CREATE ROLE {login} LOGIN PASSWORD 'boundary-test'");
        var connectionString = new NpgsqlConnectionStringBuilder(server) {
            Username = login, Password = "boundary-test"
        }.ConnectionString;

        var migrate = () => Compose(connectionString).GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        (await migrate.Should().ThrowAsync<MigrationException>()).WithMessage("*CREATEROLE*");
    }

    // Spec 0089, FR-008: a statement of Shipping's migration runs under Shipping's role, so a read of Billing's private
    // table is refused however its text was built, and the migration stops.
    [Fact]
    public async Task AMigrationScript_ThatReadsAnotherModulesPrivateTable_IsRefused() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(Ct);
        var services = Compose(connectionString, steps: new ShippingStep("5", "SELECT total FROM billing.invoices"));

        var migrate = () => services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        var failure = (await migrate.Should().ThrowAsync<Exception>()).Which;
        SqlStateOf(failure).Should().Be(InsufficientPrivilege);
    }

    // Spec 0089, SC-001 and FR-004: the same work, a statement outside a transaction and in one with a nested unit of
    // work, costs a host with module roles no more statements than a host without them, and runs as the login.
    [Fact]
    public async Task AHostWithModuleRoles_CostsNoMoreStatementsThanAHostWithoutThem() {
        var withRoles = await MigratedAsync();
        var withoutRoles = Compose(_connectionString!, moduleRoles: false);
        using var statements = SqlStatementLog.Start(new TestDatabase(
            new NpgsqlConnectionStringBuilder(_connectionString).Database!, _connectionString!));

        await RunAsync(withRoles);
        var withRolesCount = statements.Count;
        statements.Clear();
        await RunAsync(withoutRoles);

        withRolesCount.Should().BePositive().And.Be(statements.Count);

        static async Task RunAsync(IServiceProvider services) {
            await using var scope = services.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            (await session.QueryValueAsync<bool>($"SELECT current_user = session_user", Ct)).Should().BeTrue();
            await using (var root = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                (await session.QueryValueAsync<decimal>($"SELECT total FROM billing.invoices WHERE id = {1}", Ct))
                    .Should().Be(10m);
                await using (var nested = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                    (await session.QueryValueAsync<long>($"SELECT count(*) FROM shipping.parcels", Ct)).Should().Be(0L);
                    await nested.CommitAsync(Ct);
                }

                (await session.QueryValueAsync<bool>($"SELECT current_user = session_user", Ct)).Should().BeTrue();
                await root.CommitAsync(Ct);
            }
        }
    }

    // Spec 0089, first user scenario: on a host of several modules with module roles, the work of each module reads and
    // writes its own tables, outside a transaction and in one, and Shipping's reads Billing's read surface; every
    // statement runs as the login, so no role was set (that none is sent is ModuleRoleSessionTests', that the count
    // stays AHostWithModuleRoles_CostsNoMoreStatementsThanAHostWithoutThem's).
    [Fact]
    public async Task AHostOfSeveralModules_WithModuleRoles_ServesEachModulesWorkOnItsTablesAndTheSurfacesItReads() {
        var services = await MigratedAsync();

        foreach (var inTransaction in new[] { false, true }) {
            var id = inTransaction ? 3 : 2;
            await WorkAsync(services, inTransaction, async session => {
                await ExecuteAsync(session, $"INSERT INTO billing.invoices (id, total) VALUES ({id}, {id * 10})");
                (await session.QueryValueAsync<decimal>($"SELECT total FROM billing.invoices WHERE id = {id}", Ct))
                    .Should().Be(id * 10m);
            });
            await WorkAsync(services, inTransaction, async session => {
                (await session.QueryValueAsync<decimal>($"SELECT total FROM billing.invoice_totals WHERE id = {id}", Ct))
                    .Should().Be(id * 10m);
                await ExecuteAsync(session, $"INSERT INTO shipping.parcels (id, invoice) VALUES ({id}, {id})");
                (await session.QueryValueAsync<long>($"SELECT count(*) FROM shipping.parcels WHERE id = {id}", Ct))
                    .Should().Be(1L);
            });
        }

        (await ScalarAsync(_connectionString!, "SELECT count(*) FROM billing.invoices")).Should().Be(3L);
        (await ScalarAsync(_connectionString!, "SELECT count(*) FROM shipping.parcels")).Should().Be(2L);

        static async Task WorkAsync(IServiceProvider services, bool inTransaction, Func<ISqlSession, Task> work) {
            await using var scope = services.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            if (!inTransaction) {
                await work(session);
                (await session.QueryValueAsync<bool>($"SELECT current_user = session_user", Ct)).Should().BeTrue();
                return;
            }

            await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            await work(session);
            (await session.QueryValueAsync<bool>($"SELECT current_user = session_user", Ct)).Should().BeTrue();
            await transaction.CommitAsync(Ct);
        }
    }

    // Spec 0089, FR-001: without UseModuleRoles, db migrate creates no role and grants nothing; what it creates is the
    // login's. The login is the test's own, so a role named after it can only come from this migration.
    [Fact]
    public async Task Migrate_WithoutModuleRoles_CreatesNoRole() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var owner = await fixture.CreateDatabaseAsync(Ct);
        var login = _prefix + "_login";
        await ScalarAsync(owner, $"CREATE ROLE {login} LOGIN CREATEROLE PASSWORD 'boundary-test'");
        await ScalarAsync(owner,
            $"ALTER DATABASE \"{new NpgsqlConnectionStringBuilder(owner).Database}\" OWNER TO {login}");
        _connectionString = new NpgsqlConnectionStringBuilder(owner) {
            Username = login, Password = "boundary-test"
        }.ConnectionString;
        var services = Compose(_connectionString, moduleRoles: false);

        await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        (await ScalarAsync(owner, $"SELECT count(*) FROM pg_roles WHERE starts_with(rolname, '{_prefix}')"))
            .Should().Be(1L, "only the test's login has the test's prefix");
        (await ScalarAsync(owner,
                $"SELECT count(*) FROM pg_auth_members WHERE member = (SELECT oid FROM pg_roles WHERE rolname = '{login}')"))
            .Should().Be(0L);
        foreach (var relation in new[] { "billing.invoices", "shipping.parcels", "app_notes" })
            (await ScalarAsync(owner, $"SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = '{relation}'::regclass"))
                .Should().Be(login);
    }

    // Spec 0012, FR-025: EF Core's history is the application's table, which a module's role may not read, and it holds the
    // migrations of every context.
    [Fact]
    public async Task Spec0012_FR025_AModulesStream_IsTakenOverFromEfCore_UnderModuleRoles() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(Ct);
        await ScalarAsync(connectionString,
            """
            CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL);
            INSERT INTO "__EFMigrationsHistory" VALUES ('1_Parcels', '10.0.0'), ('1_Orders', '10.0.0');
            CREATE SCHEMA parcels; CREATE TABLE parcels.parcels (id int PRIMARY KEY); CREATE TABLE orders (id int PRIMARY KEY);
            """);
        var scope = new MigrationStreamScope(typeof(PostgreSqlModuleRoleTests).Assembly, "Parcels.Migrations");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddPostgreSqlModuleRoles(new PostgreSqlModuleRoleOptions { RolePrefix = _prefix });
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddStream(new MigrationStream { Name = "Parcels", Schema = "parcels", Scopes = [scope] });
            options.AddStepSource(new WrittenScripts(
                ("B1__baseline.sql", "-- elarion: ef-migration 1_Parcels\nCREATE TABLE parcels.parcels (id int PRIMARY KEY);"),
                ("V2__weight.sql", "ALTER TABLE parcels.parcels ADD COLUMN weight int;")) { Scope = scope });
            options.AddStepSource(new WrittenScripts(
                ("B1__baseline.sql", "-- elarion: ef-migration 1_Orders\nCREATE TABLE orders (id int PRIMARY KEY);")));
        });
        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IMigrationRunner>();

        (await runner.ValidateAsync(Ct)).Errors.Should().BeEmpty();
        var applied = await runner.MigrateAsync(Ct);

        applied.Select(step => $"{step.Step.Stream} {step.Step.Name} {step.Outcome}").Should().Equal(
            "Parcels B1__baseline.sql Satisfied", "Parcels V2__weight.sql Applied", " B1__baseline.sql Satisfied");
        (await ScalarAsync(connectionString, "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'parcels.parcels'::regclass"))
            .Should().Be(_prefix + "_parcels");
    }

    // UseModuleRoles gives a role only to a module with a schema; one without says so once, at provisioning.
    [Fact]
    public async Task ModulesWithoutASchema_AreNamedAtProvisioning_AsLeftToTheApplicationRole() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(Ct);
        var entries = new List<(LogLevel Level, EventId Event, string Message)>();
        var services = Compose(connectionString, composing => {
            composing.AddLogging(logging => logging.AddProvider(new CapturingLoggerProvider(entries, category: null)));
            composing.AddSingleton(new ElarionCompositionDescription {
                Application = Assembly("Host"),
                Modules = [
                    new ElarionComposedModule { Name = "Billing", Assembly = Assembly("Billing"), Schema = "billing" },
                    new ElarionComposedModule { Name = "Notifications", Assembly = Assembly("Notifications") },
                    new ElarionComposedModule { Name = "Shipping", Assembly = Assembly("Shipping"), Schema = "shipping" },
                    new ElarionComposedModule { Name = "Reporting", Assembly = Assembly("Reporting") }
                ]
            });
        });

        await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        List<(LogLevel Level, EventId Event, string Message)> logged;
        lock (entries) logged = [.. entries.Where(static e => e.Message.Contains("own no schema", StringComparison.Ordinal))];
        var line = logged.Should().ContainSingle().Which;
        line.Level.Should().Be(LogLevel.Information);
        line.Message.Should().Be(
            $"2 module(s) own no schema (Notifications, Reporting): their tables stay with the application role {_prefix}$app, " +
            "so no module boundary applies to them.");
    }

    [Fact]
    public async Task EveryModuleWithASchema_SaysNothingAboutModulesWithout() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(Ct);
        var entries = new List<(LogLevel Level, EventId Event, string Message)>();
        var services = Compose(connectionString, composing => {
            composing.AddLogging(logging => logging.AddProvider(new CapturingLoggerProvider(entries, category: null)));
            composing.AddSingleton(new ElarionCompositionDescription {
                Application = Assembly("Host"),
                Modules = [new ElarionComposedModule { Name = "Billing", Assembly = Assembly("Billing"), Schema = "billing" }]
            });
        });

        await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        lock (entries) entries.Should().NotContain(static e => e.Message.Contains("own no schema", StringComparison.Ordinal));
    }

    // Spec 0089, FR-012: a host that runs as Shipping is refused Billing's private table by the database, however the
    // statement's text was built, in a transaction and outside one.
    [Fact]
    public async Task AHostThatRunsAsAModule_IsRefusedAnotherModulesPrivateTable() {
        await MigratedAsync();
        var shipping = Compose(_connectionString!, runAs: "Shipping");

        await using var scope = shipping.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var table = "invoices";

        var outside = () => ScalarAsync(session, "SELECT total FROM billing." + table);
        SqlStateOf((await outside.Should().ThrowAsync<Exception>()).Which).Should().Be(InsufficientPrivilege);
        await using var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await RefusedAsync(transaction, session, "SELECT total FROM billing.invoices")).Should().BeTrue();
        (await RefusedAsync(transaction, session, "UPDATE billing.invoices SET total = 0")).Should().BeTrue();
    }

    // Spec 0116, FR-011 and FR-012: the host asks before its migrations create the role its connections start with, so the
    // start asks as the login; once it runs, the health's question goes through the module's own connections.
    [Fact]
    public async Task AHostThatRunsAsAModule_StartsOnAnEmptyDatabase() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(Ct);
        using var host = ShippingHost(connectionString);
        var probe = host.Services.GetRequiredService<IDatabaseProbe>();
        var before = await probe.ProbeAsync(TimeSpan.FromSeconds(30), Ct);

        await host.StartAsync(Ct);

        before.HasAnswered.Should().BeFalse("the application cannot use the database without its role");
        before.Reason.Should().Contain($"role \"{_prefix}_shipping\" does not exist");
        (await probe.ProbeAsync(TimeSpan.FromSeconds(30), Ct)).Should().Be(DatabaseProbeResult.Answered);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM shipping.parcels")).Should().Be(0L);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AHostThatRunsAsAModule_WithAWrongPassword_EndsItsStartAtOnce() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync(Ct)) {
            Password = "wrong"
        }.ConnectionString;
        using var host = ShippingHost(connectionString);

        var start = () => host.StartAsync(Ct);

        // Its own exception, not the wait's: the wait gave up at the first answer.
        (await start.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should()
            .Be(PostgresErrorCodes.InvalidPassword);
    }

    // The start's question connects with what the application configured on its data source, not by the string alone.
    [Fact]
    public async Task TheStartsQuestion_OfAHostThatRunsAsAModule_UsesTheApplicationsPasswordProvider() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var database = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync(Ct));
        var password = database.Password!;
        database.Password = null;
        await using var services = Registrations("Host=unused", composing => composing.AddElarionPostgreSql(
                database.ConnectionString, builder => builder.UsePasswordProvider(_ => password, (_, _) => new(password))),
            true, "Shipping", false).BuildServiceProvider();

        var result = await services.GetRequiredService<IDatabaseProbe>()
            .ProbeBeforeMigrationsAsync(TimeSpan.FromSeconds(30), Ct);

        result.Should().Be(DatabaseProbeResult.Answered);
    }

    // A test database that takes the place of a data source the application handed over lets the host run as a module, so its
    // start asks as the login as well.
    [Fact]
    public async Task TheStartsQuestion_AsksAsTheLogin_WhenATestDatabaseReplacesAHandedDataSource() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(Ct);
        await using var handed = NpgsqlDataSource.Create("Host=unused");
        var registrations = new ServiceCollection();
        registrations.AddElarionPostgreSql(handed);
        registrations.AddPostgreSqlModuleRoles(new PostgreSqlModuleRoleOptions { RolePrefix = _prefix, RunAs = "Shipping" });
        registrations.AddSingleton(new ElarionCompositionDescription {
            Application = Assembly("Host"),
            Modules = [new ElarionComposedModule { Name = "Shipping", Assembly = Assembly("Shipping"), Schema = "shipping" }]
        });
        await using var database = await new PostgreSqlMigrationDatabaseTools(handed, "Host=unused", null)
            .CreateScratchDatabaseAsync(connectionString, Ct);
        database.Redirect(registrations);
        await using var services = registrations.BuildServiceProvider();

        var result = await services.GetRequiredService<IDatabaseProbe>()
            .ProbeBeforeMigrationsAsync(TimeSpan.FromSeconds(30), Ct);

        result.Should().Be(DatabaseProbeResult.Answered);
    }

    // The composed host of an application that migrates at its start and runs as Shipping.
    private IHost ShippingHost(string connectionString) {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        foreach (var registration in Registrations(connectionString, null, true, "Shipping", false, true))
            builder.Services.Add(registration);
        ElarionComposition.Compose(builder, elarion => elarion.UsePostgreSql(connectionString), static _ => { },
            static (services, validate) => services.BuildServiceProvider(validate));
        return builder.Build();
    }

    // Spec 0089, FR-012: the role is checked as though it had logged in, so a superuser login is refused all the same.
    [Fact]
    public async Task AHostThatRunsAsAModule_IsRefusedAnotherModulesPrivateTable_WithALoginThatOwnsEverything() {
        await MigratedAsync();
        var login = _prefix + "_owner";
        await ScalarAsync(_connectionString!, $"CREATE ROLE {login} LOGIN SUPERUSER PASSWORD 'boundary-test'");
        var connectionString = new NpgsqlConnectionStringBuilder(_connectionString) {
            Username = login, Password = "boundary-test"
        }.ConnectionString;
        (await ScalarAsync(connectionString, "SELECT count(*) FROM billing.invoices")).Should().Be(1L,
            "the login itself reads every table");
        var shipping = Compose(connectionString, runAs: "Shipping");

        await using var scope = shipping.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();

        var read = () => ScalarAsync(session, "SELECT total FROM billing.invoices");
        SqlStateOf((await read.Should().ThrowAsync<Exception>()).Which).Should().Be(InsufficientPrivilege);
        (await ScalarAsync(session, "SELECT current_user::text")).Should().Be(_prefix + "_shipping");
    }

    // Spec 0089, FR-013: a host that runs as Shipping reads Billing's read surface, reads and writes its own tables, and
    // writes the application's schema, where the framework keeps its stores.
    [Fact]
    public async Task AHostThatRunsAsAModule_ReadsASurfaceAndWritesItsOwnTables() {
        await MigratedAsync();
        var shipping = Compose(_connectionString!, runAs: "Shipping");

        await using var scope = shipping.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        await using (var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            (await session.QueryValueAsync<decimal>($"SELECT total FROM billing.invoice_totals WHERE id = {1}", Ct))
                .Should().Be(10m);
            await ExecuteAsync(session, "INSERT INTO shipping.parcels (id, invoice) VALUES (1, 1)");
            await ExecuteAsync(session, "INSERT INTO app_notes (id) VALUES (2)");
            await transaction.CommitAsync(Ct);
        }

        (await session.QueryValueAsync<long>($"SELECT count(*) FROM shipping.parcels", Ct)).Should().Be(1L);
        (await ScalarAsync(session, "SELECT current_user::text")).Should().Be(_prefix + "_shipping");
        (await ScalarAsync(session, "SELECT session_user::text")).Should()
            .Be(new NpgsqlConnectionStringBuilder(_connectionString).Username);
    }

    // Spec 0089, FR-011: a pooled connection on which code set another role, for the session and for a transaction,
    // comes back from the pool with the module's role, in a transaction and outside one. The pool's reset restores the
    // start-up role; that the session sends no role statement is ModuleRoleSessionTests'.
    [Fact]
    public async Task AHostThatRunsAsAModule_KeepsItsRole_AfterAConnectionWentBackToThePool() {
        await MigratedAsync();
        var pooled = new NpgsqlConnectionStringBuilder(_connectionString) { MaxPoolSize = 1 }.ConnectionString;
        var shipping = Compose(pooled, runAs: "Shipping");
        var dataSource = shipping.GetRequiredService<NpgsqlDataSource>();
        await using (var connection = await dataSource.OpenConnectionAsync(Ct)) {
            await using (var set = new NpgsqlCommand($"SET ROLE \"{_prefix}_billing\"", connection))
                await set.ExecuteNonQueryAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var local = new NpgsqlCommand($"SET LOCAL ROLE \"{_prefix}$app\"", connection, transaction))
                await local.ExecuteNonQueryAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        await using var scope = shipping.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        (await ScalarAsync(session, "SELECT current_user::text")).Should().Be(_prefix + "_shipping");
        await using (var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            (await ScalarAsync(session, "SELECT current_user::text")).Should().Be(_prefix + "_shipping");
            await transaction.CommitAsync(Ct);
        }
    }

    // Spec 0089, FR-014: on a database that has no roles yet, a host that runs as a module migrates as the login, which
    // creates the roles; its connections run as the module from then on.
    [Fact]
    public async Task AHostThatRunsAsAModule_MigratesADatabaseThatHasNoRolesYet() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        _connectionString = await fixture.CreateDatabaseAsync(Ct);
        (await ScalarAsync(_connectionString, $"SELECT count(*) FROM pg_roles WHERE starts_with(rolname, '{_prefix}')"))
            .Should().Be(0L);
        var shipping = Compose(_connectionString, runAs: "Shipping");

        await shipping.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        await using var scope = shipping.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        (await ScalarAsync(session, "SELECT current_user::text")).Should().Be(_prefix + "_shipping");
        (await session.QueryValueAsync<long>($"SELECT count(*) FROM shipping.parcels", Ct)).Should().Be(0L);
    }

    // Spec 0089, FR-014: db migrate and db drop-stream work on a host that runs as a module as on one that does not.
    [Fact]
    public async Task AHostThatRunsAsAModule_MigratesAndDropsAStream() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        _connectionString = await fixture.CreateDatabaseAsync(Ct);
        var shipping = Compose(_connectionString, runAs: "Shipping");
        await shipping.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        (await shipping.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().BeEmpty();
        // The provider's half of db drop-stream, on the migration database: the runner refuses a stream it composes.
        var options = shipping.GetRequiredService<MigrationRunnerFactory>().Options;
        var database = shipping.GetRequiredService<IMigrationDatabaseFactory>().Create(options, null);
        await using (var session = await database.ConnectAsync(true, Ct)) {
            var history = new MigrationHistoryLocation { Schema = "billing", TableName = options.HistoryTableName };
            (await session.DropStreamAsync(history, Ct)).Should().BeTrue();
        }

        (await ScalarAsync(_connectionString, $"SELECT count(*) FROM pg_roles WHERE rolname = '{_prefix}_billing'"))
            .Should().Be(0L);
        (await ScalarAsync(_connectionString, "SELECT count(*) FROM pg_namespace WHERE nspname = 'billing'"))
            .Should().Be(0L);
    }

    // Spec 0089, FR-014: the services of a database command do not serve, so on a host that runs as Shipping db migrate
    // and db seed connect as the login throughout: a code step of Billing that writes through a session of its own, one on
    // a connection of its own, and a seed of Billing write Billing's tables, as on a host that runs as no module.
    [Fact]
    public async Task ADatabaseCommand_OnAHostThatRunsAsAModule_ConnectsAsTheLoginThroughout() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        _connectionString = await fixture.CreateDatabaseAsync(Ct);
        var registrations = Registrations(_connectionString, services => services.AddSeedData<BillingSeed>(),
            moduleRoles: true, runAs: "Shipping", withOwnSessionSteps: true);

        var migrate = await RunCommandAsync(registrations, "db", "migrate");
        var seed = await RunCommandAsync(registrations, "db", "seed");

        migrate.ExitCode.Should().Be(0, migrate.Output);
        seed.ExitCode.Should().Be(0, seed.Output);
        (await ScalarAsync(_connectionString,
                "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'billing.notes'::regclass"))
            .Should().Be(_prefix + "_billing");
        (await ScalarAsync(_connectionString,
                "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'billing.login_notes'::regclass"))
            .Should().Be(_prefix + "_billing");
        (await ScalarAsync(_connectionString, "SELECT count(*) FROM billing.invoices WHERE id = 2")).Should().Be(1L,
            "the seed of Billing wrote Billing's table");
        // The host itself still serves as Shipping.
        var shipping = registrations.BuildServiceProvider();
        _providers.Add(shipping);
        await using var scope = shipping.CreateAsyncScope();
        (await ScalarAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), "SELECT current_user::text"))
            .Should().Be(_prefix + "_shipping");
    }

    private static string? SqlStateOf(Exception? exception) {
        for (; exception is not null; exception = exception.InnerException)
            if (exception is PostgresException postgres) return postgres.SqlState;

        return null;
    }

    private static ElarionComposedAssembly Assembly(string name) {
        return new ElarionComposedAssembly { Name = name, Version = "1.0.0" };
    }

    // The migrated database, for the statement log: a connection counts when it connects to it.
    private sealed class TestDatabase(string name, string connectionString) : ElarionTestDatabase {
        public override string Name => name;

        public override string ConnectionString => connectionString;

        protected internal override bool IsConnectionTo(System.Data.Common.DbConnection connection) {
            return string.Equals(connection.Database, name, StringComparison.Ordinal);
        }
    }

    // Captures one category, or every one when category is null.
    private sealed class CapturingLoggerProvider(List<(LogLevel, EventId, string)> entries, string? category)
        : ILoggerProvider {
        public ILogger CreateLogger(string categoryName) {
            return category is null || categoryName == category ? new Logger(entries) : NullLogger.Instance;
        }

        public void Dispose() {
        }

        private sealed class Logger(List<(LogLevel, EventId, string)> entries) : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) {
                lock (entries) entries.Add((logLevel, eventId, formatter(state, exception)));
            }
        }
    }

    private async Task<ServiceProvider> MigratedAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        _connectionString = await fixture.CreateDatabaseAsync(Ct);
        var services = Compose(_connectionString);
        await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        return services;
    }

    // Billing keeps invoices private and publishes their totals; Shipping keeps parcels and publishes nothing.
    // With runAs, the host runs as that module (spec 0089): the composition names both modules with their schemas.
    private ServiceProvider Compose(string connectionString, Action<IServiceCollection>? configure = null,
        bool moduleRoles = true, string? runAs = null, params ICodeMigration[] steps) {
        var provider = Registrations(connectionString, configure, moduleRoles, runAs, runAs is null, steps)
            .BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    // The registrations of Compose. withOwnSessionSteps adds the two Billing steps that do not use the plan's connection.
    private ServiceCollection Registrations(string connectionString, Action<IServiceCollection>? configure,
        bool moduleRoles, string? runAs, bool withOwnSessionSteps, params ICodeMigration[] steps) {
        return Registrations(connectionString, configure, moduleRoles, runAs, withOwnSessionSteps, false, steps);
    }

    private ServiceCollection Registrations(string connectionString, Action<IServiceCollection>? configure,
        bool moduleRoles, string? runAs, bool withOwnSessionSteps, bool migrateAtStart, params ICodeMigration[] steps) {
        var assembly = typeof(PostgreSqlModuleRoleTests).Assembly;
        var services = new ServiceCollection();
        services.AddLogging();
        configure?.Invoke(services);
        services.AddElarionPostgreSql(connectionString);
        if (moduleRoles)
            services.AddPostgreSqlModuleRoles(new PostgreSqlModuleRoleOptions { RolePrefix = _prefix, RunAs = runAs });
        if (runAs is not null)
            services.AddSingleton(new ElarionCompositionDescription {
                Application = Assembly("Host"),
                Modules = [
                    new ElarionComposedModule { Name = "Billing", Assembly = Assembly("Billing"), Schema = "billing" },
                    new ElarionComposedModule { Name = "Shipping", Assembly = Assembly("Shipping"), Schema = "shipping" }
                ]
            });
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = migrateAtStart;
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
                // The application's stream: a table of the application's schema, the application role's.
                new ApplicationStep("1",
                    "CREATE TABLE app_notes (id int PRIMARY KEY); INSERT INTO app_notes (id) VALUES (1);"));
            // A step that resolves a session or a data source of its own gets a connection of the services that run
            // the migration: the login's under a database command, and on a host of several modules; the module's role
            // on a host that runs as one and migrates while it serves (the test fixture, a tenant store migrated at run
            // time), where Shipping may not create Billing's tables. Such a host migrates here without them;
            // ADatabaseCommand_OnAHostThatRunsAsAModule_ConnectsAsTheLoginThroughout runs them through db migrate.
            if (withOwnSessionSteps)
                options.AddCodeMigrations(
                    // A step that writes through a session of its own, which runs as the login.
                    new BillingSessionStep("3", "CREATE TABLE billing.notes (id int PRIMARY KEY)"),
                    // A step on a connection of its own, past the session: what it creates is the login's until the
                    // stream completes.
                    new BillingLoginStep("4", "CREATE TABLE billing.login_notes (id int PRIMARY KEY)"));
            if (steps.Length > 0) options.AddCodeMigrations(steps);
        });
        return services;
    }

    // Runs a database command over the registrations, as the application command line does.
    private static async Task<(int ExitCode, string Output)> RunCommandAsync(IServiceCollection services,
        params string[] args) {
        var output = new StringWriter();
        var environment = new CommandHostEnvironment {
            ApplicationName = typeof(PostgreSqlModuleRoleTests).Assembly.GetName().Name!,
            ContentRootPath = AppContext.BaseDirectory
        };
        var exitCode = await ElarionCommands.RunAsync(services, environment, args, output, Ct);
        return (exitCode ?? -1, output.ToString());
    }

    private sealed class CommandHostEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "";

        public string ContentRootPath { get; set; } = "";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    // Runs sql behind a savepoint and reports whether the database refused it for want of a privilege; the savepoint
    // keeps the transaction usable.
    private static async Task<bool> RefusedAsync(IUnitOfWorkScope scope, ISqlSession session, string sql) {
        await scope.CreateSavepointAsync("probe", Ct);
        try {
            await ScalarAsync(session, sql);
            return false;
        }
        catch (PostgresException ex) when (ex.SqlState == InsufficientPrivilege) {
            await scope.RollbackToSavepointAsync("probe", Ct);
            return true;
        }
    }

    private static async Task<object?> ScalarAsync(ISqlStatementSession session, string sql) {
        var connection = await session.GetConnectionAsync(Ct);
        await using var command = connection.CreateCommand();
        command.Transaction = session.CurrentTransaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task ExecuteAsync(ISqlSession session, string sql) {
        var connection = await session.GetConnectionAsync(Ct);
        await using var command = connection.CreateCommand();
        command.Transaction = session.CurrentTransaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    // Each role of this test's prefix the login is a member of, with whether the login inherits it, as text.
    private async Task<List<string>> InheritedAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT r.rolname || ' ' || CASE WHEN a.inherit_option THEN 'True' ELSE 'False' END
            FROM pg_auth_members a JOIN pg_roles r ON r.oid = a.roleid
            WHERE a.member = (SELECT oid FROM pg_roles WHERE rolname = session_user) AND starts_with(r.rolname, $1)
            """, connection) { Parameters = { new NpgsqlParameter<string> { TypedValue = _prefix } } };
        var memberships = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) memberships.Add(reader.GetString(0));
        return memberships;
    }

    // Every privilege on the relations of the module schemas, and every membership of the login, as text.
    private async Task<List<string>> GrantsAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"""
             SELECT n.nspname || '.' || c.relname || ' ' || pg_get_userbyid(c.relowner) || ' ' || coalesce(c.relacl::text, '')
             FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname IN ('billing', 'shipping', 'public')
             UNION ALL
             SELECT r.rolname || ' > ' || m.rolname || ' ' || a.inherit_option || ' ' || a.set_option
             FROM pg_auth_members a JOIN pg_roles r ON r.oid = a.roleid JOIN pg_roles m ON m.oid = a.member
             WHERE r.rolname LIKE '{_prefix}%'
             ORDER BY 1
             """, connection);
        var grants = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) grants.Add(reader.GetString(0));
        return grants;
    }
}
