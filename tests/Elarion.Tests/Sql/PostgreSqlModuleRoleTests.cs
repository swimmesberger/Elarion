using AwesomeAssertions;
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
    private ServiceProvider Compose(string connectionString, Action<IServiceCollection>? configure = null,
        bool moduleRoles = true, params ICodeMigration[] steps) {
        var assembly = typeof(PostgreSqlModuleRoleTests).Assembly;
        var services = new ServiceCollection();
        services.AddLogging();
        configure?.Invoke(services);
        services.AddElarionPostgreSql(connectionString);
        if (moduleRoles) services.AddPostgreSqlModuleRoles(new PostgreSqlModuleRoleOptions { RolePrefix = _prefix });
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
                // A step that writes through a session of its own, which runs as the login.
                new BillingSessionStep("3", "CREATE TABLE billing.notes (id int PRIMARY KEY)"),
                // A step on a connection of its own, past the session: what it creates is the login's until the stream
                // completes.
                new BillingLoginStep("4", "CREATE TABLE billing.login_notes (id int PRIMARY KEY)"),
                // The application's stream: a table of the application's schema, the application role's.
                new ApplicationStep("1",
                    "CREATE TABLE app_notes (id int PRIMARY KEY); INSERT INTO app_notes (id) VALUES (1);"));
            if (steps.Length > 0) options.AddCodeMigrations(steps);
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
