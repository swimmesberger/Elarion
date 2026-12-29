using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Elarion.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Spec 0106 against real PostgreSQL: a step of the migration plan waits a short time for a lock another session holds,
/// gives everything back and runs again, so the application goes on while a schema change waits.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StepLockTimeoutTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    // Far beyond any wait of these tests; a test that reaches it hangs on a lock.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // Short, so a run that waits for the holder ends soon; the default is under test where a test says so.
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(150);

    private const string Reads = "SELECT count(*) FROM items";
    private const string AddsColumn = "ALTER TABLE items ADD COLUMN a int;";

    // Another runner of this database that asked for the lock; a statement of a session shows until its next one.
    private const string WaitsForTheMigrationLock =
        "SELECT count(*) > 0 FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() "
        + "AND query LIKE 'SELECT pg%advisory_lock(%'";

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ByDefault_AReadBehindAWaitingSchemaChange_IsAnswered_WhileTheTableIsStillHeld() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var holder = await HoldAsync(database, "SELECT count(*) FROM items");
        var options = new MigrationOptions();
        options.AddStepSource(new Steps(Script("1", "ALTER TABLE items ADD COLUMN a int;")));
        var migration = new PostgreSqlMigrationRunner(database, options).MigrateAsync(TestToken);
        await UntilAsync(database, "SELECT count(*) = 1 FROM pg_locks WHERE relation = 'items'::regclass AND NOT granted");

        // It queues behind the ALTER TABLE, which queues behind the holder.
        await ScalarAsync(database, "SELECT count(*) FROM items").WaitAsync(Patience, TestToken);

        migration.IsCompleted.Should().BeFalse("the holder still reads the table");
        await holder.ReleaseAsync();
        (await migration.WaitAsync(Patience, TestToken)).Should().ContainSingle()
            .Which.Outcome.Should().Be(MigrationOutcome.Applied);
        (await ScalarAsync(database, "SELECT count(*) FROM elarion_schema_history")).Should().Be(1L);
    }

    public static TheoryData<string> StepKinds => ["script", "no-transaction", "repeatable", "baseline", "code", "data", "ef"];

    [Theory]
    [MemberData(nameof(StepKinds))]
    public async Task EveryKindOfStep_RunsAgainAfterEachPause_AndIsRecordedOnce(string kind) {
        var database = await CreateDatabaseWithItemsAsync();
        await using var holder = await HoldAsync(database, Reads);
        var clock = new PauseClock(async pause => {
            // Nothing waits for the table any more: an application's query on it is answered.
            (await ScalarAsync(database, Reads)).Should().Be(1L);
            if (pause == 3) await holder.ReleaseAsync();
        });
        await using var services = new ServiceCollection()
            .AddDbContext<ItemsDbContext>(o => o.UseNpgsql(database)).BuildServiceProvider();

        var applied = await RunAsync(database, clock, options => {
            _ = kind switch {
                "script" => options.AddStepSource(new Steps(Script("1", AddsColumn))),
                "no-transaction" => options.AddStepSource(new Steps(Script("1", AddsColumn, noTransaction: true))),
                "repeatable" => options.AddStepSource(new Steps(Script(null, AddsColumn))),
                "baseline" => options.AddStepSource(new Steps(Script("1", AddsColumn, baseline: true))),
                "code" => options.AddCodeMigrations(new DelegateCodeMigration("1", "code",
                    (context, ct) => context.ExecuteSqlAsync(AddsColumn, ct))),
                "data" => options.AddRequiredData(new ItemsData()),
                _ => options.AddEntityFrameworkMigrations<ItemsDbContext>()
            };
        }, services: services);

        applied.Should().ContainSingle();
        clock.Pauses.Select(p => p.TotalSeconds).Should().Equal(1, 2, 4);
        (await ScalarAsync(database, "SELECT count(*) FROM elarion_schema_history")).Should().Be(1L);
        (await ScalarAsync(database, "SELECT count(a) FROM items")).Should().Be(0L);
    }

    [Fact]
    public async Task AStepThatGotOneLockAndNotTheNext_GivesTheFirstBack_AndSaysSo() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var holder = await HoldAsync(database, Reads);
        var log = new LogOfRunner();
        var clock = new PauseClock(async _ => {
            (await ScalarAsync(database, "SELECT count(*) FROM information_schema.columns WHERE table_name = 'others'"))
                .Should().Be(1L);
            await ExecuteAsync(database, "INSERT INTO others VALUES (1)");
            await holder.ReleaseAsync();
        });

        await RunAsync(database, clock,
            Scripts(Script("1", "ALTER TABLE others ADD COLUMN b int;\n" + AddsColumn)), log: log);

        (await ScalarAsync(database, "SELECT count(*) FROM others WHERE b IS NULL")).Should().Be(1L);
        log.Warnings.Should().ContainSingle().Which.Should()
            .Contain("'V1__step.sql' of the application's stream").And.Contain("waited too long for a lock")
            .And.Contain("run 1 of 10").And.Contain("again in 1 s");
    }

    [Fact]
    public async Task EachRunOfACodeStep_GetsAServiceScopeOfItsOwn() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var holder = await HoldAsync(database, Reads);
        await using var services = new ServiceCollection().AddScoped<object>(_ => new object()).BuildServiceProvider();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var step = new DelegateCodeMigration("1", "code", (context, ct) => {
            seen.Add(context.GetRequiredService<object>());
            return context.ExecuteSqlAsync(AddsColumn, ct);
        });

        await RunAsync(database, new PauseClock(_ => holder.ReleaseAsync()), o => o.AddCodeMigrations(step),
            services: services);

        seen.Should().HaveCount(2);
    }

    [Fact]
    public async Task ATableThatStaysHeld_FailsTheRunAfterTenRuns_AndTheNextStartAppliesTheStep() {
        var database = await CreateDatabaseWithItemsAsync();
        var clock = new PauseClock();
        await using (await HoldAsync(database, Reads)) {
            var act = () => RunAsync(database, clock, Scripts(Script("1", AddsColumn)));
            (await act.Should().ThrowAsync<MigrationExecutionException>()).Which.Message.Should()
                .Contain("V1__step.sql").And.Contain("waited too long for a lock").And.Contain("10 runs")
                .And.Contain("nothing of it was applied");
        }

        clock.Pauses.Select(p => p.TotalSeconds).Should().Equal(1, 2, 4, 8, 16, 30, 30, 30, 30);
        (await ScalarAsync(database, "SELECT count(*) FROM elarion_schema_history")).Should().Be(0L);
        (await RunAsync(database, new PauseClock(), Scripts(Script("1", AddsColumn)))).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepThatFailsForAnotherReason_RunsOnce(bool noTransaction) {
        var database = await CreateDatabaseWithItemsAsync();
        var clock = new PauseClock();

        var act = () => RunAsync(database, clock, Scripts(Script("1", "ALTER TABLE items ADD COLUM a int;", noTransaction)));

        (await act.Should().ThrowAsync<MigrationExecutionException>()).Which.Message.Should().NotContain("lock");
        clock.Pauses.Should().BeEmpty();
    }

    [Fact]
    public async Task ARunCancelledInAPause_EndsAtOnce_AndReleasesTheMigrationLock() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var holder = await HoldAsync(database, Reads);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        // The pause itself never ends.
        var clock = new PauseClock(async _ => {
            await stop.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, TestToken);
        });

        var act = () => RunAsync(database, clock, Scripts(Script("1", AddsColumn)), cancellationToken: stop.Token)
            .WaitAsync(Patience, TestToken);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await ScalarAsync(database, $"SELECT pg_try_advisory_lock({PostgreSqlMigrationRunner.DefaultAdvisoryLockKey})"))
            .Should().Be(true);
    }

    [Fact]
    public async Task TheVictimOfADeadlock_RunsAgain() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var application = await HoldAsync(database,
            "SET LOCAL deadlock_timeout = '60s'; INSERT INTO others VALUES (1)");
        Task? read = null;
        var log = new LogOfRunner();
        var clock = new PauseClock(async _ => {
            await read!;
            await application.ReleaseAsync();
        });
        // Holds items and waits for others, while the application holds others and is about to wait for items. The step
        // looks for a deadlock late enough for that, and the application practically never, so the step is the victim.
        var migration = RunAsync(database, clock,
            Scripts(Script("1", "SET LOCAL deadlock_timeout = '2s';\n" + AddsColumn + "\nALTER TABLE others ADD COLUMN b int;")),
            TimeSpan.FromSeconds(20), log);
        await UntilAsync(database, "SELECT count(*) = 1 FROM pg_locks WHERE relation = 'others'::regclass AND NOT granted");
        read = application.ExecuteAsync(Reads);

        (await migration.WaitAsync(Patience, TestToken)).Should().ContainSingle();

        log.Warnings.Should().ContainSingle().Which.Should().Contain("deadlock");
    }

    [Fact]
    public async Task AConcurrentIndexBuild_WaitsWithoutLimit_WhileTheApplicationReadsAndWrites() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var writer = await HoldAsync(database, "INSERT INTO items VALUES (2)");
        var clock = new PauseClock();
        var migration = RunAsync(database, clock,
            Scripts(Script("1", "CREATE INDEX CONCURRENTLY items_idx ON items (id);\nCREATE TABLE after_index AS SELECT current_setting('lock_timeout') AS value;", noTransaction: true)));
        await UntilAsync(database, "SELECT count(*) = 1 FROM pg_locks WHERE locktype = 'virtualxid' AND NOT granted AND pid IN (SELECT pid FROM pg_stat_activity WHERE datname = current_database())");

        // Several times the limit: what is under test is that nothing happens in it.
        await Task.Delay(Limit * 4, TestToken);
        await ExecuteAsync(database, "INSERT INTO items VALUES (3)").WaitAsync(Patience, TestToken);
        migration.IsCompleted.Should().BeFalse();
        await writer.ReleaseAsync();

        (await migration.WaitAsync(Patience, TestToken)).Should().ContainSingle();
        clock.Pauses.Should().BeEmpty();
        (await ScalarAsync(database, "SELECT indisvalid FROM pg_index WHERE indexrelid = 'items_idx'::regclass"))
            .Should().Be(true);
        (await ScalarAsync(database, "SELECT value FROM after_index")).Should().Be("150ms", "the limit is back after it");
    }

    [Theory]
    [InlineData("150ms")]
    [InlineData("100ms")]
    public async Task AConcurrentIndexBuild_KeepsTheLimitItsScriptSets_AndIsNotRepeated(string own) {
        var database = await CreateDatabaseWithItemsAsync();
        await using var writer = await HoldAsync(database, "INSERT INTO items VALUES (2)");
        var clock = new PauseClock();

        var act = () => RunAsync(database, clock,
            Scripts(Script("1", $"SET lock_timeout = '{own}'; CREATE INDEX CONCURRENTLY items_idx ON items (id);", noTransaction: true)));

        (await act.Should().ThrowAsync<MigrationExecutionException>().WaitAsync(Patience, TestToken))
            .Which.Message.Should().Contain("its one run").And.Contain("ResolveFailedAsync");
        clock.Pauses.Should().BeEmpty();
        (await FailedRowsAsync(database)).Should().Be(1L);
    }

    [Fact]
    public async Task OutsideATransaction_OnlyTheStatementThatWaited_RunsAgain() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var holder = await HoldAsync(database, Reads);
        var clock = new PauseClock(pause => pause == 2 ? holder.ReleaseAsync() : Task.CompletedTask);

        var applied = await RunAsync(database, clock,
            Scripts(Script("1", "INSERT INTO others VALUES (1);\n" + AddsColumn, noTransaction: true)));

        applied.Should().ContainSingle().Which.Outcome.Should().Be(MigrationOutcome.Applied);
        clock.Pauses.Should().HaveCount(2);
        (await ScalarAsync(database, "SELECT count(*) FROM others")).Should().Be(1L);
    }

    [Fact]
    public async Task OutsideATransaction_AScriptWhoseFirstStatementNeverGetsItsLock_LeavesNoFailedRow() {
        var database = await CreateDatabaseWithItemsAsync();
        var script = Script("1", "SET statement_timeout = 0;\n" + AddsColumn, noTransaction: true);
        await using (await HoldAsync(database, Reads)) {
            var act = () => RunAsync(database, new PauseClock(), Scripts(script));
            (await act.Should().ThrowAsync<MigrationExecutionException>()).Which.Message.Should()
                .Contain("10 runs").And.Contain("nothing of it was applied").And.NotContain("ResolveFailedAsync");
        }

        (await FailedRowsAsync(database)).Should().Be(0L);
        (await RunAsync(database, new PauseClock(), Scripts(script))).Should().ContainSingle();
    }

    [Fact]
    public async Task OutsideATransaction_AScriptWhoseSecondStatementNeverGetsItsLock_LeavesAFailedRow() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var holder = await HoldAsync(database, Reads);

        var act = () => RunAsync(database, new PauseClock(),
            Scripts(Script("1", "INSERT INTO others VALUES (1);\n" + AddsColumn, noTransaction: true)));

        (await act.Should().ThrowAsync<MigrationExecutionException>()).Which.Message.Should()
            .Contain("10 runs").And.Contain("half-applied").And.Contain("ResolveFailedAsync");
        (await FailedRowsAsync(database)).Should().Be(1L);
        (await ScalarAsync(database, "SELECT count(*) FROM others")).Should().Be(1L);
    }

    [Theory]
    [InlineData("DO $$ BEGIN INSERT INTO others VALUES (1); COMMIT; ALTER TABLE items ADD COLUMN a int; END $$;", 1L)]
    [InlineData("BEGIN; INSERT INTO others VALUES (1); ALTER TABLE items ADD COLUMN a int; COMMIT;", 0L)]
    public async Task OutsideATransaction_AStatementThatIsNotOnItsOwn_IsNotRepeated(string sql, long rowsLeft) {
        var database = await CreateDatabaseWithItemsAsync();
        await using var holder = await HoldAsync(database, Reads);
        var clock = new PauseClock();

        var act = () => RunAsync(database, clock, Scripts(Script("1", sql, noTransaction: true)));

        (await act.Should().ThrowAsync<MigrationExecutionException>()).Which.Message.Should()
            .Contain("waited too long for a lock").And.Contain("its one run");
        clock.Pauses.Should().BeEmpty();
        (await ScalarAsync(database, "SELECT count(*) FROM others")).Should().Be(rowsLeft);
    }

    [Theory]
    [InlineData("SET LOCAL lock_timeout = '9s';", false)]
    [InlineData("SET lock_timeout = '9s';", false)]
    [InlineData("SET lock_timeout = '9s';", true)]
    public async Task ALimitAScriptSets_AppliesToThatScriptOnly(string set, bool noTransaction) {
        var database = await CreateDatabaseWithItemsAsync();

        await RunAsync(database, new PauseClock(), Scripts(
            Script("1", set + " CREATE TABLE seen AS SELECT 1 AS step, current_setting('lock_timeout') AS value;", noTransaction),
            Script("2", "INSERT INTO seen VALUES (2, current_setting('lock_timeout'));"),
            Script("3", "INSERT INTO seen VALUES (3, current_setting('lock_timeout'));", noTransaction: true)));

        (await ScalarAsync(database, "SELECT string_agg(value, ' ' ORDER BY step) FROM seen"))
            .Should().Be("9s 150ms 150ms");
    }

    public static TheoryData<TimeSpan?, string> Values => new() {
        { new MigrationOptions().StepLockTimeout, "2s" },
        { TimeSpan.FromSeconds(5), "5s" },
        { TimeSpan.FromMicroseconds(100), "1ms" },
        { TimeSpan.Zero, "0" },
        { Timeout.InfiniteTimeSpan, "0" },
        { null, "7s" }
    };

    [Theory]
    [MemberData(nameof(Values))]
    public async Task TheOption_IsTheLimitOfEveryStep_AndNullLeavesTheConnections(TimeSpan? limit, string expected) {
        // The connection brings a limit of its own.
        var database = await CreateDatabaseWithItemsAsync();
        var connection = new NpgsqlConnectionStringBuilder(database) { Options = "-c lock_timeout=7s" }.ConnectionString;
        var options = new MigrationOptions { StepLockTimeout = limit };
        options.AddStepSource(new Steps(
            Script("1", "CREATE TABLE seen AS SELECT 1 AS step, current_setting('lock_timeout') AS value;"),
            Script("2", "INSERT INTO seen VALUES (2, current_setting('lock_timeout'));", noTransaction: true)));

        await new PostgreSqlMigrationRunner(connection, options).MigrateAsync(TestToken);

        (await ScalarAsync(database, "SELECT string_agg(value, ' ' ORDER BY step) FROM seen"))
            .Should().Be($"{expected} {expected}");
    }

    [Fact]
    public async Task TheWaitForTheMigrationLock_IsNotLimited() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var other = await HoldAsync(database,
            $"SELECT pg_advisory_xact_lock({PostgreSqlMigrationRunner.DefaultAdvisoryLockKey})");
        var migration = RunAsync(database, new PauseClock(), Scripts(Script("1", AddsColumn)));
        await UntilAsync(database, WaitsForTheMigrationLock);

        // Several times the limit: what is under test is that nothing happens in it.
        await Task.Delay(Limit * 4, TestToken);
        migration.IsCompleted.Should().BeFalse();
        await other.ReleaseAsync();

        (await migration.WaitAsync(Patience, TestToken)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANodeThatWaitsForTheMigrationLock_DoesNotHoldUpAConcurrentIndexOfTheNodeThatHasIt(bool script) {
        // A statement that waits keeps its snapshot, for which CREATE INDEX CONCURRENTLY waits: PostgreSQL ended one of the
        // two nodes with "deadlock detected".
        const string buildsIndex = "CREATE INDEX CONCURRENTLY ix_items_others ON others (id);";
        var database = await CreateDatabaseWithItemsAsync();
        var hasTheLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new DelegateCodeMigration("1", "wait for the other node", async (_, ct) => {
            hasTheLock.TrySetResult();
            await UntilAsync(database, WaitsForTheMigrationLock).WaitAsync(ct);
        });
        Action<MigrationOptions> plan = options => {
            var index = new DelegateCodeMigration("2", "index", (context, ct) => context.ExecuteSqlAsync(buildsIndex, ct)) {
                UseTransaction = false
            };
            options.AddCodeMigrations(script ? [first] : [first, index]);
            if (script) options.AddStepSource(new Steps(Script("2", buildsIndex, noTransaction: true)));
        };

        var migrates = RunAsync(database, new PauseClock(), plan);
        await hasTheLock.Task.WaitAsync(Patience, TestToken);
        var waits = RunAsync(database, new PauseClock(), plan);

        (await migrates.WaitAsync(Patience, TestToken)).Should().HaveCount(2);
        (await waits.WaitAsync(Patience, TestToken)).Should().BeEmpty("the other node applied both");
        (await ScalarAsync(database, "SELECT indisvalid FROM pg_index WHERE indexrelid = 'ix_items_others'::regclass"))
            .Should().Be(true);
    }

    [Fact]
    public async Task ALimitedWaitForTheMigrationLock_EndsWithASentenceThatNamesTheOption() {
        var database = await CreateDatabaseWithItemsAsync();
        await using var other = await HoldAsync(database,
            $"SELECT pg_advisory_xact_lock({PostgreSqlMigrationRunner.DefaultAdvisoryLockKey})");
        var options = new MigrationOptions { LockTimeout = TimeSpan.FromMilliseconds(300) };
        options.AddStepSource(new Steps(Script("1", AddsColumn)));

        var act = () => new PostgreSqlMigrationRunner(database, options).MigrateAsync(TestToken);

        (await act.Should().ThrowAsync<MigrationException>()).Which.Message
            .Should().Contain("Timed out waiting").And.Contain("migration lock").And.Contain("LockTimeout");
    }

    [Fact]
    public async Task DroppingAStream_WhoseTableIsHeld_WaitsInRunsToo() {
        var database = await CreateDatabaseWithItemsAsync();
        await ExecuteAsync(database, "CREATE SCHEMA gone; CREATE TABLE gone.things (id int)");
        await RunAsync(new NpgsqlConnectionStringBuilder(database) { SearchPath = "gone" }.ConnectionString,
            new PauseClock(), Scripts(Script("1", "CREATE TABLE more (id int);")));
        await using var holder = await HoldAsync(database, "SELECT count(*) FROM gone.things");
        var clock = new PauseClock(pause => pause == 2 ? holder.ReleaseAsync() : Task.CompletedTask);

        var dropped = await Runner(database, clock, Scripts(Script("1", AddsColumn))).DropStreamAsync("gone", TestToken);

        dropped.Should().BeTrue();
        clock.Failure.Should().BeNull();
        clock.Pauses.Should().HaveCount(2);
        (await ScalarAsync(database, "SELECT to_regnamespace('gone') IS NULL")).Should().Be(true);
    }

    private static Action<MigrationOptions> Scripts(params MigrationStep[] steps) {
        return options => options.AddStepSource(new Steps(steps));
    }

    private static MigrationRunner Runner(string database, PauseClock clock, Action<MigrationOptions> steps,
        TimeSpan? limit = null, LogOfRunner? log = null, IServiceProvider? services = null) {
        var options = new MigrationOptions { StepLockTimeout = limit ?? Limit, Time = clock };
        steps(options);
        return new PostgreSqlMigrationRunner(database, options, logger: log, services: services);
    }

    private static async Task<IReadOnlyList<MigrationStepResult>> RunAsync(string database, PauseClock clock,
        Action<MigrationOptions> steps, TimeSpan? limit = null, LogOfRunner? log = null, IServiceProvider? services = null,
        CancellationToken? cancellationToken = null) {
        var applied = await Runner(database, clock, steps, limit, log, services)
            .MigrateAsync(cancellationToken ?? TestToken);
        clock.Failure.Should().BeNull();
        return applied;
    }

    private static Task<object?> FailedRowsAsync(string database) {
        return ScalarAsync(database, "SELECT count(*) FROM elarion_schema_history WHERE outcome = 'failed'");
    }

    private static ScriptMigrationStep Script(string? version, string sql, bool noTransaction = false,
        bool baseline = false) {
        var name = version is null ? "R__step.sql" : $"{(baseline ? 'B' : 'V')}{version}__step.sql";
        return new ScriptMigrationStep {
            ResourceName = name,
            ScriptName = name,
            ScriptDescription = "step",
            Sql = sql,
            ContentChecksum = name,
            IsBaseline = baseline,
            NoTransaction = noTransaction,
            ParsedVersion = version is not null && MigrationVersion.TryParse(version, out var parsed) ? parsed : null
        };
    }

    private async Task<string> CreateDatabaseWithItemsAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var database = await fixture.CreateDatabaseAsync(TestToken);
        await ExecuteAsync(database, "CREATE TABLE items (id int PRIMARY KEY); CREATE TABLE others (id int); INSERT INTO items VALUES (1)");
        return database;
    }

    /// <summary>Another session of the application: a transaction that ran <paramref name="sql"/> and stays open.</summary>
    private static async Task<Holder> HoldAsync(string database, string sql) {
        var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(TestToken);
        var transaction = await connection.BeginTransactionAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(TestToken);
        return new Holder(connection, transaction);
    }

    private static async Task UntilAsync(string database, string condition) {
        var deadline = DateTime.UtcNow + Patience;
        while (await ScalarAsync(database, condition) is not true) {
            DateTime.UtcNow.Should().BeBefore(deadline, "this should become true: {0}", condition);
            await Task.Delay(20, TestToken);
        }
    }

    private static async Task<object?> ScalarAsync(string database, string sql) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        return await command.ExecuteScalarAsync(TestToken);
    }

    private static async Task ExecuteAsync(string database, string sql) {
        await ScalarAsync(database, sql);
    }

    private sealed class Holder(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable {
        public async Task ExecuteAsync(string sql) {
            await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
            await command.ExecuteNonQueryAsync(TestToken);
        }

        public async Task ReleaseAsync() {
            await transaction.CommitAsync(TestToken);
        }

        public async ValueTask DisposeAsync() {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class Steps(params MigrationStep[] steps) : IMigrationStepSource {
        public MigrationStepSet Discover(IServiceProvider services) {
            return new MigrationStepSet { Steps = steps };
        }
    }

    private sealed class ItemsData : IRequiredData {
        public string Revision => "1";

        public string Description => "a column of items";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return context.ExecuteSqlAsync(AddsColumn, cancellationToken);
        }
    }

    private sealed class LogOfRunner : ILogger<PostgreSqlMigrationRunner> {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            if (logLevel == LogLevel.Warning) _warnings.Add(formatter(state, exception));
        }
    }

    public sealed class ItemsDbContext(DbContextOptions<ItemsDbContext> options) : DbContext(options);

    [DbContext(typeof(ItemsDbContext))]
    [Migration("20260901000100_AddA")]
    public sealed class AddA : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) {
            migrationBuilder.Sql(AddsColumn);
        }
    }
}
