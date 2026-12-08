using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The SQL session under a host that enforces module boundaries (ADR-0172): it brings the connection's role in line with
/// the module code that runs now, with <c>SET LOCAL ROLE</c> inside a transaction and <c>SET ROLE</c> outside one, puts
/// the caller's role back after a nested unit of work of another module, and hands the connection back as the login.
/// </summary>
public sealed class SqlSessionRoleTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutsideATransaction_TheSessionSetsTheRoleOnce_AndResetsItBeforeTheConnectionGoes() {
        var (session, roles, connection) = NewSession("\"shop_billing\"");

        await session.GetConnectionAsync(Ct);
        await session.GetConnectionAsync(Ct);
        roles.Role = null;
        await session.GetConnectionAsync(Ct);
        roles.Role = "\"shop_shipping\"";
        await session.GetConnectionAsync(Ct);
        await session.DisposeAsync();

        connection.Log.Should().Equal(
            "SET ROLE \"shop_billing\"", "RESET ROLE", "SET ROLE \"shop_shipping\"", "RESET ROLE");
    }

    [Fact]
    public async Task ATransaction_TakesOnTheRoleWithSetLocal_AndANestedUnitOfWorkOfAnotherModulePutsTheCallersBack() {
        var (session, roles, connection) = NewSession("\"shop_billing\"");
        IUnitOfWork uow = session;

        var root = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
        roles.Role = "\"shop_shipping\"";
        var nested = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await session.GetConnectionAsync(Ct);
        await nested.CommitAsync(Ct);
        await nested.DisposeAsync();
        roles.Role = "\"shop_billing\"";
        await session.GetConnectionAsync(Ct);
        await root.CommitAsync(Ct);
        await root.DisposeAsync();
        // SET LOCAL ended with the transaction: outside it the connection is the login again.
        await session.GetConnectionAsync(Ct);
        await session.DisposeAsync();

        connection.Log.Should().Equal(
            "BEGIN",
            "SET LOCAL ROLE \"shop_billing\"",
            "SAVEPOINT elarion_uow_nested_1",
            "SET LOCAL ROLE \"shop_shipping\"",
            "RELEASE elarion_uow_nested_1",
            "SET LOCAL ROLE \"shop_billing\"",
            "COMMIT",
            "SET ROLE \"shop_billing\"",
            "RESET ROLE");
    }

    [Fact]
    public async Task ANestedUnitOfWorkThatRollsBack_LeavesTheRoleToTheSavepoint() {
        var (session, roles, connection) = NewSession("\"shop_billing\"");
        IUnitOfWork uow = session;

        await using var root = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
        roles.Role = "\"shop_shipping\"";
        await (await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)).DisposeAsync();
        roles.Role = "\"shop_billing\"";
        await session.GetConnectionAsync(Ct);

        connection.Log.Should().Equal(
            "BEGIN",
            "SET LOCAL ROLE \"shop_billing\"",
            "SAVEPOINT elarion_uow_nested_1",
            "SET LOCAL ROLE \"shop_shipping\"",
            "ROLLBACK TO elarion_uow_nested_1");
    }

    [Fact]
    public async Task RollingBackToANamedSavepoint_TakesBackTheRoleSetAfterIt() {
        var (session, roles, connection) = NewSession(null);
        IUnitOfWork uow = session;

        await using var root = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await root.CreateSavepointAsync("before_call", Ct);
        roles.Role = "\"shop_shipping\"";
        await session.GetConnectionAsync(Ct);
        await root.RollbackToSavepointAsync("before_call", Ct);
        await session.GetConnectionAsync(Ct);

        connection.Log.Should().Equal(
            "BEGIN",
            "SAVEPOINT before_call",
            "SET LOCAL ROLE \"shop_shipping\"",
            "ROLLBACK TO before_call",
            "SET LOCAL ROLE \"shop_shipping\"");
    }

    [Fact]
    public async Task ATransactionOverASessionRole_SwitchesBackToTheLoginWithSetLocalRoleNone() {
        var (session, roles, connection) = NewSession("\"shop_billing\"");
        IUnitOfWork uow = session;

        await session.GetConnectionAsync(Ct);
        roles.Role = null;
        await using (await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
        }

        connection.Log.Should().Equal("SET ROLE \"shop_billing\"", "BEGIN", "SET LOCAL ROLE NONE", "ROLLBACK");
    }

    [Fact]
    public async Task AConnectionClosedByAParticipant_OpensAgainAsTheLogin() {
        var (session, _, connection) = NewSession("\"shop_billing\"");

        await session.GetConnectionAsync(Ct);
        connection.Close();
        await session.GetConnectionAsync(Ct);
        // What an EF context's interceptor does before it closes the connection it opened itself.
        session.ReleaseConnection();
        session.PrepareStatement();

        connection.Log.Should().Equal(
            "SET ROLE \"shop_billing\"", "SET ROLE \"shop_billing\"", "RESET ROLE", "SET ROLE \"shop_billing\"");
    }

    [Fact]
    public async Task AFailedSwitch_IsTriedAgainOnTheNextStatement() {
        var (session, _, connection) = NewSession("\"shop_billing\"");
        connection.FailNext = true;

        var failed = async () => await session.GetConnectionAsync(Ct);

        await failed.Should().ThrowAsync<InvalidOperationException>();
        await session.GetConnectionAsync(Ct);
        connection.Log.Should().Equal("SET ROLE \"shop_billing\"");
    }

    [Fact]
    public async Task WithoutRoles_TheSessionSendsNoRoleStatement() {
        var connection = new RecordingConnection();
        var session = new SqlSession(new DataSourceSqlDatabase(new RecordingDataSource(connection)));
        IUnitOfWork uow = session;

        await session.GetConnectionAsync(Ct);
        await using (var scope = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct))
            await scope.CommitAsync(Ct);
        await session.DisposeAsync();

        connection.Log.Should().Equal("BEGIN", "COMMIT");
    }

    [Fact]
    public async Task AOneShotSession_SwitchesLikeTheScopedSession_AndGoesBackAsTheLogin() {
        var connection = new RecordingConnection();
        var roles = new FakeRoles { Role = "\"shop_billing\"" };
        ISqlDatabase database = new DataSourceSqlDatabase(new RecordingDataSource(connection), roles);

        await using (var session = await database.OpenSessionAsync(Ct)) {
            await session.GetConnectionAsync(Ct);
            await session.GetConnectionAsync(Ct);
            await using (var transaction = await session.BeginTransactionAsync(cancellationToken: Ct)) {
                roles.Role = "\"shop_shipping\"";
                await transaction.GetConnectionAsync(Ct);
                await transaction.CommitAsync(Ct);
            }

            await session.GetConnectionAsync(Ct);
        }

        connection.Log.Should().Equal(
            "SET ROLE \"shop_billing\"",
            "BEGIN",
            "SET LOCAL ROLE \"shop_shipping\"",
            "COMMIT",
            "SET ROLE \"shop_shipping\"",
            "RESET ROLE");
    }

    [Fact]
    public async Task AOneShotTransaction_TakesOnTheRoleWithSetLocal_AndTheCatalogsSessionSwitchesToo() {
        var connection = new RecordingConnection();
        var roles = new FakeRoles { Role = "\"shop_billing\"" };
        ISqlDatabase database = new DataSourceSqlDatabase(new RecordingDataSource(connection), roles);
        ISqlCatalogDatabase catalog = new DataSourceCatalogDatabase(new RecordingDataSource(connection), roles);

        await using (var transaction = await database.BeginTransactionAsync(Ct)) {
            await transaction.GetConnectionAsync(Ct);
            await transaction.GetConnectionAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        await using (var session = await catalog.OpenSessionAsync(Ct))
            await session.GetConnectionAsync(Ct);

        connection.Log.Should().Equal(
            "BEGIN", "SET LOCAL ROLE \"shop_billing\"", "COMMIT", "SET ROLE \"shop_billing\"", "RESET ROLE");
    }

    [Fact]
    public async Task WithoutRoles_AOneShotSessionSendsNoRoleStatement() {
        var connection = new RecordingConnection();
        ISqlDatabase database = new DataSourceSqlDatabase(new RecordingDataSource(connection));

        await using (var session = await database.OpenSessionAsync(Ct)) {
            await session.GetConnectionAsync(Ct);
            await using var transaction = await session.BeginTransactionAsync(cancellationToken: Ct);
            await transaction.GetConnectionAsync(Ct);
        }

        connection.Log.Should().Equal("BEGIN", "ROLLBACK");
    }

    [Fact]
    public async Task CodeInNoModule_RunsAsTheApplicationsRole_NeverAsTheLogin() {
        var connection = new RecordingConnection();
        var roles = new PostgreSqlModuleRoles("shop", [
            new MigrationStream {
                Name = "billing", Schema = "billing",
                Scopes = [new MigrationStreamScope(typeof(SqlSessionRoleTests).Assembly, "Elarion.Tests.SqlMapping")]
            }
        ]);
        var session = new SqlSession(new DataSourceSqlDatabase(new RecordingDataSource(connection)), roles);
        IUnitOfWork uow = session;

        await using (var root = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            using (ModuleCode.Enter(typeof(SqlSessionRoleTests)))
                await session.GetConnectionAsync(Ct);
            await session.GetConnectionAsync(Ct);
            await root.CommitAsync(Ct);
        }

        // Outside a transaction too, and a type of no module is no module code either.
        using (ModuleCode.Enter(typeof(string)))
            await session.GetConnectionAsync(Ct);
        await session.DisposeAsync();

        connection.Log.Should().Equal(
            "BEGIN",
            "SET LOCAL ROLE \"shop$app\"",
            "SET LOCAL ROLE \"shop_billing\"",
            "SET LOCAL ROLE \"shop$app\"",
            "COMMIT",
            "SET ROLE \"shop$app\"",
            "RESET ROLE");
    }

    [Fact]
    public async Task AHandler_RunsAsItsModuleCode_AndTheCallerRunsAsItsOwnAfterTheCall() {
        var inner = new CapturingHandler();
        var decorator = new ModuleCodeDecorator<string, Type?>(inner,
            new HandlerMetadata(typeof(CapturingHandler), typeof(string), typeof(Type)));

        using (ModuleCode.Enter(typeof(SqlSessionRoleTests))) {
            var seen = await decorator.HandleAsync("call", Ct);

            seen.Should().Be(typeof(CapturingHandler));
            ModuleCode.Current.Should().Be(typeof(SqlSessionRoleTests));
        }

        ModuleCode.Current.Should().BeNull();
    }

    [Fact]
    public void ModuleCode_IsEnteredOnlyWhenTheHostTracksIt() {
        var tracked = new ServiceCollection().AddSingleton(ModuleCodeTracking.Instance).BuildServiceProvider();
        var untracked = new ServiceCollection().BuildServiceProvider();

        using (ModuleCode.EnterIfTracked(untracked, typeof(SqlSessionRoleTests)))
            ModuleCode.Current.Should().BeNull();
        using (ModuleCode.EnterIfTracked(tracked, typeof(SqlSessionRoleTests)))
            ModuleCode.Current.Should().Be(typeof(SqlSessionRoleTests));
        ModuleCode.Current.Should().BeNull();
    }

    [Fact]
    public void EnforceModuleBoundaries_OnSqlite_Throws() {
        var elarion = Builder();
        elarion.UseSqlite("Data Source=:memory:");

        var enforce = () => elarion.EnforceModuleBoundaries();

        enforce.Should().Throw<InvalidOperationException>().WithMessage("*SQLite has no roles*");
    }

    [Fact]
    public void EnforceModuleBoundaries_OnPostgreSql_TracksModuleCode_AndNamesTheRolesAfterTheLogin() {
        var elarion = Builder();
        elarion.UsePostgreSql("Host=localhost;Database=shop;Username=shop_login").EnforceModuleBoundaries();
        var assembly = typeof(SqlSessionRoleTests).Assembly;
        // A module's generated registration adds its stream to the container; a host may add one to the options.
        elarion.Services.AddSingleton(new MigrationStream {
            Name = "sql", Schema = "sql", Scopes = [new MigrationStreamScope(assembly, "Elarion.Tests.SqlMapping")]
        });
        elarion.Services.AddElarionMigrations(options => options.AddStream(new MigrationStream {
            Name = "migrations", Schema = "migrations", Scopes = [new MigrationStreamScope(assembly, "Elarion.Tests.Migrations")]
        }));

        using var services = elarion.Services.BuildServiceProvider();

        services.GetService<ModuleCodeTracking>().Should().NotBeNull();
        var roles = services.GetRequiredService<ISqlSessionRoles>();
        using (ModuleCode.Enter(typeof(SqlSessionRoleTests)))
            roles.CurrentRole().Should().Be("\"shop_login_sql\"");
        using (ModuleCode.Enter(typeof(Elarion.Tests.Migrations.PostgreSqlMigrationsFixture)))
            roles.CurrentRole().Should().Be("\"shop_login_migrations\"");
        // Fail closed: code in no module runs as the application's role, never as the login.
        roles.CurrentRole().Should().Be("\"shop_login$app\"");
        using (ModuleCode.Enter(typeof(string)))
            roles.CurrentRole().Should().Be("\"shop_login$app\"");
    }

    [Fact]
    public void ARolePrefix_ReplacesTheLogin_AndAConnectionStringWithoutALoginNeedsOne() {
        new PostgreSqlModuleBoundaryOptions().ResolvePrefix("Host=localhost;Username=shop_login").Should().Be("shop_login");
        new PostgreSqlModuleBoundaryOptions { RolePrefix = "shop" }.ResolvePrefix("Host=localhost;Username=shop_login")
            .Should().Be("shop");

        var noLogin = () => new PostgreSqlModuleBoundaryOptions().ResolvePrefix("Host=localhost");

        noLogin.Should().Throw<InvalidOperationException>().WithMessage("*RolePrefix*");
    }

    private static IElarionBuilder Builder() {
        var host = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        return new ElarionBuilder(host.Services, host.Configuration, host.Environment);
    }

    private static (SqlSession Session, FakeRoles Roles, RecordingConnection Connection) NewSession(string? role) {
        var connection = new RecordingConnection();
        var roles = new FakeRoles { Role = role };
        return (new SqlSession(new DataSourceSqlDatabase(new RecordingDataSource(connection)), roles), roles, connection);
    }

    private sealed class FakeRoles : ISqlSessionRoles {
        public string? Role { get; set; }

        public string? CurrentRole() {
            return Role;
        }
    }

    private sealed class CapturingHandler : IHandler<string, Type?> {
        public async ValueTask<Type?> HandleAsync(string request, CancellationToken ct) {
            await Task.Yield();
            return ModuleCode.Current;
        }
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

        public bool FailNext { get; set; }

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
            if (FailNext) {
                FailNext = false;
                throw new InvalidOperationException("The statement failed.");
            }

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
