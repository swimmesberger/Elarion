using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Pipeline;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The SQL session under a host with module roles (spec 0089, ADR-0248): the roles are the business of <c>db migrate</c>,
/// so while the host serves no session sends a statement that sets or resets a role, in a transaction or outside one.
/// Nothing connects: the sessions run over a connection that records what it is given.
/// </summary>
public sealed class ModuleRoleSessionTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AHostWithModuleRoles_SendsNoRoleStatement_InATransactionAndOutsideOne() {
        var connection = new RecordingConnection();
        var elarion = Builder();
        elarion.UsePostgreSql("Host=localhost;Database=shop;Username=shop_login").UseModuleRoles();
        // Two modules with a schema each, as their generated registrations add their streams.
        var assembly = typeof(ModuleRoleSessionTests).Assembly;
        elarion.Services.AddSingleton(new MigrationStream {
            Name = "sql", Schema = "sql", Scopes = [new MigrationStreamScope(assembly, "Elarion.Tests.SqlMapping")]
        });
        elarion.Services.AddSingleton(new MigrationStream {
            Name = "migrations", Schema = "migrations",
            Scopes = [new MigrationStreamScope(assembly, "Elarion.Tests.Migrations")]
        });
        elarion.Services.Replace(ServiceDescriptor.Singleton<ISqlDatabase>(
            new DataSourceSqlDatabase(new RecordingDataSource(connection))));
        elarion.Services.Replace(ServiceDescriptor.Singleton<ISqlCatalogDatabase>(
            new DataSourceCatalogDatabase(new RecordingDataSource(connection))));
        await using var services = elarion.Services.BuildServiceProvider();

        await using (var scope = services.CreateAsyncScope()) {
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var enlistment = scope.ServiceProvider.GetRequiredService<ISqlSessionEnlistment>();

            // The scoped session outside a transaction, and what an EF Core context's interceptors ask of it.
            await session.GetConnectionAsync(Ct);
            enlistment.PrepareStatement();
            await enlistment.PrepareStatementAsync(Ct);
            enlistment.ReleaseConnection();

            // A transaction, and a nested unit of work in it (a handler called through another module's contract).
            await using (var root = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                await session.GetConnectionAsync(Ct);
                await using (var nested = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                    await session.GetConnectionAsync(Ct);
                    await nested.CommitAsync(Ct);
                }

                await session.GetConnectionAsync(Ct);
                await root.CommitAsync(Ct);
            }

            await session.GetConnectionAsync(Ct);
        }

        var database = services.GetRequiredService<ISqlDatabase>();
        // A one-shot session, outside a transaction and with one it begins.
        await using (var session = await database.OpenSessionAsync(Ct)) {
            await session.GetConnectionAsync(Ct);
            await using var transaction = await session.BeginTransactionAsync(cancellationToken: Ct);
            await transaction.GetConnectionAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        // A one-shot transaction, on the database and on the catalog.
        await using (var transaction = await database.BeginTransactionAsync(Ct)) {
            await transaction.GetConnectionAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        await using (var session = await services.GetRequiredService<ISqlCatalogDatabase>().OpenSessionAsync(Ct))
            await session.GetConnectionAsync(Ct);

        connection.Log.Should().Equal(
            "BEGIN", "SAVEPOINT elarion_uow_nested_1", "RELEASE elarion_uow_nested_1", "COMMIT",
            "BEGIN", "COMMIT",
            "BEGIN", "COMMIT");
        connection.Log.Should().NotContain(static statement => statement.Contains("ROLE", StringComparison.Ordinal));
    }

    [Fact]
    public void UseModuleRoles_OnSqlite_ThrowsAndNamesIt() {
        var elarion = Builder();
        elarion.UseSqlite("Data Source=:memory:");

        var useRoles = () => elarion.UseModuleRoles();

        useRoles.Should().Throw<InvalidOperationException>().WithMessage("UseModuleRoles *SQLite has no roles*");
    }

    [Fact]
    public void UseModuleRoles_OnPostgreSql_RegistersOnlyItsOptions_AndNamesTheRolesAfterTheLogin() {
        var elarion = Builder();
        elarion.UsePostgreSql("Host=localhost;Database=shop;Username=shop_login");
        var before = elarion.Services.ToList();

        elarion.UseModuleRoles();

        // No role for the code that runs now, no marker that tracks it, no check of the login at start.
        elarion.Services.Except(before).Select(static descriptor => descriptor.ServiceType).Should()
            .Equal(typeof(PostgreSqlModuleRoleOptions));
        using var services = elarion.Services.BuildServiceProvider();
        services.GetRequiredService<PostgreSqlModuleRoleOptions>().ResolvePrefix("Host=localhost;Username=shop_login")
            .Should().Be("shop_login");
    }

    [Fact]
    public void WithoutModuleRoles_NoRoleIsCreated() {
        var elarion = Builder();
        elarion.UsePostgreSql("Host=localhost;Database=shop;Username=shop_login");

        using var services = elarion.Services.BuildServiceProvider();

        // The migration databases create roles only with the options UseModuleRoles registers.
        services.GetService<PostgreSqlModuleRoleOptions>().Should().BeNull();
    }

    [Fact]
    public void ARolePrefix_ReplacesTheLogin_AndAConnectionStringWithoutALoginNeedsOne() {
        new PostgreSqlModuleRoleOptions().ResolvePrefix("Host=localhost;Username=shop_login").Should().Be("shop_login");
        new PostgreSqlModuleRoleOptions { RolePrefix = "shop" }.ResolvePrefix("Host=localhost;Username=shop_login")
            .Should().Be("shop");

        var noLogin = () => new PostgreSqlModuleRoleOptions().ResolvePrefix("Host=localhost");

        noLogin.Should().Throw<InvalidOperationException>().WithMessage("*RolePrefix*");
    }

    // Spec 0089, FR-011: the role is a start-up option of every connection of the data source the framework builds.
    [Fact]
    public void TheDataSource_CarriesTheRoleAsAStartupOption() {
        using var services = RunAs("Shipping", "Host=localhost;Database=shop;Username=shop_login");

        var dataSource = services.GetRequiredService<NpgsqlDataSource>();

        new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Options.Should().Be("-c role=shop_login_shipping");
    }

    // Spec 0089, FR-011: the options the application set, in its connection string and in its configuration of the
    // builder, stay, and the role comes after them.
    [Fact]
    public void TheDataSource_KeepsTheApplicationsOwnOptions_AndAddsTheRoleAfterThem() {
        using var services = RunAs("Shipping",
            "Host=localhost;Database=shop;Username=shop_login;Options=-c statement_timeout=5000",
            db => db.ConnectionStringBuilder.Options += " -c lock_timeout=1000");

        var dataSource = services.GetRequiredService<NpgsqlDataSource>();

        new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Options.Should()
            .Be("-c statement_timeout=5000 -c lock_timeout=1000 -c role=shop_login_shipping");
    }

    // PostgreSQL splits the start-up options at a space unless a backslash escapes it, and reads a doubled backslash as
    // one.
    [Fact]
    public void TheDataSource_EscapesASpaceAndABackslashInTheRolesName() {
        using var services = RunAs("Shipping", "Host=localhost;Database=shop;Username=shop_login",
            rolePrefix: @"shop login\x");

        var dataSource = services.GetRequiredService<NpgsqlDataSource>();

        new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Options.Should()
            .Be(@"-c role=shop\ login\\x_shipping");
        RunAsModuleRole.WithRole(null, "app$statistics").Should().Be("-c role=app$statistics");
    }

    // PostgreSQL splits the start-up options at any whitespace, a tab and a line break as much as a space.
    [Theory]
    [InlineData("shop\tlogin", "-c role=shop\\\tlogin_shipping")]
    [InlineData("shop\nlogin", "-c role=shop\\\nlogin_shipping")]
    [InlineData("shop\rlogin", "-c role=shop\\\rlogin_shipping")]
    [InlineData("shop\u00a0login", "-c role=shop\\\u00a0login_shipping")]
    public void TheRolesName_EscapesEveryWhitespaceCharacter(string prefix, string option) {
        RunAsModuleRole.WithRole(null, prefix + "_shipping").Should().Be(option);
    }

    // Spec 0089, FR-011: each tenant store's data source is built the same way, so its connections carry the role too.
    [Fact]
    public void ATenantStoresDataSource_CarriesTheRole_AndItsMigrationConnectsWithout() {
        const string catalog = "Host=localhost;Database=shop;Username=shop_login;Password=secret";
        using var services = RunAs("Shipping", catalog);
        var stores = new PostgreSqlTenantStoreProvider(services, catalog, new PostgreSqlTenantStoreOptions(),
            PostgreSqlMigrationRunner.DefaultAdvisoryLockKey);

        using var dataSource = (NpgsqlDataSource)stores.CreateDataSource("shop_acme");
        using var direct = (NpgsqlDataSource)stores.CreateDirectDataSource("shop_acme");
        var migration = (PostgreSqlMigrationDatabase)stores.CreateMigrationDatabase(direct, new MigrationOptions(), null);

        new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Options.Should().Be("-c role=shop_login_shipping");
        var login = new NpgsqlConnectionStringBuilder(direct.ConnectionString);
        login.Options.Should().BeNullOrEmpty("a connection with the role cannot open before the migration creates it");
        login.Database.Should().Be("shop_acme");
        login.Username.Should().Be("shop_login");
        migration.OpensItsOwnConnection.Should().BeFalse("it borrows the data source it was given, which is the login's");
    }

    // Spec 0089, FR-014: db migrate and db drop-stream connect as the login, by the connection string without the
    // start-up role, on a connection of their own; a host that runs as no module migrates over its data source.
    [Fact]
    public void TheMigrationDatabase_OfAHostThatRunsAsAModule_ConnectsWithoutTheRole() {
        const string connectionString = "Host=localhost;Database=shop;Username=shop_login;Password=secret";
        using var services = RunAs("Shipping", connectionString);

        var migration = (PostgreSqlMigrationDatabase)services.GetRequiredService<IMigrationDatabaseFactory>()
            .Create(new MigrationOptions(), null);

        migration.OpensItsOwnConnection.Should().BeTrue("a connection of the data source starts with the role");
        var login = new NpgsqlConnectionStringBuilder(services.GetRequiredService<PostgreSqlLoginConnection>().ConnectionString);
        login.Options.Should().BeNullOrEmpty();
        login.Username.Should().Be("shop_login");
        login.Password.Should().Be("secret");

        var elarion = Builder();
        elarion.UsePostgreSql(connectionString).UseModuleRoles();
        using var withoutRunAs = elarion.Services.BuildServiceProvider();
        ((PostgreSqlMigrationDatabase)withoutRunAs.GetRequiredService<IMigrationDatabaseFactory>()
            .Create(new MigrationOptions(), null)).OpensItsOwnConnection.Should()
            .BeFalse("it borrows the data source's connections");
    }

    // Nothing prints the login's connection string: not the registration, not the service descriptor that holds it.
    [Fact]
    public void TheLoginsConnectionString_IsPrintedNowhere() {
        const string connectionString = "Host=localhost;Database=shop;Username=shop_login;Password=secret";
        var elarion = Builder();
        elarion.UsePostgreSql(connectionString).UseModuleRoles(roles => roles.RunAs = "Shipping");

        var descriptor = elarion.Services.Single(static d => d.ServiceType == typeof(PostgreSqlLoginConnection));

        descriptor.ImplementationInstance!.ToString().Should().NotContain("secret").And.NotContain("Host=");
        descriptor.ToString().Should().NotContain("secret");
    }

    // Spec 0089, FR-014: the services of a database command do not serve, so they do not run as the module; the same
    // registrations built as the host do.
    [Fact]
    public void TheServicesOfADatabaseCommand_CarryNoStartupRole_WhereTheHostsDo() {
        const string catalog = "Host=localhost;Database=shop;Username=shop_login;Password=secret";
        var elarion = Builder();
        elarion.UsePostgreSql(catalog).UseModuleRoles(roles => roles.RunAs = "Shipping");
        elarion.Services.AddSingleton(Composition());

        using (var host = elarion.Services.BuildServiceProvider())
            new NpgsqlConnectionStringBuilder(host.GetRequiredService<NpgsqlDataSource>().ConnectionString).Options
                .Should().Be("-c role=shop_login_shipping");

        using var command = ElarionCommands.BuildCommandProvider(elarion.Services);
        new NpgsqlConnectionStringBuilder(command.GetRequiredService<NpgsqlDataSource>().ConnectionString).Options
            .Should().BeNullOrEmpty();
        ((PostgreSqlMigrationDatabase)command.GetRequiredService<IMigrationDatabaseFactory>()
            .Create(new MigrationOptions(), null)).OpensItsOwnConnection.Should()
            .BeFalse("the command's data source is the login's, as on a host that runs as no module");
        var stores = new PostgreSqlTenantStoreProvider(command, catalog, new PostgreSqlTenantStoreOptions(),
            PostgreSqlMigrationRunner.DefaultAdvisoryLockKey);
        using var store = (NpgsqlDataSource)stores.CreateDataSource("shop_acme");
        new NpgsqlConnectionStringBuilder(store.ConnectionString).Options.Should().BeNullOrEmpty();
        ((PostgreSqlMigrationDatabase)stores.CreateMigrationDatabase(store, new MigrationOptions(), null))
            .OpensItsOwnConnection.Should().BeFalse();
    }

    // Spec 0089, FR-011: the listeners on the host's data source, client events across the nodes and the hints, listen
    // with the module's role; a data source the package builds over a connection string handed to it stays the login's.
    [Fact]
    public void TheListenersOnTheHostsDataSource_CarryTheRole() {
        const string connectionString = "Host=localhost;Database=shop;Username=shop_login";
        var elarion = Builder();
        elarion.UsePostgreSql(connectionString).UseModuleRoles(roles => roles.RunAs = "Shipping");
        elarion.Services.AddSingleton(Composition());
        elarion.Services.AddLogging();
        elarion.Services.AddElarionPostgreSqlClientEvents();
        using var services = elarion.Services.BuildServiceProvider();

        var broadcaster = services.GetRequiredService<Elarion.ClientEvents.PostgreSql.PostgreSqlClientEventBroadcaster>();

        broadcaster.DataSource.Should().BeSameAs(services.GetRequiredService<NpgsqlDataSource>());
        new NpgsqlConnectionStringBuilder(broadcaster.DataSource.ConnectionString).Options.Should()
            .Be("-c role=shop_login_shipping");

        var own = new ServiceCollection().AddLogging().AddElarionPostgreSqlClientEvents(connectionString);
        using var ownServices = own.BuildServiceProvider();
        new NpgsqlConnectionStringBuilder(ownServices
                .GetRequiredService<Elarion.ClientEvents.PostgreSql.PostgreSqlClientEventBroadcaster>().DataSource
                .ConnectionString).Options.Should().BeNullOrEmpty();
    }

    // Spec 0089, FR-015: a module the host does not compose stops the host at start, and the data source refuses to be
    // built with the same sentence when it is resolved first.
    [Fact]
    public void RunAs_AModuleTheHostDoesNotCompose_StopsTheHost() {
        var (elarion, services) = RunAsHost("Statistics");
        using var _ = services;

        StartGaps(elarion, services).Should().ContainSingle().Which.Should().Be(
            "UseModuleRoles runs the host as module 'Statistics', and the host composes no module of that name; it " +
            "composes Notifications, Shipping.");
        var resolve = () => services.GetRequiredService<NpgsqlDataSource>();
        resolve.Should().Throw<InvalidOperationException>().WithMessage("*module 'Statistics'*composes no module*");
    }

    // Spec 0089, FR-015: a composed module that declares no schema has no role to run as.
    [Fact]
    public void RunAs_AModuleWithoutASchema_StopsTheHost() {
        var (elarion, services) = RunAsHost("Notifications");
        using var _ = services;

        StartGaps(elarion, services).Should().ContainSingle().Which.Should()
            .StartWith("UseModuleRoles runs the host as module 'Notifications', which declares no schema");
    }

    // Spec 0089, FR-016: a data source the application built and handed over is not the framework's, so it carries no
    // role; the host stops and says where the role is set.
    [Fact]
    public void RunAs_BesideADataSourceOfTheApplication_StopsTheHost() {
        using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=shop;Username=shop_login");
        var elarion = Builder();
        elarion.Services.AddElarionPostgreSql(dataSource);
        elarion.UsePostgreSql("Host=localhost;Database=shop;Username=shop_login")
            .UseModuleRoles(roles => roles.RunAs = "Shipping");
        elarion.Services.AddSingleton(Composition());
        using var services = elarion.Services.BuildServiceProvider();

        var gap = StartGaps(elarion, services).Should().ContainSingle().Which;

        gap.Should().Contain("module 'Shipping'").And.Contain("a data source the framework builds");
        var migrate = () => services.GetRequiredService<IMigrationDatabaseFactory>().Create(new MigrationOptions(), null);
        migrate.Should().Throw<InvalidOperationException>().WithMessage(gap);
    }

    [Fact]
    public void RunAs_AComposedModuleWithASchema_PassesTheStartCheck() {
        var (elarion, services) = RunAsHost("Shipping");
        using var _ = services;

        StartGaps(elarion, services).Should().BeEmpty();
    }

    private static (IElarionBuilder Elarion, ServiceProvider Services) RunAsHost(string module) {
        var elarion = Builder();
        elarion.UsePostgreSql("Host=localhost;Database=shop;Username=shop_login")
            .UseModuleRoles(roles => roles.RunAs = module);
        elarion.Services.AddSingleton(Composition());
        return (elarion, elarion.Services.BuildServiceProvider());
    }

    private static ServiceProvider RunAs(string module, string connectionString,
        Action<NpgsqlSlimDataSourceBuilder>? configure = null, string? rolePrefix = null) {
        var elarion = Builder();
        elarion.UsePostgreSql(connectionString, configure).UseModuleRoles(roles => {
            roles.RunAs = module;
            roles.RolePrefix = rolePrefix;
        });
        elarion.Services.AddSingleton(Composition());
        return elarion.Services.BuildServiceProvider();
    }

    // What the start check of the composition asks of the checks UseModuleRoles added.
    private static List<string> StartGaps(IElarionBuilder elarion, IServiceProvider services) {
        return [.. ((ElarionBuilder)elarion).StartChecks.Select(check => check(services)).OfType<string>()];
    }

    // Shipping keeps a schema; Notifications declares none.
    private static ElarionCompositionDescription Composition() {
        return new ElarionCompositionDescription {
            Application = new ElarionComposedAssembly { Name = "Shop", Version = "1.0.0" },
            Modules = [
                new ElarionComposedModule {
                    Name = "Shipping", Schema = "shipping",
                    Assembly = new ElarionComposedAssembly { Name = "Shop.Shipping", Version = "1.0.0" }
                },
                new ElarionComposedModule {
                    Name = "Notifications",
                    Assembly = new ElarionComposedAssembly { Name = "Shop.Notifications", Version = "1.0.0" }
                }
            ]
        };
    }

    private static IElarionBuilder Builder() {
        var host = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        return new ElarionBuilder(host.Services, host.Configuration, host.Environment);
    }

    private sealed class RecordingDataSource(RecordingConnection connection) : DbDataSource {
        public override string ConnectionString => "";

        protected override DbConnection CreateDbConnection() {
            return connection;
        }
    }

    // A connection that runs nothing and records every statement and transaction step it is given.
    private sealed class RecordingConnection : DbConnection {
        private ConnectionState _state = ConnectionState.Closed;

        public List<string> Log { get; } = [];

        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "recording";

        public override string DataSource => "recording";

        public override string ServerVersion => "1";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) {
        }

        public override void Close() {
            if (_state == ConnectionState.Closed) return;

            _state = ConnectionState.Closed;
            OnStateChange(new StateChangeEventArgs(ConnectionState.Open, ConnectionState.Closed));
        }

        public override void Open() {
            _state = ConnectionState.Open;
            OnStateChange(new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));
        }

        protected override void Dispose(bool disposing) {
            if (disposing) Close();
            base.Dispose(disposing);
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) {
            Log.Add("BEGIN");
            return new RecordingTransaction(this);
        }

        protected override DbCommand CreateDbCommand() {
            return new RecordingCommand(this);
        }

        public void Execute(string statement) {
            Log.Add(statement);
        }
    }

    private sealed class RecordingTransaction(RecordingConnection connection) : DbTransaction {
        private bool _ended;

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        public override bool SupportsSavepoints => true;

        protected override DbConnection DbConnection => connection;

        public override void Commit() {
            _ended = true;
            connection.Log.Add("COMMIT");
        }

        public override void Rollback() {
            _ended = true;
            connection.Log.Add("ROLLBACK");
        }

        public override void Save(string savepointName) {
            connection.Log.Add("SAVEPOINT " + savepointName);
        }

        public override void Rollback(string savepointName) {
            connection.Log.Add("ROLLBACK TO " + savepointName);
        }

        public override void Release(string savepointName) {
            connection.Log.Add("RELEASE " + savepointName);
        }

        protected override void Dispose(bool disposing) {
            if (disposing && !_ended) Rollback();
            base.Dispose(disposing);
        }
    }

    private sealed class RecordingCommand(RecordingConnection connection) : DbCommand {
        [AllowNull]
        public override string CommandText { get; set; } = "";

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; } = connection;

        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() {
        }

        public override int ExecuteNonQuery() {
            connection.Execute(CommandText);
            return 0;
        }

        public override object? ExecuteScalar() {
            connection.Execute(CommandText);
            return null;
        }

        public override void Prepare() {
        }

        protected override DbParameter CreateDbParameter() {
            throw new NotSupportedException();
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) {
            throw new NotSupportedException();
        }
    }
}
