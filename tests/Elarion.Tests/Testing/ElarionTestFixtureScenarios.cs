using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Migrations;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Testing.Sql;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>
/// The SQL test fixture (ADR-0154, spec 0027) on every provider: the database is leased and migrated, a test scope
/// rolls back what its handlers committed, a reset empties the tables and writes the required data again, a test scope
/// after a committing test starts from a reset, the pool hands a database back clean, a host on another database is
/// refused, the statement log reports a statement run many times on one session, and a test scope sends a caller's call
/// through the way in and a handler that is no operation as the application.
/// </summary>
public abstract class ElarionTestFixtureScenarios {
    protected static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>The server the provider's test databases come from.</summary>
    protected abstract TestDatabaseServer Server { get; }

    /// <summary>
    /// The plan's one versioned step: <c>statuses</c> (code, label), <c>orders</c> (an identity id, a status that
    /// references <c>statuses</c>) and <c>notes</c> (an identity id, a note).
    /// </summary>
    protected abstract string CreateTablesSql { get; }

    /// <summary>Registers the provider over a connection string that is not the test database's.</summary>
    protected abstract void AddProvider(IServiceCollection services);

    /// <summary>A connection to <paramref name="connectionString"/>, not open.</summary>
    protected abstract DbConnection CreateConnection(string connectionString);

    [Fact]
    public async Task Initialize_MigratesTheDatabase_AndWritesTheRequiredData() {
        await using var host = await StartAsync();

        (await CountAsync(host, "SELECT count(*) FROM statuses")).Should().Be(1);
        (await CountAsync(host, "SELECT count(*) FROM orders")).Should().Be(0);
        host.Database.ConnectionString.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ATestScope_RollsBackWhatItsHandlersCommitted() {
        await using var host = await StartAsync();

        await using (var scope = await host.BeginScopeAsync(cancellationToken: TestToken)) {
            // A handler's unit of work, nested in the scope's transaction: its commit releases a savepoint.
            var unitOfWork = scope.GetRequiredService<IUnitOfWork>();
            await using (var handler = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, TestToken)) {
                await scope.GetRequiredService<ISqlSession>().ExecuteAsync($"INSERT INTO orders (status) VALUES ('open')", TestToken);
                await handler.CommitAsync(TestToken);
            }

            (await scope.GetRequiredService<ISqlSession>().QueryValueAsync<long>($"SELECT count(*) FROM orders", TestToken))
                .Should().Be(1, "the scope sees its own writes");
        }

        (await CountAsync(host, "SELECT count(*) FROM orders")).Should().Be(0);
    }

    // Spec 0088, FR-023: the test scope sends a caller's call through the way in and the application's send through the
    // handler. CountOrders has both registrations, and its way in answers what its handler does not, so the answer says
    // which one was sent.
    [Fact]
    public async Task Spec0088_FR023_ATestScope_SendsThroughTheWayIn_AndAsTheApplicationThroughTheHandler() {
        await using var host = await StartAsync();
        await using var scope = await host.BeginScopeAsync(cancellationToken: TestToken);

        var asACaller = await scope.SendAsync<CountOrders, long>(new CountOrders(), TestToken);
        var asTheApplication = await scope.SendAsApplicationAsync<CountOrders, long>(new CountOrders(), TestToken);

        asACaller.Value.Should().Be(WayInAnswer, "SendAsync sends through the way in");
        asTheApplication.Value.Should().Be(0, "SendAsApplicationAsync sends through the handler");
    }

    // Spec 0086, FR-038, as spec 0088 keeps it: a handler that is no operation has no way in, so the test scope cannot
    // send it as a caller; it sends it as the application, as the job worker or an event's delivery would.
    [Fact]
    public async Task Spec0088_FR023_ATestScope_SendsAHandlerThatIsNoOperation_OnlyAsTheApplication() {
        await using var host = await StartAsync();
        await using var scope = await host.BeginScopeAsync(cancellationToken: TestToken);

        var asACaller = async () => await scope.SendAsync<CountNotes, long>(new CountNotes(), TestToken);
        var asTheApplication = await scope.SendAsApplicationAsync<CountNotes, long>(new CountNotes(), TestToken);

        (await asACaller.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(nameof(CountNotes)).And.Contain("[Operation]").And.Contain("SendAsApplicationAsync");
        asTheApplication.Value.Should().Be(0);
    }

    // The way in and the handler of CloseOrders answer different errors, so the answer says which one was sent.
    [Fact]
    public async Task ATestScope_SendsAPlainCommand_WithoutTypeArguments() {
        await using var host = await StartAsync();
        await using var scope = await host.BeginScopeAsync(cancellationToken: TestToken);

        Result asACaller = await scope.SendAsync(new CloseOrders(), TestToken);
        Result asTheApplication = await scope.SendAsApplicationAsync(new CloseOrders(), TestToken);

        asACaller.Error.Message.Should().Be("the way in", "SendAsync sends through the way in");
        asTheApplication.Error.Message.Should().Be("the handler", "SendAsApplicationAsync sends through the handler");
    }

    [Fact]
    public async Task Reset_EmptiesTheTables_WritesTheRequiredDataAgain_AndKeepsWhatItIsTold() {
        await using var host = await StartAsync();
        await host.RunInScopeAsync(async (services, ct) => {
            var session = services.GetRequiredService<ISqlSession>();
            await session.ExecuteAsync($"INSERT INTO orders (status) VALUES ('open')", ct);
            await session.ExecuteAsync($"INSERT INTO orders (status) VALUES ('open')", ct);
            await session.ExecuteAsync($"INSERT INTO notes (note) VALUES ('kept')", ct);
            await session.ExecuteAsync($"UPDATE statuses SET label = 'changed'", ct);
        }, cancellationToken: TestToken);
        var histories = await CountAsync(host, "SELECT count(*) FROM elarion_schema_history");

        await host.ResetAsync(TestToken);

        (await CountAsync(host, "SELECT count(*) FROM orders")).Should().Be(0);
        (await CountAsync(host, "SELECT count(*) FROM statuses WHERE label = 'Open'")).Should().Be(1, "the required data was written again");
        (await CountAsync(host, "SELECT count(*) FROM notes")).Should().Be(1, "the fixture keeps the notes");
        (await CountAsync(host, "SELECT count(*) FROM elarion_schema_history")).Should().BeGreaterThanOrEqualTo(histories,
            "the history is kept, so the database stays migrated");
        await host.RunInScopeAsync(async (services, ct) =>
            await services.GetRequiredService<ISqlSession>().ExecuteAsync($"INSERT INTO orders (status) VALUES ('open')", ct),
            cancellationToken: TestToken);
        (await CountAsync(host, "SELECT max(id) FROM orders")).Should().Be(1, "the identity restarted");
    }

    [Fact]
    public async Task AKeptTableThatReferencesAnEmptiedOne_FailsTheReset_AndKeepsItsRows() {
        await using var host = await StartAsync(kept: "orders");
        await host.RunInScopeAsync(async (services, ct) =>
            await services.GetRequiredService<ISqlSession>().ExecuteAsync($"INSERT INTO orders (status) VALUES ('open')", ct),
            cancellationToken: TestToken);

        var reset = async () => await host.ResetAsync(TestToken);

        await reset.Should().ThrowAsync<DbException>("the kept orders reference the statuses the reset empties");
        (await CountAsync(host, "SELECT count(*) FROM orders")).Should().Be(1);
        (await CountAsync(host, "SELECT count(*) FROM statuses")).Should().Be(1);
    }

    [Fact]
    public async Task ATestScopeAfterACommittingTest_StartsFromAReset() {
        await using var host = await StartAsync();
        await host.RunInScopeAsync(async (services, ct) =>
            await services.GetRequiredService<ISqlSession>().ExecuteAsync($"INSERT INTO orders (status) VALUES ('open')", ct),
            cancellationToken: TestToken);
        await host.SeedAsync(TestToken);
        (await CountAsync(host, "SELECT count(*) FROM orders")).Should().Be(2, "the seed data adds an order");

        await using var scope = await host.BeginScopeAsync(cancellationToken: TestToken);

        (await scope.GetRequiredService<ISqlSession>().QueryValueAsync<long>($"SELECT count(*) FROM orders", TestToken))
            .Should().Be(0);
    }

    [Fact]
    public async Task ADatabaseFromThePool_ComesBackMigratedAndClean() {
        var pool = "pool-" + Guid.CreateVersion7().ToString("N");
        string name;
        await using (var first = await StartAsync(pool)) {
            name = first.Database.Name;
            await first.RunInScopeAsync(async (services, ct) =>
                await services.GetRequiredService<ISqlSession>().ExecuteAsync($"INSERT INTO orders (status) VALUES ('open')", ct),
                cancellationToken: TestToken);
        }

        await using var second = await StartAsync(pool);
        await using var other = await StartAsync();

        second.Database.Name.Should().Be(name, "the pool hands the database back");
        other.Database.Name.Should().NotBe(name, "another pool has databases of its own");
        (await CountAsync(second, "SELECT count(*) FROM orders")).Should().Be(0);
        (await CountAsync(second, "SELECT count(*) FROM statuses")).Should().Be(1);
    }

    [Fact]
    public async Task AHostOnAnotherDatabase_IsRefused_AndItsDatabaseIsNotReused() {
        var pool = "pool-" + Guid.CreateVersion7().ToString("N");
        var wrong = new Host(this, pool, redirect: false);

        InvalidOperationException? refused = null;
        try {
            await wrong.InitializeAsync();
        }
        catch (InvalidOperationException exception) {
            refused = exception;
        }

        // Without a database server the fixture starts no host and refuses nothing: there is nothing to test.
        Assert.SkipWhen(wrong.UnavailableReason is not null, wrong.UnavailableReason ?? "");
        refused.Should().NotBeNull("a host that is connected to another database is refused");
        refused!.Message.Should().Contain("not to the test database");
        wrong.Stopped.Should().BeTrue("a failed start stops the host");
        await using var next = await StartAsync(pool);
        next.Database.Name.Should().NotBe(wrong.LeasedName, "a database a failed start may have half-migrated is dropped");
    }

    [Fact]
    public async Task TheStatementLog_ReportsTheSameStatementRunManyTimesOnOneSession() {
        await using var host = await StartAsync();
        await using var elsewhere = await Server.LeaseAsync("pool-" + Guid.CreateVersion7().ToString("N"), TestToken);

        await using (var scope = await host.BeginScopeAsync(cancellationToken: TestToken)) {
            var session = scope.GetRequiredService<ISqlSession>();
            foreach (var code in new[] { "open", "open", "open", "open", "open", "open" })
                await session.QueryValueOrDefaultAsync<string>($"SELECT label FROM statuses WHERE code = {code}", TestToken);
            await session.QueryValueAsync<long>($"SELECT count(*) FROM orders", TestToken);
        }

        // The same statement on a connection to another database is not the fixture's.
        await using (var connection = CreateConnection(elsewhere.Database.ConnectionString)) {
            await connection.OpenAsync(TestToken);
            var session = connection.AsSqlSession();
            for (var i = 0; i < 6; i++) await session.QueryValueAsync<int>($"SELECT {i}", TestToken);
        }

        var repeated = host.Statements.Repeated();
        repeated.Should().ContainSingle();
        repeated[0].CommandText.Should().Contain("FROM statuses");
        repeated[0].Count.Should().Be(6);
        host.Statements.Repeated(atLeast: 7).Should().BeEmpty();
    }

    private protected async Task<Host> StartAsync(string? pool = null, string kept = "notes") {
        var host = new Host(this, pool ?? "pool-" + Guid.CreateVersion7().ToString("N"), redirect: true, kept);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    private protected async Task<long> CountAsync(Host host, string sql) {
        await using var connection = CreateConnection(host.Database.ConnectionString);
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(TestToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A host built by hand: the provider, the plan, a required data and a seed, redirected to the test database.</summary>
    private protected sealed class Host(ElarionTestFixtureScenarios scenarios, string pool, bool redirect, string kept = "notes")
        : ElarionTestFixture(scenarios.Server) {
        private ServiceProvider? _provider;

        public bool Stopped { get; private set; }

        public string? LeasedName { get; private set; }

        protected override string DatabasePool => pool;

        protected override TestDatabaseResetOptions ResetOptions { get; } = new() {
            KeptTables = [new SchemaObjectName(null, kept)]
        };

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
            CancellationToken cancellationToken) {
            LeasedName = database.Name;
            var services = new ServiceCollection();
            services.AddLogging();
            scenarios.AddProvider(services);
            services.AddElarionMigrations(options => {
                options.ApplyOnStartup = false;
                options.AddCodeMigrations(new DelegateCodeMigration("1", "create the tables",
                    (context, ct) => context.ExecuteSqlAsync(scenarios.CreateTablesSql, ct)));
            });
            services.AddRequiredData<OrderStatuses>();
            services.AddSeedData<DemoOrders>();
            // An operation, registered as its handler and as its way in, and a handler that is no operation, which has
            // no way in.
            services.AddElarionHandlerSender();
            services.AddScoped<IHandler<CountOrders, Result<long>>>(static provider =>
                new CountOrdersHandler(provider.GetRequiredService<ISqlSession>()));
            services.AddScoped<IOperation<CountOrders, Result<long>>, CountOrdersWayIn>();
            services.AddScoped<IHandler<CountNotes, Result<long>>>(static provider =>
                new CountNotesHandler(provider.GetRequiredService<ISqlSession>()));
            services.AddScoped<IHandler<CloseOrders, Result<Unit>>, CloseOrdersHandler>();
            services.AddScoped<IOperation<CloseOrders, Result<Unit>>, CloseOrdersWayIn>();
            if (redirect) database.Redirect(services);
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            Stopped = true;
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }

    private const long WayInAnswer = -1;

    private sealed record CountOrders : IQuery;

    private sealed class CountOrdersHandler(ISqlSession session) : IHandler<CountOrders, Result<long>> {
        public async ValueTask<Result<long>> HandleAsync(CountOrders request, CancellationToken ct) {
            return await session.QueryValueAsync<long>($"SELECT count(*) FROM orders", ct);
        }
    }

    private sealed class CountOrdersWayIn : IOperation<CountOrders, Result<long>> {
        public ValueTask<Result<long>> HandleAsync(CountOrders request, CancellationToken ct) {
            return ValueTask.FromResult<Result<long>>(WayInAnswer);
        }
    }

    private sealed record CountNotes : IQuery;

    private sealed class CountNotesHandler(ISqlSession session) : IHandler<CountNotes, Result<long>> {
        public async ValueTask<Result<long>> HandleAsync(CountNotes request, CancellationToken ct) {
            return await session.QueryValueAsync<long>($"SELECT count(*) FROM orders", ct);
        }
    }

    private sealed record CloseOrders : ICommand;

    private sealed class CloseOrdersHandler : IHandler<CloseOrders> {
        public ValueTask<Result> HandleAsync(CloseOrders request, CancellationToken ct) {
            return ValueTask.FromResult<Result>(AppError.Conflict("the handler"));
        }
    }

    private sealed class CloseOrdersWayIn : IOperation<CloseOrders, Result<Unit>> {
        public ValueTask<Result<Unit>> HandleAsync(CloseOrders request, CancellationToken ct) {
            return ValueTask.FromResult<Result<Unit>>(AppError.Conflict("the way in"));
        }
    }

    private sealed class OrderStatuses : IRequiredData {
        public string Revision => "1";

        public string Description => "the order statuses";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return context.ExecuteSqlAsync(
                "INSERT INTO statuses (code, label) VALUES ('open', 'Open') ON CONFLICT (code) DO UPDATE SET label = excluded.label",
                cancellationToken);
        }
    }

    private sealed class DemoOrders : ISeedData {
        public string Description => "a demo order";

        public async Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
            await services.GetRequiredService<ISqlSession>().ExecuteAsync($"INSERT INTO orders (status) VALUES ('open')", cancellationToken);
        }
    }
}
