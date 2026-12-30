using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Idempotency;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Registration tests for the PostgreSQL data-source provider — deterministic, no container needed (building
/// an <see cref="NpgsqlDataSource"/> does not open a connection). They prove the central data source is shared:
/// the same <see cref="NpgsqlDataSource"/> instance backs the <see cref="ISqlDatabase"/> the
/// session opens from, so migrations (which resolve <see cref="NpgsqlDataSource"/>) and the access tier use one
/// source — EF Core's <c>DbContext</c> analogue.
/// </summary>
public sealed class SqlPostgreSqlServiceCollectionExtensionsTests {
    private const string ConnectionString = "Host=localhost;Database=test;Username=test;Password=test";

    [Fact]
    public void AddElarionPostgreSql_SharesOneCoreSourceBetweenProviderAndDi() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(ConnectionString);

        using var provider = services.BuildServiceProvider();

        // The one core source migrations resolve, and the source the SQL provider hands out, are the same object.
        var core = provider.GetRequiredService<NpgsqlDataSource>();
        provider.GetRequiredService<ISqlDatabase>().GetDataSource().Should().BeSameAs(core);
    }

    [Theory]
    [InlineData("", 64)]
    [InlineData(";Max Auto Prepare=0", 0)]
    [InlineData(";maxautoprepare=10", 10)]
    public void AddElarionPostgreSql_PreparesHotStatementsOnTheServer_UnlessTheConnectionStringSays(
        string setting, int expected) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(ConnectionString + setting);

        using var provider = services.BuildServiceProvider();

        var source = provider.GetRequiredService<NpgsqlDataSource>();
        new NpgsqlConnectionStringBuilder(source.ConnectionString).MaxAutoPrepare.Should().Be(expected);
    }

    [Fact]
    public async Task AddElarionPostgreSql_RegistersAResolvableSession() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(ConnectionString);

        await using var provider = services.BuildServiceProvider();
        // The session is IAsyncDisposable (it owns a connection), so its scope must dispose asynchronously —
        // ASP.NET Core's per-request scope does this automatically.
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<ISqlSession>().Should().NotBeNull();
    }

    // Without it a statement batch would still answer, one round trip per statement (ADR-0263).
    [Fact]
    public async Task AddElarionPostgreSql_GivesEverySessionTheBatchDriver() {
        var services = new ServiceCollection();
        services.AddElarionPostgreSql(ConnectionString);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        provider.GetRequiredService<ISqlDatabase>().BatchDriver.Should().BeSameAs(PostgreSqlBatchDriver.Instance);
        provider.GetRequiredService<ISqlOwnStoreDatabase>().BatchDriver.Should().BeSameAs(PostgreSqlBatchDriver.Instance);
        scope.ServiceProvider.GetRequiredService<ISqlSession>().BatchDriver
            .Should().BeSameAs(PostgreSqlBatchDriver.Instance);
    }

    [Fact]
    public void AddElarionPostgreSql_InstanceOverload_WrapsTheGivenSource() {
        var dataSource = NpgsqlDataSource.Create(ConnectionString);
        var services = new ServiceCollection();
        services.AddElarionPostgreSql(dataSource);

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<NpgsqlDataSource>().Should().BeSameAs(dataSource);
        provider.GetRequiredService<ISqlDatabase>().GetDataSource().Should().BeSameAs(dataSource);
    }

    [Fact]
    public async Task AddElarionPostgreSql_InstanceOverload_LeavesTheSourceToTheCallerWhoBuiltIt() {
        // Nothing listens on port 1, so an open fails at once: with a refused connection while the source lives, and
        // with ObjectDisposedException once it is disposed. That tells the two apart without a server.
        var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=test;Username=test;Password=test;Timeout=2");
        var services = new ServiceCollection();
        services.AddElarionPostgreSql(dataSource);

        await using (var provider = services.BuildServiceProvider()) {
            provider.GetRequiredService<System.Data.Common.DbDataSource>().Should().BeSameAs(dataSource);
            provider.GetRequiredService<ISqlDatabase>().GetDataSource().Should().BeSameAs(dataSource);
            await using var scope = provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ISqlSession>().Should().NotBeNull();
        }

        // The container is gone and the source is still alive: a source shared by several hosts outlives each of them.
        var open = async () => await (await dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken)).DisposeAsync();
        (await open.Should().ThrowAsync<Exception>()).Which.Should().NotBeOfType<ObjectDisposedException>();

        await dataSource.DisposeAsync();
        await open.Should().ThrowAsync<ObjectDisposedException>("a disposed source refuses a connection, which is what the check above relies on");
    }

    [Fact]
    public async Task AddElarionPostgreSql_TheSessionIsTheUnitOfWorkAndTheEnlistment() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(ConnectionString);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Should().BeSameAs(session);
        scope.ServiceProvider.GetRequiredService<ISqlSessionEnlistment>().Should().BeSameAs(session);
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SupportsRollback.Should().BeTrue();
    }

    [Fact]
    public async Task AddElarionPostgreSql_ReplacesTheInMemoryUnitOfWork_InEitherOrder() {
        var before = new ServiceCollection();
        before.AddLogging();
        before.AddElarionIdempotency();
        before.AddElarionPostgreSql(ConnectionString);
        var after = new ServiceCollection();
        after.AddLogging();
        after.AddElarionPostgreSql(ConnectionString);
        after.AddElarionIdempotency();

        foreach (var services in new[] { before, after }) {
            services.Count(d => d.ServiceType == typeof(IUnitOfWork)).Should().Be(1);
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .Should().BeSameAs(scope.ServiceProvider.GetRequiredService<ISqlSession>());
        }
    }
}
