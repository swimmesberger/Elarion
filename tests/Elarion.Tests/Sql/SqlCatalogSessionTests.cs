using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The catalog session and the SQL session (ADR-0160): two types the compiler keeps apart, one instance on a host with
/// one database, and two sessions on two databases when the catalog is kept apart.
/// </summary>
public sealed class SqlCatalogSessionTests : IDisposable {
    private readonly string _data = TempFile("data");
    private readonly string _catalog = TempFile("catalog");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _data, _catalog })
            if (File.Exists(path)) File.Delete(path);
    }

    [Fact]
    public void NeitherSessionConvertsToTheOther() {
        typeof(ISqlSession).IsAssignableFrom(typeof(ISqlOwnStoreSession)).Should().BeFalse();
        typeof(ISqlOwnStoreSession).IsAssignableFrom(typeof(ISqlSession)).Should().BeFalse();
        typeof(ISqlDatabase).IsAssignableFrom(typeof(ISqlOwnStoreDatabase)).Should().BeFalse();
        typeof(ISqlOwnStoreDatabase).IsAssignableFrom(typeof(ISqlDatabase)).Should().BeFalse();
        typeof(ISqlStatementSession).IsAssignableFrom(typeof(ISqlSession)).Should().BeTrue();
        typeof(ISqlStatementSession).IsAssignableFrom(typeof(ISqlOwnStoreSession)).Should().BeTrue();
    }

    [Fact]
    public async Task OnOneDatabase_TheCatalogSessionIsTheSqlSession() {
        await using var provider = Services(keepCatalogApart: false);
        await using var scope = provider.CreateAsyncScope();

        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var catalog = scope.ServiceProvider.GetRequiredService<ISqlOwnStoreSession>();

        ((object)catalog).Should().BeSameAs(session);
        provider.GetRequiredService<ISqlOwnStoreDatabase>().GetDataSource()
            .Should().BeSameAs(provider.GetRequiredService<ISqlDatabase>().GetDataSource());
    }

    [Fact]
    public async Task OnOneDatabase_ACatalogStatementJoinsTheUnitOfWork() {
        await using var provider = Services(keepCatalogApart: false);
        await using (var scope = provider.CreateAsyncScope()) {
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var catalog = scope.ServiceProvider.GetRequiredService<ISqlOwnStoreSession>();
            await using var work = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await catalog.ExecuteAsync($"INSERT INTO marks (name) VALUES ({"rolled back"})", Ct);
            await work.RollbackAsync(Ct);
        }

        (await CountAsync(_data)).Should().Be(0);
    }

    [Fact]
    public async Task KeptApart_TheCatalogSessionRunsOnTheCatalogAndCommitsOnItsOwn() {
        await using var provider = Services(keepCatalogApart: true);
        await using (var scope = provider.CreateAsyncScope()) {
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var catalog = scope.ServiceProvider.GetRequiredService<ISqlOwnStoreSession>();
            ((object)catalog).Should().NotBeSameAs(session);

            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await using var work = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await session.ExecuteAsync($"INSERT INTO marks (name) VALUES ({"data"})", Ct);
            await catalog.ExecuteAsync($"INSERT INTO marks (name) VALUES ({"catalog"})", Ct);
            await work.RollbackAsync(Ct);
        }

        (await CountAsync(_data)).Should().Be(0, "the data statement belonged to the rolled-back unit of work");
        (await CountAsync(_catalog)).Should().Be(1, "the catalog session is not the unit of work");
    }

    [Fact]
    public async Task KeptApart_TheCatalogDatabaseOpensOneShotSessionsOnTheCatalog() {
        await using var provider = Services(keepCatalogApart: true);
        var catalog = provider.GetRequiredService<ISqlOwnStoreDatabase>();

        await using (var transaction = await catalog.BeginTransactionAsync(cancellationToken: Ct)) {
            await transaction.ExecuteAsync($"INSERT INTO marks (name) VALUES ({"one"})", Ct);
            await transaction.CommitAsync(Ct);
        }

        await using (var session = await catalog.OpenSessionAsync(Ct))
            (await session.QueryValueAsync<long>($"SELECT count(*) FROM marks", Ct)).Should().Be(1L);

        (await CountAsync(_data)).Should().Be(0);
    }

    [Fact]
    public async Task ASessionRefusesADatabaseThatChangedAfterItsFirstStatement() {
        var first = new SqliteDataSourceStub(Connection(_data));
        var second = new SqliteDataSourceStub(Connection(_catalog));
        var database = new SwitchingDatabase(first);
        var services = new ServiceCollection();
        services.AddSingleton(database);
        services.AddElarionSqlDatabase<SwitchingDatabaseHandle>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        await session.ExecuteAsync($"INSERT INTO marks (name) VALUES ({"first"})", Ct);

        database.Current = second;
        var act = async () => await session.ExecuteAsync($"INSERT INTO marks (name) VALUES ({"second"})", Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed after its first statement*");
        (await CountAsync(_catalog)).Should().Be(0);
    }

    private ServiceProvider Services(bool keepCatalogApart) {
        var services = new ServiceCollection();
        services.AddElarionSqlite(Connection(_data));
        if (keepCatalogApart) {
            var catalog = new SqliteDataSourceStub(Connection(_catalog));
            services.AddElarionSqlOwnStoreDatabase(_ => catalog);
        }

        return services.BuildServiceProvider();
    }

    private static string TempFile(string kind) {
        var path = Path.Combine(Path.GetTempPath(), $"elarion_catalog_{kind}_{Guid.CreateVersion7():N}.db");
        using var connection = new SqliteConnection(Connection(path));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE marks (name TEXT NOT NULL)";
        command.ExecuteNonQuery();
        return path;
    }

    private static string Connection(string path) {
        return new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
    }

    private static async Task<long> CountAsync(string path) {
        await using var connection = new SqliteConnection(Connection(path));
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM marks";
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed class SqliteDataSourceStub(string connectionString) : DbDataSource {
        public override string ConnectionString => connectionString;

        protected override DbConnection CreateDbConnection() {
            return new SqliteConnection(connectionString);
        }
    }

    private sealed class SwitchingDatabase(DbDataSource current) {
        public DbDataSource Current { get; set; } = current;
    }

    private sealed class SwitchingDatabaseHandle(SwitchingDatabase database) : ISqlDatabase {
        public DbDataSource GetDataSource() {
            return database.Current;
        }
    }
}
