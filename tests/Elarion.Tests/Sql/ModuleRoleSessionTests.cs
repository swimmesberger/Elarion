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
