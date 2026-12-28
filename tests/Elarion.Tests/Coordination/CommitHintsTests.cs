using System.Transactions;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Coordination;

/// <summary>
/// A hint that goes with a commit (<see cref="ICommitHints"/>, ADR-0300, point 3), on every kind of host: the node that commits has heard
/// it once the unit of work has ended, the others hear it, and a rollback takes it back.
/// </summary>
public abstract class CommitHintsTests : IAsyncLifetime {
    private ServiceProvider _node = null!;
    private INodeHints _other = null!;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected IServiceProvider Node => _node;

    /// <summary>The node that commits, and the hints of one that only hears, which may be the same.</summary>
    private protected abstract Task<(ServiceProvider Node, INodeHints Other)> StartAsync();

    protected virtual ValueTask StopAsync() {
        return ValueTask.CompletedTask;
    }

    public async ValueTask InitializeAsync() {
        (_node, _other) = await StartAsync();
    }

    public async ValueTask DisposeAsync() {
        if (_node is not null) await _node.DisposeAsync();
        await StopAsync();
    }

    [Fact]
    public async Task AHint_IsHeardOnceTheUnitOfWorkHasCommitted_AndNotBefore() {
        await using var log = await LogAsync();
        await using var scope = _node.CreateAsyncScope();
        var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();
        await using (var unit = await BeginAsync(scope)) {
            await WriteAsync(scope);
            await hints.SendAsync("one", "a", Ct);
            hints.SendAfterCommit("one", "b");
            await SettleAsync();
            log.Here.Heard.Should().BeEmpty();
            await unit.CommitAsync(Ct);
            log.Here.Heard.Should().Contain("a");
        }

        await log.HasAsync("a", "b");
    }

    [Fact]
    public async Task ARollback_TakesItBack() {
        await using var log = await LogAsync();
        await using (var scope = _node.CreateAsyncScope()) {
            var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();
            await using (var unit = await BeginAsync(scope)) {
                await hints.SendAsync("one", "rolled back", Ct);
                hints.SendAfterCommit("one", "rolled back too");
                await unit.RollbackAsync(Ct);
            }

            await using (await BeginAsync(scope)) await hints.SendAsync("one", "disposed", Ct);
            // The same scope goes on, and nothing of before is left.
            await using (var unit = await BeginAsync(scope)) {
                await hints.SendAsync("one", "a", Ct);
                await unit.CommitAsync(Ct);
            }
        }

        await using (var scope = _node.CreateAsyncScope()) {
            await BeginAsync(scope);
            await scope.ServiceProvider.GetRequiredService<ICommitHints>().SendAsync("one", "the scope ended", Ct);
        }

        await log.HasAsync("a");
    }

    // FR-002: a command within another one.
    [Fact]
    public async Task ANestedUnitOfWork_SendsNothingByItself_AndItsRollbackTakesBackItsOwnAlone() {
        await using var log = await LogAsync();
        await using var scope = _node.CreateAsyncScope();
        await using var outer = await BeginAsync(scope);
        // The first nested one begins before anybody asked for the hints.
        await using (await BeginAsync(scope))
            await scope.ServiceProvider.GetRequiredService<ICommitHints>().SendAsync("one", "taken back", Ct);
        var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();
        await hints.SendAsync("one", "a", Ct);
        await using (var inner = await BeginAsync(scope)) {
            await hints.SendAsync("one", "b", Ct);
            await inner.CommitAsync(Ct);
        }

        await using (await BeginAsync(scope)) {
            await hints.SendAsync("one", "taken back too", Ct);
            hints.SendAfterCommit("one", "and this");
        }

        await outer.CreateSavepointAsync("mine", Ct);
        await hints.SendAsync("one", "after the savepoint", Ct);
        await outer.RollbackToSavepointAsync("mine", Ct);
        await SettleAsync();
        log.Here.Heard.Should().BeEmpty();
        await outer.CommitAsync(Ct);

        await log.HasAsync("a", "b");
    }

    [Fact]
    public async Task WithoutAUnitOfWork_ItIsSentNow_AndHeardWhenTheCallReturns() {
        await using var log = await LogAsync();
        await using var scope = _node.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<ICommitHints>().SendAsync("one", "a", Ct);

        log.Here.Heard.Should().Equal("a");
        await log.HasAsync("a");
    }

    // FR-002: a job that commits after each row.
    [Fact]
    public async Task WorkBeforeEachCommit_RunsInEveryTransactionOfTheScope_UntilItIsDisposed() {
        await using var log = await LogAsync();
        await using var scope = _node.CreateAsyncScope();
        var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();
        var commits = 0;
        using (hints.BeforeEachCommit(ct => hints.SendAsync("one", "commit " + ++commits, ct))) {
            for (var i = 0; i < 3; i++) {
                await using var unit = await BeginAsync(scope);
                await WriteAsync(scope);
                if (i != 1) await unit.CommitAsync(Ct);
            }
        }

        await using (var unit = await BeginAsync(scope)) await unit.CommitAsync(Ct);

        await log.HasAsync("commit 1", "commit 2");
    }

    [Fact]
    public async Task ACommitThatFails_SendsNothing() {
        await using var log = await LogAsync();
        await using var scope = _node.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        await using (var unit = await BeginAsync(scope)) {
            // The database looks at the reference when the transaction commits.
            await session.ExecuteAsync($"INSERT INTO children (id, parent_id) VALUES ({Guid.NewGuid().ToString()}, {"nobody"})", Ct);
            await scope.ServiceProvider.GetRequiredService<ICommitHints>().SendAsync("one", "refused", Ct);
            await FluentActions.Awaiting(() => unit.CommitAsync(Ct).AsTask()).Should().ThrowAsync<Exception>();
        }

        await log.HasAsync();
    }

    protected static async ValueTask<IUnitOfWorkScope> BeginAsync(AsyncServiceScope scope) {
        return await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
    }

    protected static Task WriteAsync(AsyncServiceScope scope) {
        return scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .ExecuteAsync($"INSERT INTO parents (id) VALUES ({Guid.NewGuid().ToString()})", Ct);
    }

    // Longer than a hint takes that was sent too early.
    private static Task SettleAsync() {
        return Task.Delay(100, Ct);
    }

    internal async Task<Logs> LogAsync() {
        var logs = new Logs(_node.GetRequiredService<INodeHints>(), _other);
        await Wait.UntilAsync(() => logs.Here.Listenings > 0 && logs.There.Listenings > 0);
        return logs;
    }

    internal static async Task PrepareAsync(IServiceProvider node) {
        await using var scope = node.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        await session.ExecuteAsync($"CREATE TABLE parents (id varchar(40) PRIMARY KEY)", Ct);
        await session.ExecuteAsync(
            $"CREATE TABLE children (id varchar(40) PRIMARY KEY, parent_id varchar(40) REFERENCES parents (id) DEFERRABLE INITIALLY DEFERRED)", Ct);
    }

    internal sealed class Logs : IAsyncDisposable {
        private readonly INodeHints _hintsHere;
        private readonly INodeHints _hintsThere;
        private readonly IAsyncDisposable _here;
        private readonly IAsyncDisposable _there;

        public Logs(INodeHints here, INodeHints there) {
            (_hintsHere, _hintsThere) = (here, there);
            _here = here.Listen("one", Here);
            _there = there.Listen("one", There);
        }

        public HintLog Here { get; } = new();

        public HintLog There { get; } = new();

        /// <summary>Both nodes heard these and, once everything that is out has arrived, nothing else.</summary>
        public async Task HasAsync(params string[] texts) {
            // What only follows a commit may still be on its way out.
            await _hintsHere.SendAsync("one", "end");
            await Wait.UntilAsync(() => Here.Heard.Contains("end") && There.Heard.Contains("end"),
                describe: () => string.Join(", ", There.Heard));
            Here.Heard.Where(static text => text != "end").Should().BeEquivalentTo(texts);
            There.Heard.Where(static text => text != "end").Should().BeEquivalentTo(texts);
            (await _hintsThere.CatchUpAsync(Ct)).Should().BeTrue();
        }

        public async ValueTask DisposeAsync() {
            await _here.DisposeAsync();
            await _there.DisposeAsync();
        }
    }
}

/// <summary>A scope without a SQL session (<c>DirectCommitHints</c>): only a <see cref="TransactionScope"/> can hold a hint back.</summary>
public sealed class CommitHintsWithoutASessionTests : IAsyncDisposable {
    private readonly ServiceProvider _node = new ServiceCollection().AddLogging().AddElarionNodeHints().BuildServiceProvider();
    private readonly HintLog _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() {
        return _node.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InATransactionScope_AHintIsSentWhenTheScopeCompletes(bool completes) {
        await using var _ = _node.GetRequiredService<INodeHints>().Listen("one", _log);
        await using var scope = _node.CreateAsyncScope();
        var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();
        using (var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) {
            await hints.SendAsync("one", "a", Ct);
            hints.SendAfterCommit("one", "b");
            _log.Heard.Should().BeEmpty();
            if (completes) transaction.Complete();
        }

        _log.Heard.Should().Equal(completes ? ["a", "b"] : []);
    }

    [Fact]
    public async Task InATransactionScope_ATextNoChannelCarries_IsRefusedAtOnce_AndNotAfterTheCommit() {
        await using var scope = _node.CreateAsyncScope();
        var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();
        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        await hints.Awaiting(static hints => hints.SendAsync("one", "", Ct).AsTask()).Should().ThrowAsync<ArgumentException>();
        hints.Invoking(static hints => hints.SendAfterCommit("one", "")).Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task WithoutATransaction_AHintIsSentAtOnce() {
        await using var _ = _node.GetRequiredService<INodeHints>().Listen("one", _log);
        await using var scope = _node.CreateAsyncScope();
        var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();

        await hints.SendAsync("one", "a", Ct);
        hints.SendAfterCommit("one", "b");

        _log.Heard.Should().Equal("a", "b");
    }
}

/// <summary>One node, without a database server: the hint is a call when the commit has ended.</summary>
public sealed class SqliteCommitHintsTests : CommitHintsTests {
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"elarion-hints-{Guid.NewGuid():N}.db");

    private protected override async Task<(ServiceProvider Node, INodeHints Other)> StartAsync() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite($"Data Source={_file};Foreign Keys=True");
        services.AddElarionNodeHints();
        var node = services.BuildServiceProvider();
        await PrepareAsync(node);
        return (node, node.GetRequiredService<INodeHints>());
    }

    protected override ValueTask StopAsync() {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_file);
        return ValueTask.CompletedTask;
    }
}

/// <summary>The hosts on PostgreSQL, and what only a transaction there shows.</summary>
public abstract class PostgreSqlCommitHintsTests(PostgreSqlMigrationsFixture fixture) : CommitHintsTests {
    private readonly List<ServiceProvider> _others = [];

    protected string Database { get; private set; } = "";

    protected override async ValueTask StopAsync() {
        foreach (var other in _others) await other.DisposeAsync();
    }

    private protected async Task<(ServiceProvider Node, INodeHints Other)> NodesAsync(Action<IServiceCollection> configure,
        bool isOneNode = false) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        Database = await fixture.CreateDatabaseAsync(Ct);
        var node = Create();
        await PrepareAsync(node);
        if (isOneNode) return (node, node.GetRequiredService<INodeHints>());

        var other = Create();
        _others.Add(other);
        return (node, other.GetRequiredService<INodeHints>());

        ServiceProvider Create() {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionPostgreSql(Database);
            configure(services);
            return services.BuildServiceProvider();
        }
    }

    // FR-018.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InATransactionScope_ItIsSentWhenTheScopeCompletes(bool completes) {
        await using var log = await LogAsync();
        await using var scope = Node.CreateAsyncScope();
        using (var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) {
            await WriteAsync(scope);
            var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();
            await hints.SendAsync("one", "a", Ct);
            hints.SendAfterCommit("one", "b");
            await Task.Delay(100, Ct);
            log.Here.Heard.Should().BeEmpty();
            log.There.Heard.Should().BeEmpty();
            if (completes) transaction.Complete();
        }

        await log.HasAsync(completes ? ["a", "b"] : []);
    }
}

/// <summary>Several nodes: the hint is part of the transaction.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSeveralNodesCommitHintsTests(PostgreSqlMigrationsFixture fixture)
    : PostgreSqlCommitHintsTests(fixture), IClassFixture<PostgreSqlMigrationsFixture> {
    private protected override Task<(ServiceProvider Node, INodeHints Other)> StartAsync() {
        return NodesAsync(static services => services.AddSeveralNodes());
    }

    [Fact]
    public async Task Spec0150_FR002_TheHintIsInTheTransaction_AndNotSentByAnotherConnection() {
        await using var log = await LogAsync();
        await using var scope = Node.CreateAsyncScope();
        var hints = (PostgreSqlHints)Node.GetRequiredService<INodeHints>();
        await using (var unit = await BeginAsync(scope)) {
            // More than one statement takes, and the same one twice.
            for (var i = 0; i < 120; i++)
                await scope.ServiceProvider.GetRequiredService<ICommitHints>().SendAsync("one", (i % 119).ToString(), Ct);
            await unit.CommitAsync(Ct);
        }

        hints.Statements.Should().Be(0);
        log.Here.Heard.Should().Equal(Enumerable.Range(0, 119).Select(static i => i.ToString()));
    }
}

/// <summary>One node on PostgreSQL, the default: the database hears nothing of it.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOneNodeCommitHintsTests(PostgreSqlMigrationsFixture fixture)
    : PostgreSqlCommitHintsTests(fixture), IClassFixture<PostgreSqlMigrationsFixture> {
    private protected override Task<(ServiceProvider Node, INodeHints Other)> StartAsync() {
        return NodesAsync(static _ => { }, true);
    }

    // FR-034, SC-003.
    [Fact]
    public async Task Spec0150_FR034_ACommitWithHints_SendsTheStatementsOfOneWithout_AndNothingListens() {
        await using var log = await LogAsync();
        await using var network = new CountingForwarder(Database);

        var (without, with) = (await BytesAsync(false), await BytesAsync(true));

        with.Should().Be(without);
        await using var connection = new NpgsqlConnection(Database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND query ~* 'listen|notify'",
            connection);
        (await command.ExecuteScalarAsync(Ct)).Should().Be(0L);

        async Task<long> BytesAsync(bool hint) {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionPostgreSql(network.ConnectionString);
            await using var node = services.BuildServiceProvider();
            // The first one opens the connection.
            for (var i = 0; i < 2; i++) {
                var before = network.Received;
                await using var scope = node.CreateAsyncScope();
                await using var unit = await BeginAsync(scope);
                await WriteAsync(scope);
                if (hint) await scope.ServiceProvider.GetRequiredService<ICommitHints>().SendAsync("one", "a", Ct);
                await unit.CommitAsync(Ct);
                if (i == 1) return network.Received - before;
            }

            return -1;
        }
    }
}

/// <summary>A channel outside the database (FR-021, FR-023): the hint follows the commit, and nothing goes through PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class OutsideChannelCommitHintsTests(PostgreSqlMigrationsFixture fixture)
    : PostgreSqlCommitHintsTests(fixture), IClassFixture<PostgreSqlMigrationsFixture> {
    private readonly OutsideChannel _channel = new();

    private protected override Task<(ServiceProvider Node, INodeHints Other)> StartAsync() {
        return NodesAsync(services => services.AddSingleton<INodeHints>(_ => _channel.AddNode()));
    }
}

/// <summary>
/// The commit of a transaction with a <c>NOTIFY</c> waits behind every other one on the server (ADR-0300, point 4). Here one waits for a
/// standby that is not there, and holds the lock meanwhile. The server is this test's own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class NotifyLockTests : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private string _skip = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(static () => new PostgreSqlBuilder("postgres:17-alpine").Build());
        }
        catch (Exception ex) {
            _skip = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    [Fact]
    public async Task Spec0150_FR033_ACommitThatIsHeldUpByAnotherOne_WaitsPastTheLockTimeoutOfItsTransaction() {
        Assert.SkipUnless(_container is not null, _skip);
        var server = _container!.GetConnectionString();
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(server) { Options = "-c synchronous_commit=local" }.ConnectionString);
        await admin.OpenAsync(Ct);
        await RunAsync(admin, "CREATE TABLE parents (id varchar(40) PRIMARY KEY)");
        // The container's server runs with synchronous_commit off.
        await using var holder = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(server) { Options = "-c synchronous_commit=on" }.ConnectionString);
        await holder.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(new NpgsqlConnectionStringBuilder(server) { Options = "-c synchronous_commit=local" }.ConnectionString);
        services.AddSeveralNodes();
        await using var node = services.BuildServiceProvider();
        await RunAsync(admin, "ALTER SYSTEM SET synchronous_standby_names = 'nobody'");
        await RunAsync(admin, "SELECT pg_reload_conf()");
        // The server's processes read the new setting one after the other: until all have, a commit still goes through.
        var holding = Task.CompletedTask;
        var held = 0;
        await Wait.UntilAsync(async () => {
            if (holding.IsCompleted) {
                await holding;
                await RunAsync(holder, $"BEGIN; INSERT INTO parents VALUES ('holder {++held}'); NOTIFY other");
                holding = RunAsync(holder, "COMMIT");
            }

            return await CountAsync(admin, "SELECT count(*) FROM pg_stat_activity WHERE wait_event = 'SyncRep'") == 1;
        });

        await using var scope = node.CreateAsyncScope();
        await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
            .BeginAsync(new UnitOfWorkOptions { LockTimeout = TimeSpan.FromMilliseconds(250) }, Ct);
        await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync($"INSERT INTO parents (id) VALUES ('mine')", Ct);
        await scope.ServiceProvider.GetRequiredService<ICommitHints>().SendAsync("one", "a", Ct);
        var committing = unit.CommitAsync(Ct).AsTask();
        await Task.Delay(1000, Ct);

        // Without the lock timeout off it has failed by now, with 55P03.
        committing.IsCompleted.Should().BeFalse();
        await RunAsync(admin, "ALTER SYSTEM RESET synchronous_standby_names");
        await RunAsync(admin, "SELECT pg_reload_conf()");
        await committing;
        await holding;
        (await CountAsync(admin, "SELECT count(*) FROM parents")).Should().Be(held + 1);
    }

    private static async Task RunAsync(NpgsqlConnection connection, string sql) {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, string sql) {
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
