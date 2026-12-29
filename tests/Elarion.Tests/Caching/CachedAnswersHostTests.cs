using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Coordination;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Idempotency.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Coordination;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Caching;

/// <summary>One node without a database server (FR-024).</summary>
public sealed class SqliteCachedAnswersTests : CachedAnswersTests {
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"elarion-cache-{Guid.NewGuid():N}.db");

    private protected override async Task<(CacheHost Here, CacheHost There)> StartAsync() {
        var node = new CacheHost(services => services.AddElarionSqlite($"Data Source={_file}"));
        await node.WriteAsync($"CREATE TABLE cache_notes (id text PRIMARY KEY, name text NOT NULL)");
        return (node, node);
    }

    protected override ValueTask StopAsync() {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_file);
        return ValueTask.CompletedTask;
    }
}

/// <summary>The hosts on PostgreSQL, whose stores the migration plan created.</summary>
public abstract class PostgreSqlCachedAnswersTests(PostgreSqlMigrationsFixture fixture) : CachedAnswersTests {
    protected string Database { get; private set; } = "";

    private protected abstract CacheHost CreateNode(string connectionString, bool hasModule = true);

    protected virtual bool IsOneNode => false;

    private protected override async Task<(CacheHost Here, CacheHost There)> StartAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        Database = await fixture.CreateDatabaseAsync(Ct);
        var here = CreateNode(Database);
        await here.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await here.WriteAsync($"CREATE TABLE cache_notes (id text PRIMARY KEY, name text NOT NULL)");
        return (here, IsOneNode ? here : CreateNode(Database));
    }

    private protected static CacheHost CreateNode(string connectionString, Action<IServiceCollection> configure, bool hasModule = true) {
        return new CacheHost(services => {
            services.AddElarionPostgreSql(connectionString);
            services.AddElarionDbContext<CacheNotesContext>((options, connection) => options.UseNpgsql(connection));
            services.AddElarionPostgreSqlIdempotency();
            services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
            configure(services);
        }, hasModule);
    }

    [Fact]
    public async Task Spec0150_FR003_TheReplayedAnswerOfAnIdempotentCommand_EvictsNothing() {
        var command = new RenameCacheNoteOnce.Command(Id, "new");
        (await Here.SendAsync<RenameCacheNoteOnce.Command, string>(command, "key")).Value.Should().Be("new");
        (await Here.QueryAsync(Id)).Should().Be("new");
        await Wait.UntilAsync(async () => await There.QueryAsync(Id) == "new");
        (await Here.CatchUpAsync()).Should().BeTrue();
        var (here, there) = (Here.Probe.Reads, There.Probe.Reads);

        (await Here.SendAsync<RenameCacheNoteOnce.Command, string>(command, "key")).Value.Should().Be("new");

        (await There.CatchUpAsync()).Should().BeTrue();
        (await Here.QueryAsync(Id)).Should().Be("new");
        (await There.QueryAsync(Id)).Should().Be("new");
        (Here.Probe.Reads, There.Probe.Reads).Should().Be((here, there));
    }

    [Fact]
    public async Task Spec0150_FR006_WhileAContextOfTheScopeHasUnsavedChanges_AQueryIsNotAnsweredFromTheCache() {
        await using var scope = Here.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CacheNotesContext>();
        var query = scope.ServiceProvider.GetRequiredService<IHandler<GetCacheNote.Query, Result<string>>>();
        var reads = Here.Probe.Reads;
        (await query.HandleAsync(new GetCacheNote.Query(Id), Ct)).Value.Should().Be("old");
        Here.Probe.Reads.Should().Be(reads);

        context.Notes.Add(new CacheNoteRow { Id = "2", Name = "unsaved" });
        await query.HandleAsync(new GetCacheNote.Query(Id), Ct);
        await query.HandleAsync(new GetCacheNote.Query(Id), Ct);

        Here.Probe.Reads.Should().Be(reads + 2);
    }
}

/// <summary>Several nodes on one PostgreSQL database.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSeveralNodesCachedAnswersTests(PostgreSqlMigrationsFixture fixture)
    : PostgreSqlCachedAnswersTests(fixture), IClassFixture<PostgreSqlMigrationsFixture> {
    protected override int EventRounds => 1_000;

    private protected override CacheHost CreateNode(string connectionString, bool hasModule = true) {
        return CreateNode(connectionString, static services => services
            .AddSeveralNodes()
            // Making the table's file longer is a lock wait too, for every writer, and a busy disk takes longer for it than the default.
            .ConfigureElarionTransactions(static transactions => transactions.LockTimeout = TimeSpan.FromSeconds(30)), hasModule);
    }

    // The race, over the network: the queries of the other node overlap the commands all the time.
    [Fact]
    public async Task Spec0150_SC002_In1000Rounds_NobodyWhoAsksAfterTheChangeArrived_GetsTheOldState() {
        const int notes = 4, rounds = 250;
        var random = new Random(150);
        var delays = Enumerable.Range(0, 997).Select(_ => random.NextDouble() * 2).ToArray();
        var reads = 0;
        // Up to twice as long as the last command took: on a busy server a query of a fixed length would be over before the commit.
        var commandTook = TimeSpan.TicksPerMillisecond;
        There.Probe.AfterRead = ct => Task.Delay(
            TimeSpan.FromTicks((long)(delays[Interlocked.Increment(ref reads) % delays.Length] * Volatile.Read(ref commandTook))), ct);
        for (var note = 0; note < notes; note++) await Here.WriteAsync($"INSERT INTO cache_notes (id, name) VALUES ({$"n{note}"}, {"0"})");
        var overlapped = 0;

        await Task.WhenAll(Enumerable.Range(0, notes).Select(async note => {
            var id = $"n{note}";
            for (var round = 1; round <= rounds; round++) {
                var before = There.QueryAsync(id);
                var started = Stopwatch.GetTimestamp();
                await Here.SucceedAsync(new RenameCacheNote.Command(id, round.ToString()));
                Volatile.Write(ref commandTook, Math.Min(Stopwatch.GetElapsedTime(started).Ticks, 50 * TimeSpan.TicksPerMillisecond));
                if (!before.IsCompleted) Interlocked.Increment(ref overlapped);
                // Whatever was committed before has arrived.
                (await There.CatchUpAsync()).Should().BeTrue();

                (await There.QueryAsync(id)).Should().Be(round.ToString());
                (await Here.QueryAsync(id)).Should().Be(round.ToString());
                await before;
            }
        }));

        overlapped.Should().BeGreaterThan(rounds / 10, "otherwise this test shows nothing");
    }

    // FR-026: a host on the same database that has no such query, for instance one that runs the jobs.
    [Fact]
    public async Task Spec0150_FR026_AHostThatLacksTheCachedQuery_EvictsAfterItsCommit() {
        await using var worker = CreateNode(Database, static services => services.AddSeveralNodes().AddSingleton(new HandlerCacheTags("workOfTheWorker")), false);
        await using var scope = worker.Services.CreateAsyncScope();

        await worker.WriteAsync($"UPDATE cache_notes SET name = {"new"} WHERE id = {Id}");
        await scope.ServiceProvider.GetRequiredService<IHandlerCache>().InvalidateWithCommitAsync(
            new TestEviction(HandlerCacheScope.Global, "cacheNotes") { IsDefault = true }, Ct);

        await Wait.UntilAsync(async () => await There.QueryAsync(Id) == "new");
        await Wait.UntilAsync(async () => await Here.QueryAsync(Id) == "new");
    }

    // The commit of a command that evicts what no query caches has no hint in it, and one that is declared always has.
    [Fact]
    public async Task Spec0150_FR026_ADefaultEvictionThatNobodyNeeds_IsNoPartOfTheCommit_AndADeclaredOneIs() {
        await using var hints = new HintLog(There, "elarion_cache");
        await hints.IsListeningAsync();
        var channel = (PostgreSqlHints)Here.Services.GetRequiredService<INodeHints>();
        var own = channel.Statements;

        await Here.SucceedAsync(new WriteUnreadDeclared.Command(Id, "a"));
        channel.Statements.Should().Be(own, "the transaction of the command carried it");
        await Here.SucceedAsync(new WriteUnread.Command(Id, "b"));

        await Wait.UntilAsync(() => hints.Heard.Count == 2, describe: () => string.Join(", ", hints.Heard));
        hints.Heard.Should().Equal("""["global:tag:cacheOfAnotherHost"]""", """["global:tag:cacheUnread"]""");
        channel.Statements.Should().Be(own + 1);
    }

    private sealed class HintLog : INodeHintListener, IAsyncDisposable {
        private readonly ConcurrentQueue<string> _heard = new();
        private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IAsyncDisposable _subscription;

        public HintLog(CacheHost node, string channel) {
            _subscription = node.Services.GetRequiredService<INodeHints>().Listen(channel, this);
        }

        public IReadOnlyCollection<string> Heard => _heard;

        public Task IsListeningAsync() {
            return _listening.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        public void Received(string text) {
            _heard.Enqueue(text);
        }

        public void Listening() {
            _listening.TrySetResult();
        }

        public ValueTask DisposeAsync() {
            return _subscription.DisposeAsync();
        }
    }
}

/// <summary>One node on PostgreSQL, the default: a cached query costs the database nothing but the query.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOneNodeCachedAnswersTests(PostgreSqlMigrationsFixture fixture)
    : PostgreSqlCachedAnswersTests(fixture), IClassFixture<PostgreSqlMigrationsFixture> {
    protected override bool IsOneNode => true;

    private protected override CacheHost CreateNode(string connectionString, bool hasModule = true) {
        return CreateNode(connectionString, static _ => { }, hasModule);
    }

    [Fact]
    public async Task Spec0150_FR034_ACommandThatEvicts_SendsTheStatementsOfOneThatDoesNot_AHitNone_AndNothingListens() {
        await using var network = new CountingForwarder(Database);
        await using var node = CreateNode(network.ConnectionString);
        // The first ones open the connection, and the fifth use of a statement prepares it.
        for (var i = 0; i < 4; i++) {
            await node.SendAsync(new RenameCacheNote.Command(Id, "aaaa"));
            await node.SendAsync(new WriteUnread.Command(Id, "bbbb"));
        }

        var before = network.Received;
        await node.SucceedAsync(new WriteUnread.Command(Id, "cccc"));
        var without = network.Received - before;
        before = network.Received;
        await node.SucceedAsync(new RenameCacheNote.Command(Id, "dddd"));
        var with = network.Received - before;
        (await node.QueryAsync(Id)).Should().Be("dddd");
        before = network.Received;
        for (var i = 0; i < 10; i++) (await node.QueryAsync(Id)).Should().Be("dddd");

        network.Received.Should().Be(before, "a hit asks nobody");
        with.Should().Be(without);
        await using var connection = new NpgsqlConnection(Database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND query ~* 'listen|notify'",
            connection);
        (await command.ExecuteScalarAsync(Ct)).Should().Be(0L);
    }
}

/// <summary>A channel outside the database (FR-021, FR-023): the hint follows the commit.</summary>
[Trait("Category", "Integration")]
public sealed class OutsideChannelCachedAnswersTests(PostgreSqlMigrationsFixture fixture)
    : PostgreSqlCachedAnswersTests(fixture), IClassFixture<PostgreSqlMigrationsFixture> {
    private readonly OutsideChannel _channel = new();

    private protected override CacheHost CreateNode(string connectionString, bool hasModule = true) {
        return CreateNode(connectionString, services => services.AddSingleton<INodeHints>(_ => _channel.AddNode()), hasModule);
    }
}

/// <summary>An EF Core context of the host, enlisted in the SQL session.</summary>
public sealed class CacheNotesContext(DbContextOptions<CacheNotesContext> options) : DbContext(options) {
    public DbSet<CacheNoteRow> Notes => Set<CacheNoteRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<CacheNoteRow>(static note => {
            note.ToTable("cache_notes");
            note.HasKey(static row => row.Id);
            note.Property(static row => row.Id).HasColumnName("id");
            note.Property(static row => row.Name).HasColumnName("name");
        });
    }
}

/// <summary>A row of the module's table.</summary>
public sealed class CacheNoteRow {
    public required string Id { get; init; }

    public required string Name { get; set; }
}
