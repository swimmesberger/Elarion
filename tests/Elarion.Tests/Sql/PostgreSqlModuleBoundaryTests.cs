using AwesomeAssertions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Hosting;
using Elarion.Pipeline;
using Elarion.Migrations;
using Elarion.Modules;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlMapping.BoundarySteps;
using Elarion.Tests.SqlMapping.BoundarySteps.Billing;
using Elarion.Tests.SqlMapping.BoundarySteps.Shipping;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Module boundaries enforced by PostgreSQL (ADR-0172, Docker-gated): <c>db migrate</c> gives Billing and Shipping a role
/// each, and the SQL session runs each module's code under its role, so Shipping reads Billing's read surface but not its
/// private table, and a call into Billing writes Billing's table, all in one transaction. Code in no module runs as the
/// application's role, never as the (superuser) login; a code step's own session, a module's stream handler and a
/// module's hosted service run as their module's role. The host warns at startup about a login that skips the roles
/// (ADR-0181).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlModuleBoundaryTests(PostgreSqlMigrationsFixture fixture)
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

    [Fact]
    public async Task AModule_ReadsAnotherModulesSurface_ButNotItsTables_AndACallIntoItWritesThem_InOneTransaction() {
        var services = await MigratedAsync();
        await using var scope = services.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        using (ModuleCode.Enter(typeof(ShippingStep))) {
            await using var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);

            (await ScalarAsync(session, "SELECT current_user")).Should().Be(_prefix + "_shipping");
            await ExecuteAsync(session, "INSERT INTO shipping.parcels (id, invoice) VALUES (1, 1)");
            (await ScalarAsync(session, "SELECT total FROM billing.invoice_totals WHERE id = 1")).Should().Be(10m);
            (await RefusedAsync(transaction, session, "SELECT total FROM billing.invoices")).Should().BeTrue();

            // Billing's contract: its handler begins a nested unit of work as Billing's code.
            using (ModuleCode.Enter(typeof(BillingStep))) {
                await using var call = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
                (await ScalarAsync(session, "SELECT current_user")).Should().Be(_prefix + "_billing");
                await ExecuteAsync(session, "UPDATE billing.invoices SET total = 20 WHERE id = 1");
                (await RefusedAsync(call, session, "SELECT count(*) FROM shipping.parcels")).Should().BeTrue();
                await call.CommitAsync(Ct);
            }

            // Back as Shipping after the call: the write is there, the private table is still refused.
            (await ScalarAsync(session, "SELECT current_user")).Should().Be(_prefix + "_shipping");
            (await ScalarAsync(session, "SELECT total FROM billing.invoice_totals WHERE id = 1")).Should().Be(20m);
            (await RefusedAsync(transaction, session, "SELECT total FROM billing.invoices")).Should().BeTrue();
            await transaction.CommitAsync(Ct);
        }

        // Outside module code the session runs as the application's role, not as the login (a superuser in the test
        // container): the write is there to see through Billing's surface, Shipping's table is its own.
        (await ScalarAsync(session, "SELECT total FROM billing.invoice_totals WHERE id = 1")).Should().Be(20m);
        (await ScalarAsync(_connectionString!, "SELECT count(*) FROM shipping.parcels")).Should().Be(1L);
    }

    [Fact]
    public async Task CodeInNoModule_RunsAsTheApplicationsRole_EvenForASuperuserLogin() {
        var services = await MigratedAsync();
        await using var scope = services.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();

        (await ScalarAsync(_connectionString!, "SELECT rolsuper FROM pg_roles WHERE rolname = current_user"))
            .Should().Be(true);
        (await ScalarAsync(session, "SELECT current_user")).Should().Be(_prefix + "$app");
        (await ScalarAsync(session, "SELECT total FROM billing.invoice_totals WHERE id = 1")).Should().Be(10m);
        (await ScalarAsync(session, "SELECT count(*) FROM app_notes")).Should().Be(1L);
        var privateRead = () => ScalarAsync(session, "SELECT total FROM billing.invoices");
        (await privateRead.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(InsufficientPrivilege);

        // In a transaction too, and on a one-shot session, which takes on the module's role in module code.
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using (var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            (await ScalarAsync(session, "SELECT current_user")).Should().Be(_prefix + "$app");
            (await RefusedAsync(transaction, session, "SELECT count(*) FROM shipping.parcels")).Should().BeTrue();
        }

        var database = scope.ServiceProvider.GetRequiredService<ISqlDatabase>();
        await using (var oneShot = await database.OpenSessionAsync(Ct)) {
            (await ScalarAsync(oneShot, "SELECT current_user")).Should().Be(_prefix + "$app");
            using var code = ModuleCode.Enter(typeof(ShippingStep));
            (await ScalarAsync(oneShot, "SELECT current_user")).Should().Be(_prefix + "_shipping");
        }
    }

    [Fact]
    public async Task AModulesHostedService_ReadsItsOwnTables_ButNotAnotherModules_AndSoDoesATimerItStarts() {
        var services = await MigratedAsync();
        using var sweeper = new ShippingSweeper(services.GetRequiredService<IServiceScopeFactory>());
        // What the generated registration of a module's hosted [Service] hands the host (ADR-0181).
        var hosted = ModuleHostedService.For(services, typeof(ShippingSweeper), sweeper);

        await hosted.StartAsync(Ct);
        try {
            foreach (var sweep in new[] { await sweeper.Loop.Task.WaitAsync(Ct), await sweeper.Timer.Task.WaitAsync(Ct) }) {
                sweep.User.Should().Be(_prefix + "_shipping");
                sweep.Parcels.Should().Be(0L);
                sweep.BillingRefusal.Should().Be(InsufficientPrivilege);
            }
        }
        finally {
            await hosted.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task ACodeStepThatResolvesItsOwnSession_CreatesObjectsItsStreamsRoleOwns() {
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
    public async Task AStreamHandlerOfAModule_StartsAndReadsEveryStepAsItsRole() {
        var services = await MigratedAsync();
        await using var scope = services.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var stream = new StreamModuleCodeDecorator<int, string>(new ShippingParcelStream(session),
            new StreamHandlerMetadata(typeof(ShippingParcelStream), typeof(int), typeof(string)));

        var started = await stream.HandleAsync(2, Ct);
        var users = new List<string>();
        await foreach (var user in started.Value!.WithCancellation(Ct)) {
            users.Add(user);
            // The consumer between the steps is no module's code.
            (await ScalarAsync(session, "SELECT current_user")).Should().Be(_prefix + "$app");
        }

        users.Should().Equal(Enumerable.Repeat(_prefix + "_shipping", 3));
    }

    [Fact]
    public async Task OutsideATransaction_ModuleCodeRunsUnderItsRole_AndTheConnectionGoesBackAsTheLogin() {
        var services = await MigratedAsync();

        await using (var scope = services.CreateAsyncScope()) {
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            using var code = ModuleCode.Enter(typeof(ShippingStep));

            (await ScalarAsync(session, "SELECT current_user")).Should().Be(_prefix + "_shipping");
            var read = () => ScalarAsync(session, "SELECT total FROM billing.invoices");
            (await read.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(InsufficientPrivilege);
        }

        // The connection went back to the pool as the login: whoever borrows it next starts from there.
        await using (var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct)) {
            await using var command = new NpgsqlCommand("SELECT current_user = session_user", connection);
            (await command.ExecuteScalarAsync(Ct)).Should().Be(true);
        }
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

    [Fact]
    public async Task ASuperuserLogin_IsWarnedAtStartup() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(Ct);
        var login = new NpgsqlConnectionStringBuilder(connectionString).Username;

        var entries = await RunLoginCheckAsync(connectionString);

        var warning = entries.Should().ContainSingle().Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Event.Should().Be(new EventId(1, "ModuleBoundaryLoginSkipsRoles"));
        warning.Message.Should().Contain($"login '{login}' is a superuser").And.Contain("NOSUPERUSER NOBYPASSRLS");
    }

    [Fact]
    public async Task ALoginWithoutSuperuserOrBypassRls_IsNotWarned_AndOneWithBypassRlsIs() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var server = await fixture.CreateDatabaseAsync(Ct);
        var login = _prefix + "_login";
        await ScalarAsync(server, $"CREATE ROLE {login} LOGIN PASSWORD 'boundary-test'");
        var connectionString = new NpgsqlConnectionStringBuilder(server) {
            Username = login, Password = "boundary-test"
        }.ConnectionString;

        // Nothing at all: no warning, and no failed check either.
        (await RunLoginCheckAsync(connectionString)).Should().BeEmpty();

        await ScalarAsync(server, $"ALTER ROLE {login} BYPASSRLS");
        (await RunLoginCheckAsync(connectionString)).Should().ContainSingle()
            .Which.Message.Should().Contain($"login '{login}' is a login with BYPASSRLS");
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

    private static ElarionComposedAssembly Assembly(string name) {
        return new ElarionComposedAssembly { Name = name, Version = "1.0.0" };
    }

    // Runs the startup check of the login as the host runs it, and returns what it logged at any level.
    private async Task<List<(LogLevel Level, EventId Event, string Message)>> RunLoginCheckAsync(string connectionString) {
        var entries = new List<(LogLevel Level, EventId Event, string Message)>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug)
            .AddProvider(new CapturingLoggerProvider(entries, typeof(ModuleBoundaryLoginCheck).FullName!)));
        services.AddElarionPostgreSql(connectionString);
        services.AddPostgreSqlModuleRoles(new PostgreSqlModuleRoleOptions { RolePrefix = _prefix });
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        var check = provider.GetServices<IHostedService>().OfType<ModuleBoundaryLoginCheck>().Single();
        await check.StartAsync(Ct);
        await check.ExecuteTask!.WaitAsync(Ct);
        await check.StopAsync(Ct);
        lock (entries) return [.. entries];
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
    private ServiceProvider Compose(string connectionString, Action<IServiceCollection>? configure = null) {
        var assembly = typeof(PostgreSqlModuleBoundaryTests).Assembly;
        var services = new ServiceCollection();
        services.AddLogging();
        configure?.Invoke(services);
        services.AddElarionPostgreSql(connectionString);
        services.AddPostgreSqlModuleRoles(new PostgreSqlModuleRoleOptions { RolePrefix = _prefix });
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
                // A step that writes through a session of its own, which takes on its stream's role.
                new BillingSessionStep("3", "CREATE TABLE billing.notes (id int PRIMARY KEY)"),
                // A step on a connection of its own, past the session: what it creates is the login's until the stream
                // completes.
                new BillingLoginStep("4", "CREATE TABLE billing.login_notes (id int PRIMARY KEY)"),
                // The application's stream: a table of the application's schema, the application role's.
                new ApplicationStep("1",
                    "CREATE TABLE app_notes (id int PRIMARY KEY); INSERT INTO app_notes (id) VALUES (1);"));
        });
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider;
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
