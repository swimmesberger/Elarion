using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// Spec 0015's oracle: in one request scope, a handler on an EF Core context and a handler on the SQL session commit
/// and roll back together, whichever of them opens the transaction, because the session is the unit of work and the
/// context enlists in it (ADR-0142). The same scenarios run on PostgreSQL and on SQLite.
/// </summary>
public abstract class SqlSessionUnitOfWorkOracleTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Registers the database for the session (the provider's <c>AddElarion…</c>).</summary>
    protected abstract void AddDatabase(IServiceCollection services);

    /// <summary>
    /// Chooses the EF Core provider over the session's connection. The execution strategy goes through the provider's
    /// option: replacing the service instead makes EF Core cache one more internal service provider for the process,
    /// and it refuses more than twenty.
    /// </summary>
    protected abstract void UseProvider(
        DbContextOptionsBuilder options, DbConnection connection,
        Func<ExecutionStrategyDependencies, IExecutionStrategy>? executionStrategy = null);

    protected abstract void SkipIfUnavailable();

    private ServiceProvider BuildHost(TransactionEventCounter? counter = null, bool retrying = false) {
        var services = new ServiceCollection();
        services.AddLogging();
        AddDatabase(services);
        services.AddElarionDbContext<OracleContext>((options, connection) => {
            UseProvider(options, connection,
                retrying ? dependencies => new RetryingStrategy(dependencies) : null);
            if (counter is not null) options.AddInterceptors(counter);
        });
        services.AddElarionDbContext<OtherOracleContext>((options, connection) => UseProvider(options, connection));
        return services.BuildServiceProvider();
    }

    private static string NewId() {
        return Guid.CreateVersion7().ToString("N");
    }

    // A command handler as the generated pipeline wraps it: the transaction decorator over the handler's body.
    private static IHandler<Command, Result> Transactional(
        IServiceProvider services, Func<CancellationToken, Task<Result>> body) {
        return new TransactionDecorator<Command, Result>(
            new Handler(body),
            services.GetRequiredService<IUnitOfWork>(),
            services.GetServices<IUnitOfWorkFailureTranslator>(),
            services.GetServices<IConcurrencyFailureClassifier>());
    }

    private static Task<int> InsertOnSessionAsync(IServiceProvider services, string id, CancellationToken ct) {
        return services.GetRequiredService<ISqlSession>()
            .ExecuteAsync($"INSERT INTO oracle_rows (id, source) VALUES ({id}, 'session')", ct);
    }

    private async Task<long> CountAsync(ServiceProvider host, string table, params string[] ids) {
        await using var scope = host.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        long count = 0;
        foreach (var id in ids)
            count += table == "oracle_rows"
                ? await session.QueryValueAsync<long>($"SELECT count(*) FROM oracle_rows WHERE id = {id}", Ct)
                : await session.QueryValueAsync<long>($"SELECT count(*) FROM oracle_other_rows WHERE id = {id}", Ct);
        return count;
    }

    [Fact]
    public async Task AContextHandlerAndANestedSessionHandler_CommitTogether() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string contextId = NewId(), sessionId = NewId();

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var inner = Transactional(services, async ct => {
                await InsertOnSessionAsync(services, sessionId, ct);
                return Result.Success();
            });
            var outer = Transactional(services, async ct => {
                // The context's write is never saved by the handler: the session saves it before it commits.
                services.GetRequiredService<OracleContext>().Rows
                    .Add(new OracleRow { Id = contextId, Source = "context" });
                return await inner.HandleAsync(new Command(), ct);
            });

            (await outer.HandleAsync(new Command(), Ct)).IsSuccess.Should().BeTrue();
        }

        (await CountAsync(host, "oracle_rows", contextId, sessionId)).Should().Be(2);
    }

    [Fact]
    public async Task AFailingOuterHandler_RollsBackTheNestedSessionHandlersWrite() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string contextId = NewId(), sessionId = NewId();

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var inner = Transactional(services, async ct => {
                await InsertOnSessionAsync(services, sessionId, ct);
                return Result.Success();
            });
            var outer = Transactional(services, async ct => {
                var context = services.GetRequiredService<OracleContext>();
                context.Rows.Add(new OracleRow { Id = contextId, Source = "context" });
                await context.SaveChangesAsync(ct);
                await inner.HandleAsync(new Command(), ct);
                return Result.Failure(AppError.Validation("the outer handler fails after both wrote"));
            });

            (await outer.HandleAsync(new Command(), Ct)).IsSuccess.Should().BeFalse();
        }

        (await CountAsync(host, "oracle_rows", contextId, sessionId)).Should().Be(0);
    }

    [Fact]
    public async Task AFailingNestedContextHandler_RollsBackOnlyItsOwnWrite() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string sessionId = NewId(), contextId = NewId();

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var inner = Transactional(services, async ct => {
                var context = services.GetRequiredService<OracleContext>();
                context.Rows.Add(new OracleRow { Id = contextId, Source = "context" });
                await context.SaveChangesAsync(ct);
                return Result.Failure(AppError.Validation("the nested handler fails after it saved"));
            });
            var outer = Transactional(services, async ct => {
                await InsertOnSessionAsync(services, sessionId, ct);
                (await inner.HandleAsync(new Command(), ct)).IsSuccess.Should().BeFalse();
                return Result.Success();
            });

            (await outer.HandleAsync(new Command(), Ct)).IsSuccess.Should().BeTrue();
        }

        (await CountAsync(host, "oracle_rows", sessionId)).Should().Be(1);
        (await CountAsync(host, "oracle_rows", contextId)).Should().Be(0);
    }

    [Fact]
    public async Task AnExceptionInASessionHandler_RollsBackTheContextsWrite() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string contextId = NewId(), sessionId = NewId();

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var handler = Transactional(services, async ct => {
                var context = services.GetRequiredService<OracleContext>();
                context.Rows.Add(new OracleRow { Id = contextId, Source = "context" });
                await context.SaveChangesAsync(ct);
                await InsertOnSessionAsync(services, sessionId, ct);
                throw new InvalidOperationException("boom");
            });

            await FluentActions.Awaiting(async () => await handler.HandleAsync(new Command(), Ct))
                .Should().ThrowAsync<InvalidOperationException>();
        }

        (await CountAsync(host, "oracle_rows", contextId, sessionId)).Should().Be(0);
    }

    [Fact]
    public async Task TwoContextTypes_ShareTheSessionsTransaction() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string committed = NewId(), committedOther = NewId(), rolledBack = NewId(), rolledBackOther = NewId();

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var unitOfWork = services.GetRequiredService<IUnitOfWork>();
            var context = services.GetRequiredService<OracleContext>();
            var other = services.GetRequiredService<OtherOracleContext>();

            await using (var transaction = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                context.Rows.Add(new OracleRow { Id = committed, Source = "context" });
                other.Rows.Add(new OtherOracleRow { Id = committedOther });
                await transaction.CommitAsync(Ct);
            }

            await using (var transaction = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                context.Rows.Add(new OracleRow { Id = rolledBack, Source = "context" });
                other.Rows.Add(new OtherOracleRow { Id = rolledBackOther });
                await context.SaveChangesAsync(Ct);
                await other.SaveChangesAsync(Ct);
                await transaction.RollbackAsync(Ct);
            }

            context.Database.CurrentTransaction.Should().BeNull();
            other.Database.CurrentTransaction.Should().BeNull();
        }

        (await CountAsync(host, "oracle_rows", committed)).Should().Be(1);
        (await CountAsync(host, "oracle_other_rows", committedOther)).Should().Be(1);
        (await CountAsync(host, "oracle_rows", rolledBack)).Should().Be(0);
        (await CountAsync(host, "oracle_other_rows", rolledBackOther)).Should().Be(0);
    }

    [Fact]
    public async Task AContextResolvedInsideAnOpenTransaction_JoinsIt() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string sessionId = NewId(), contextId = NewId();

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            await using var transaction = await services.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            await InsertOnSessionAsync(services, sessionId, Ct);

            // Resolved after the transaction began: it sees the session's uncommitted row and writes into the same
            // transaction.
            var context = services.GetRequiredService<OracleContext>();
            (await context.Rows.CountAsync(row => row.Id == sessionId, Ct)).Should().Be(1);
            context.Rows.Add(new OracleRow { Id = contextId, Source = "context" });
            await transaction.CommitAsync(Ct);
        }

        (await CountAsync(host, "oracle_rows", sessionId, contextId)).Should().Be(2);
    }

    [Fact]
    public async Task TheContextsTransactionInterceptors_ObserveWhatTheSessionDid() {
        SkipIfUnavailable();
        var counter = new TransactionEventCounter();
        await using var host = BuildHost(counter);

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            services.GetRequiredService<OracleContext>();
            var unitOfWork = services.GetRequiredService<IUnitOfWork>();

            await using (var outer = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                await using (var committedInner = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                    await InsertOnSessionAsync(services, NewId(), Ct);
                    await committedInner.CommitAsync(Ct);
                }

                await using (var rolledBackInner = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                    await InsertOnSessionAsync(services, NewId(), Ct);
                    await rolledBackInner.RollbackAsync(Ct);
                }

                await outer.CommitAsync(Ct);
            }

            await using (var rolledBack = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct))
                await rolledBack.RollbackAsync(Ct);
        }

        counter.Events.Should().Equal(
            "CreatedSavepoint", "ReleasedSavepoint", "CreatedSavepoint", "RolledBackToSavepoint", "Committed",
            "RolledBack");
    }

    [Fact]
    public async Task RunEachInTransaction_OnAnEnlistedContext_CommitsEachItemWithTheSessionsWrites() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string[] ids = [NewId(), NewId(), NewId()];

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<OracleContext>();
            var result = await context.RunEachInTransactionAsync(ids, async (id, ct) => {
                context.Rows.Add(new OracleRow { Id = id, Source = "context" });
                await services.GetRequiredService<ISqlSession>()
                    .ExecuteAsync($"INSERT INTO oracle_other_rows (id) VALUES ({id})", ct);
                if (id == ids[1]) throw new InvalidOperationException("boom");
                return true;
            }, NullLogger.Instance, Ct);

            result.Should().Be(new EachInTransactionResult { Committed = 2, Skipped = 0, Failed = 1 });
            context.Database.CurrentTransaction.Should().BeNull();
        }

        (await CountAsync(host, "oracle_rows", ids[0], ids[2])).Should().Be(2);
        (await CountAsync(host, "oracle_other_rows", ids[0], ids[2])).Should().Be(2);
        (await CountAsync(host, "oracle_rows", ids[1])).Should().Be(0);
        (await CountAsync(host, "oracle_other_rows", ids[1])).Should().Be(0);
    }

    [Fact]
    public async Task RunEachInTransaction_AFailedItem_LeavesNothingInAnotherContextForTheNextItemToSave() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string failing = NewId(), next = NewId();

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<OracleContext>();
            var other = services.GetRequiredService<OtherOracleContext>();
            var result = await context.RunEachInTransactionAsync([failing, next], (id, _) => {
                // Added to the second context and never saved: the next item's commit saves every context.
                other.Rows.Add(new OtherOracleRow { Id = id });
                return id == failing ? throw new InvalidOperationException("boom") : ValueTask.FromResult(true);
            }, NullLogger.Instance, Ct);

            result.Should().Be(new EachInTransactionResult { Committed = 1, Skipped = 0, Failed = 1 });
        }

        (await CountAsync(host, "oracle_other_rows", failing)).Should().Be(0);
        (await CountAsync(host, "oracle_other_rows", next)).Should().Be(1);
    }

    [Fact]
    public async Task RunEachInTransaction_ItemsReadFromTheContext_AreNotTrackedWhenTheFirstItemRuns() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        var id = NewId();
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await InsertOnSessionAsync(services, id, Ct);
        var context = services.GetRequiredService<OracleContext>();
        var tracked = -1;

        // A deferred query: reading the items tracks them, and the work must still read the row afresh.
        await context.RunEachInTransactionAsync(context.Rows.Where(row => row.Id == id), (_, _) => {
            tracked = context.ChangeTracker.Entries().Count();
            return ValueTask.FromResult(true);
        }, NullLogger.Instance, Ct);

        tracked.Should().Be(0);
    }

    [Fact]
    public async Task RunEachInTransaction_ARetriedItem_StartsFromWhatIsCommitted() {
        SkipIfUnavailable();
        await using var host = BuildHost(retrying: true);
        string id = NewId(), abandoned = NewId(), abandonedOther = NewId();

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<OracleContext>();
            var other = services.GetRequiredService<OtherOracleContext>();
            var attempts = 0;
            var result = await context.RunEachInTransactionAsync([id], async (item, ct) => {
                if (++attempts == 1) {
                    await InsertOnSessionAsync(services, item, ct);
                    context.Rows.Add(new OracleRow { Id = abandoned, Source = "context" });
                    other.Rows.Add(new OtherOracleRow { Id = abandonedOther });
                    throw new TransientTestException();
                }

                await InsertOnSessionAsync(services, item, ct);
                return true;
            }, NullLogger.Instance, Ct);

            attempts.Should().Be(2);
            result.Should().Be(new EachInTransactionResult { Committed = 1, Skipped = 0, Failed = 0 });
        }

        (await CountAsync(host, "oracle_rows", id)).Should().Be(1);
        (await CountAsync(host, "oracle_rows", abandoned)).Should().Be(0);
        (await CountAsync(host, "oracle_other_rows", abandonedOther)).Should().Be(0);
    }

    [Fact]
    public async Task RunEachInTransaction_OnTheUnitOfWork_CommitsAContextsWritesWithTheItem() {
        SkipIfUnavailable();
        await using var host = BuildHost();
        string[] ids = [NewId(), NewId(), NewId()];

        await using (var scope = host.CreateAsyncScope()) {
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<OracleContext>();
            var result = await services.GetRequiredService<IUnitOfWork>().RunEachInTransactionAsync(ids, async (id, ct) => {
                context.Rows.Add(new OracleRow { Id = id, Source = "context" });
                await services.GetRequiredService<ISqlSession>()
                    .ExecuteAsync($"INSERT INTO oracle_other_rows (id) VALUES ({id})", ct);
                if (id == ids[1]) throw new InvalidOperationException("boom");
                return true;
            }, NullLogger.Instance, Ct);

            result.Should().Be(new EachInTransactionResult { Committed = 2, Skipped = 0, Failed = 1 });
            context.Database.CurrentTransaction.Should().BeNull();
            context.ChangeTracker.Entries().Should().BeEmpty();
        }

        (await CountAsync(host, "oracle_rows", ids[0], ids[2])).Should().Be(2);
        (await CountAsync(host, "oracle_other_rows", ids[0], ids[2])).Should().Be(2);
        (await CountAsync(host, "oracle_rows", ids[1])).Should().Be(0);
        (await CountAsync(host, "oracle_other_rows", ids[1])).Should().Be(0);
    }

    private sealed class TransientTestException : Exception;

    /// <summary>Retries a <see cref="TransientTestException"/> at once, as a provider retries a lost connection.</summary>
    private sealed class RetryingStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, 2, TimeSpan.Zero) {
        protected override bool ShouldRetryOn(Exception exception) {
            return exception is TransientTestException;
        }
    }

    private sealed record Command : ICommand;

    private sealed class Handler(Func<CancellationToken, Task<Result>> body) : IHandler<Command, Result> {
        public async ValueTask<Result> HandleAsync(Command request, CancellationToken ct) {
            return await body(ct);
        }
    }

    /// <summary>Records the transaction events a context's interceptors observe, in order.</summary>
    private sealed class TransactionEventCounter : DbTransactionInterceptor {
        public List<string> Events { get; } = [];

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) {
            Events.Add("Committed");
            return Task.CompletedTask;
        }

        public override Task TransactionRolledBackAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) {
            Events.Add("RolledBack");
            return Task.CompletedTask;
        }

        public override Task CreatedSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default) {
            Events.Add("CreatedSavepoint");
            return Task.CompletedTask;
        }

        public override Task RolledBackToSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default) {
            Events.Add("RolledBackToSavepoint");
            return Task.CompletedTask;
        }

        public override Task ReleasedSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default) {
            Events.Add("ReleasedSavepoint");
            return Task.CompletedTask;
        }
    }
}

/// <summary>The oracle on PostgreSQL (Testcontainers).</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSessionUnitOfWorkOracleTests(PostgreSqlSessionOracleFixture fixture)
    : SqlSessionUnitOfWorkOracleTests, IClassFixture<PostgreSqlSessionOracleFixture> {
    protected override void AddDatabase(IServiceCollection services) {
        services.AddElarionPostgreSql(fixture.ConnectionString);
    }

    protected override void UseProvider(
        DbContextOptionsBuilder options, DbConnection connection,
        Func<ExecutionStrategyDependencies, IExecutionStrategy>? executionStrategy = null) {
        options.UseNpgsql(connection, provider => {
            if (executionStrategy is not null) provider.ExecutionStrategy(executionStrategy);
        });
    }

    protected override void SkipIfUnavailable() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
    }
}

/// <summary>A PostgreSQL container with the oracle's two tables; skips (never fails) without Docker.</summary>
public sealed class PostgreSqlSessionOracleFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            ConnectionString = _container.GetConnectionString();
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(SqlSessionUnitOfWorkOracleSchema.Sql, connection);
            await command.ExecuteNonQueryAsync();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public ValueTask DisposeAsync() {
        return TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>The oracle on SQLite: a file database, in process.</summary>
public sealed class SqliteSessionUnitOfWorkOracleTests : SqlSessionUnitOfWorkOracleTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_session_" + Guid.CreateVersion7().ToString("N") + ".db");

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    public SqliteSessionUnitOfWorkOracleTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SqlSessionUnitOfWorkOracleSchema.Sql;
        command.ExecuteNonQuery();
    }

    protected override void AddDatabase(IServiceCollection services) {
        services.AddElarionSqlite(ConnectionString);
    }

    protected override void UseProvider(
        DbContextOptionsBuilder options, DbConnection connection,
        Func<ExecutionStrategyDependencies, IExecutionStrategy>? executionStrategy = null) {
        options.UseSqlite(connection, provider => {
            if (executionStrategy is not null) provider.ExecutionStrategy(executionStrategy);
        });
    }

    protected override void SkipIfUnavailable() {
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-journal", _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }
}

/// <summary>The oracle's schema, the same on both databases.</summary>
internal static class SqlSessionUnitOfWorkOracleSchema {
    public const string Sql =
        """
        CREATE TABLE oracle_rows (id TEXT PRIMARY KEY, source TEXT NOT NULL);
        CREATE TABLE oracle_other_rows (id TEXT PRIMARY KEY);
        """;
}

/// <summary>A context for the oracle's main table.</summary>
public sealed class OracleContext(DbContextOptions<OracleContext> options) : DbContext(options) {
    public DbSet<OracleRow> Rows => Set<OracleRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<OracleRow>(builder => {
            builder.ToTable("oracle_rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).HasColumnName("id");
            builder.Property(row => row.Source).HasColumnName("source");
        });
    }
}

/// <summary>A second context type on the same database and the same session.</summary>
public sealed class OtherOracleContext(DbContextOptions<OtherOracleContext> options) : DbContext(options) {
    public DbSet<OtherOracleRow> Rows => Set<OtherOracleRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<OtherOracleRow>(builder => {
            builder.ToTable("oracle_other_rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).HasColumnName("id");
        });
    }
}

public sealed class OracleRow {
    public required string Id { get; init; }

    public required string Source { get; init; }
}

public sealed class OtherOracleRow {
    public required string Id { get; init; }
}

/// <summary>Registering a context on the SQL session: the session is required, and a context is registered once.</summary>
public sealed class DbContextSessionRegistrationTests {
    [Fact]
    public async Task ResolvingAContextWithoutASession_Throws_NamingTheRegistration() {
        var services = new ServiceCollection();
        services.AddElarionDbContext<OracleContext>((options, connection) => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var act = () => scope.ServiceProvider.GetRequiredService<OracleContext>();

        act.Should().Throw<InvalidOperationException>().WithMessage("*AddElarionPostgreSql*AddElarionSqlite*");
    }

    [Fact]
    public void RegisteringAContextTwice_Throws() {
        var services = new ServiceCollection();
        services.AddElarionSqlite("Data Source=:memory:");
        services.AddDbContext<OracleContext>(options => options.UseSqlite("Data Source=:memory:"));

        var act = () => services.AddElarionDbContext<OracleContext>(
            (options, connection) => options.UseSqlite(connection));

        act.Should().Throw<InvalidOperationException>().WithMessage("*registered already*");
    }

    [Fact]
    public async Task TheContextIsOnTheSessionsConnection() {
        var services = new ServiceCollection();
        services.AddElarionSqlite("Data Source=:memory:");
        services.AddElarionDbContext<OracleContext>((options, connection) => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var context = scope.ServiceProvider.GetRequiredService<OracleContext>();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();

        var connection = await session.GetConnectionAsync(TestContext.Current.CancellationToken);
        context.Database.GetDbConnection().Should().BeSameAs(connection);
    }
}
