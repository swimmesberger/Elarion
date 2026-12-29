using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture: a table for every kind of statement, and a data source that counts round trips.</summary>
public sealed class PostgreSqlLockTimeoutFixture : IAsyncLifetime {
    private PostgreSqlTestDatabases? _databases;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    /// <summary>What the data source sent, forgotten when a test begins.</summary>
    internal RoundTrips Trips { get; } = new();

    public async ValueTask InitializeAsync() {
        try {
            _databases = await PostgreSqlTestDatabases.OpenAsync();
            var builder = new NpgsqlDataSourceBuilder(await _databases.CreateAsync());
            builder.UseLoggerFactory(LoggerFactory.Create(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(Trips)));
            _dataSource = builder.Build();
            await using var command = _dataSource.CreateCommand(SqlWritesTests.Schema +
                """

                CREATE TABLE key_orders (
                    id uuid PRIMARY KEY, customer text NOT NULL, status text NOT NULL, shipped_at timestamptz NULL, version int NOT NULL
                );
                CREATE TABLE archive_orders (LIKE key_orders INCLUDING ALL);
                CREATE TABLE archive_orders_archive (LIKE archive_orders, archived_at timestamptz NOT NULL, archived_by text NULL);
                """);
            await command.ExecuteNonQueryAsync();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        if (_databases is not null) await _databases.DisposeAsync();
    }
}

/// <summary>
/// The lock timeout of a transaction goes to the server with the transaction's first statement: no round trip of its own, and no
/// statement that runs without it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlLockTimeoutTests(PostgreSqlLockTimeoutFixture fixture) : IClassFixture<PostgreSqlLockTimeoutFixture> {
    private const string SetsIt = "SET LOCAL lock_timeout = 1234";

    private static readonly UnitOfWorkOptions Impatient = new() { LockTimeout = TimeSpan.FromMilliseconds(1234) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Each way the tier has to run a statement, with a part of its text. A name says which one failed.
    private static readonly Dictionary<string, (string Text, Func<SqlSession, Task> Run)> Statements = new() {
        ["Execute"] = ("UPDATE write_settings", s => s.ExecuteAsync($"UPDATE write_settings SET value = {"v"} WHERE name = {"none"}", Ct)),
        ["Execute without a value"] = ("UPDATE write_settings", s => s.ExecuteAsync(
            $"UPDATE write_settings SET value = 'v' WHERE false", Ct)),
        ["Execute, a semicolon in a text"] = ("UPDATE write_settings", s => s.ExecuteAsync(
            $"UPDATE write_settings SET value = 'a;b' WHERE false", Ct)),
        ["Execute, two statements"] = ("DELETE FROM write_settings", s => s.ExecuteAsync(
            $"UPDATE write_settings SET value = 'v' WHERE false; DELETE FROM write_settings WHERE false", Ct)),
        ["Query"] = ("FROM write_settings", s => s.QueryAsync<WriteSetting>($"{WriteSetting.Select}", Ct)),
        ["QueryFirstOrDefault"] = ("FROM write_settings", s => s.QueryFirstOrDefaultAsync<WriteSetting>($"{WriteSetting.Select}", Ct)),
        ["QuerySingleOrDefault"] = ("FROM write_settings", s => s.QuerySingleOrDefaultAsync<WriteSetting>(
            $"{WriteSetting.Select} WHERE name = {"none"}", Ct)),
        ["QueryUnbuffered"] = ("FROM write_settings", async s => {
            await foreach (var _ in s.QueryUnbufferedAsync<WriteSetting>($"{WriteSetting.Select}", Ct)) { }
        }),
        ["QueryBatches"] = ("DECLARE", async s => {
            await foreach (var _ in s.QueryBatchesAsync<WriteSetting>($"{WriteSetting.Select}", cancellationToken: Ct)) { }
        }),
        ["QueryValue"] = ("SELECT 41", async s => (await s.QueryValueAsync<int>($"SELECT 41 + {1}", Ct)).Should().Be(42)),
        ["QueryValueOrDefault"] = ("SELECT 41", async s => (await s.QueryValueOrDefaultAsync<int>($"SELECT 41 + {1}", Ct)).Should().Be(42)),
        ["QueryValues"] = ("SELECT 41", async s => (await s.QueryValuesAsync<int>($"SELECT 41 + {1}", Ct)).Should().Equal(42)),
        ["A declared query"] = ("FROM key_orders", s => s.RunAsync(KeyOrderQueries.Find(Guid.NewGuid()), Ct)),
        ["A declared write"] = ("UPDATE key_orders", s => s.RunAsync(KeyOrderQueries.Ship("none", KeyOrderStatus.Shipped, null), Ct)),
        ["Insert"] = ("INSERT INTO write_settings", s => s.InsertAsync(new WriteSetting { Name = Name(), Value = "v" }, Ct)),
        ["Insert, read back"] = ("INSERT INTO write_copies", async s =>
            (await s.InsertAsync(new WriteCopy { Id = Guid.NewGuid(), Name = "n" }, Ct)).Source.Should().Be("db")),
        ["Insert, guarded"] = ("INSERT INTO write_clients", async s => (await s.InsertAsync(Client(), Ct)).IsSuccess.Should().BeTrue()),
        ["InsertMany"] = ("INSERT INTO write_settings", s => s.InsertManyAsync(
            [new WriteSetting { Name = Name(), Value = "a" }, new WriteSetting { Name = Name(), Value = "b" }], Ct)),
        ["CopyIn"] = ("COPY", s => s.CopyInAsync([new WriteSetting { Name = Name(), Value = "a" }], Ct)),
        ["Find"] = ("FROM write_settings", async s => await s.FindAsync(WriteSetting.ByKey("none"), Ct)),
        ["Find, locked"] = ("FOR UPDATE", async s => await s.FindAsync(WriteSetting.ByKey("none"), RowLockMode.Update, Ct)),
        ["FindMany"] = ("FROM write_settings", async s => await s.FindManyAsync(WriteSetting.ByKeys(["none"]), Ct)),
        ["Update"] = ("UPDATE key_orders", async s => await s.UpdateAsync(Order(), Ct)),
        ["Update, guarded"] = ("UPDATE write_clients", async s => await s.UpdateAsync(Client(), Ct)),
        ["Overwrite"] = ("UPDATE write_settings", async s => await s.OverwriteAsync(new WriteSetting { Name = "none", Value = "v" }, Ct)),
        ["Upsert"] = ("INSERT INTO write_settings", async s => await s.UpsertAsync(new WriteSetting { Name = Name(), Value = "v" }, Ct)),
        ["InsertOrGet"] = ("INSERT INTO write_settings", async s => await s.InsertOrGetAsync(
            new WriteSetting { Name = Name(), Value = "v" }, Ct)),
        ["Delete"] = ("DELETE FROM write_settings", async s => await s.DeleteAsync(WriteSetting.ByKey("none"), Ct)),
        ["Delete at its version"] = ("DELETE FROM key_orders", async s => await s.DeleteAsync(Order(), Ct)),
        ["DeleteMany"] = ("DELETE FROM write_settings", async s => await s.DeleteManyAsync(WriteSetting.ByKeys(["none"]), Ct)),
        ["OverwriteMany"] = ("UPDATE write_settings", async s => await s.OverwriteManyAsync(
            [new WriteSetting { Name = "none", Value = "v" }], Ct)),
        ["UpdateMany"] = ("UPDATE key_orders", async s => await s.UpdateManyAsync([Order()], Ct)),
        ["UpsertMany"] = ("INSERT INTO write_settings", async s => await s.UpsertManyAsync(
            [new WriteSetting { Name = Name(), Value = "v" }], Ct)),
        ["InsertFrom"] = ("INSERT INTO write_settings", s => s.InsertFromAsync<WriteSetting>(
            $"{WriteSetting.Select} WHERE name = {"none"}", Ct)),
        ["InsertFromReturning"] = ("INSERT INTO write_settings", s => s.InsertFromReturningAsync<WriteSetting>(
            $"{WriteSetting.Select} WHERE name = {"none"}", Ct)),
        ["Archive"] = ("archive_orders_archive", async s => await s.ArchiveAsync(
            ArchiveOrder.ByKey(Guid.NewGuid()), new SqlArchiveStamp(DateTimeOffset.UtcNow, "ada"), Ct)),
        ["FindArchived"] = ("archive_orders_archive", async s => await s.FindArchivedAsync(ArchiveOrder.ByKey(Guid.NewGuid()), Ct)),
        ["Batch"] = ("UPDATE write_settings", async s => {
            var batch = s.CreateBatch();
            var changed = batch.Execute($"UPDATE write_settings SET value = {"v"} WHERE name = {"none"}");
            var read = batch.QueryValue<int>($"SELECT 41 + {1}");
            await batch.RunAsync(Ct);
            (changed.Value, read.Value).Should().Be((0, 42));
        }),
        ["AdvisoryLock"] = ("pg_advisory_xact_lock", async s => await s.AdvisoryLockAsync("tests", Name(), Ct)),
        ["TryAdvisoryLock"] = ("pg_try_advisory_xact_lock", async s =>
            (await s.TryAdvisoryLockAsync("tests", Name(), Ct)).Should().BeTrue()),
        ["The connection"] = ("SELECT 1", async s => {
            await using var command = (await s.GetConnectionAsync(Ct)).CreateCommand();
            command.CommandText = "SELECT 1";
            await command.ExecuteScalarAsync(Ct);
        }),
        ["The connection of a library"] = ("SELECT 1", async s => {
            await using var command = s.Connection.CreateCommand();
            command.CommandText = "SELECT 1";
            await command.ExecuteScalarAsync(Ct);
        })
    };

    // What still sends the timeout first: a copy and the writes over many rows, a text the driver may not take apart, and whoever
    // takes the connection.
    private static readonly HashSet<string> OnItsOwn = [
        "Execute, a semicolon in a text", "Execute, two statements", "InsertMany", "CopyIn", "OverwriteMany",
        "UpdateMany", "UpsertMany", "The connection", "The connection of a library"
    ];

    public static TheoryData<string> Names => [.. Statements.Keys];

    private static string Name() {
        return Guid.NewGuid().ToString("N");
    }

    private static WriteClient Client(string? email = null) {
        return new WriteClient { Id = Guid.NewGuid(), Email = email ?? Name(), Handle = Name(), Name = "n" };
    }

    private static KeyOrder Order() {
        return new KeyOrder { Id = Guid.NewGuid(), Customer = "none", Version = 1 };
    }

    private SqlSession NewSession(bool batches = true) {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource, batches ? PostgreSqlBatchDriver.Instance : null));
    }

    private static Task<string> TimeoutAsync(SqlSession session) {
        return session.QueryValueAsync<string>($"SELECT current_setting('lock_timeout')", Ct);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task TheFirstStatement_WhateverItIs_RunsWithTheTimeout(string name) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (text, run) = Statements[name];
        var trips = fixture.Trips;
        trips.Clear();
        await using var session = NewSession();
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(Impatient, Ct);

        await run(session);

        // Read from the log before anything else runs, which would take a timeout along that is still to be set.
        var sent = trips.Sent;
        (await TimeoutAsync(session)).Should().Be("1234ms");
        trips.Sent.Count(trip => trip.Contains(SetsIt)).Should().Be(1, string.Join("\n", trips.Sent));
        sent[0].Should().Contain(SetsIt);
        if (OnItsOwn.Contains(name)) sent[0].Should().NotContain(text);
        else sent[0][sent[0].IndexOf(SetsIt, StringComparison.Ordinal)..].Should().Contain(text);
        await scope.CommitAsync(Ct);
    }

    [Fact]
    public async Task ACommand_WaitsForTheServerOncePerStatement_AndOnceForItsCommit() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var trips = fixture.Trips;
        trips.Clear();
        await using var session = NewSession();
        var order = await session.InsertAsync(Order(), Ct);
        trips.Clear();

        IUnitOfWork work = session;
        await using (var scope = await work.BeginAsync(Impatient, Ct)) {
            var stored = await session.FindAsync(KeyOrder.ByKey(order.Id), Ct);
            (await session.UpdateAsync(stored! with { Customer = "changed" }, Ct)).IsSuccess.Should().BeTrue();
            await scope.CommitAsync(Ct);
        }

        trips.Sent.Should().HaveCount(2, string.Join("\n", trips.Sent));
        trips.Committed.Should().ContainSingle();
    }

    [Fact]
    public async Task ATransactionThatSendsNothing_DoesNotSendItsTimeout() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var trips = fixture.Trips;
        trips.Clear();
        await using var session = NewSession();
        IUnitOfWork work = session;
        await using (var scope = await work.BeginAsync(Impatient, Ct)) {
            await scope.CommitAsync(Ct);
        }

        trips.Sent.Should().BeEmpty();
        // And leaves none to what comes after it.
        (await TimeoutAsync(session)).Should().Be("0");
    }

    [Theory]
    [InlineData("a statement")]
    [InlineData("a guarded write")]
    [InlineData("a batch")]
    [InlineData("a declared query")]
    public async Task AFirstStatementThatWaits_GivesUp(string kind) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var holder = NewSession();
        var client = Client();
        var order = await holder.InsertAsync(Order(), Ct);
        IUnitOfWork holding = holder;
        await using var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await holder.InsertAsync(client, Ct)).IsSuccess.Should().BeTrue();
        await holder.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.Update, Ct);

        await using var session = NewSession();
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(new UnitOfWorkOptions { LockTimeout = TimeSpan.FromMilliseconds(100) }, Ct);
        var waits = async () => {
            switch (kind) {
                case "a statement":
                    await session.ExecuteAsync($"UPDATE key_orders SET version = 2 WHERE id = {order.Id}", Ct);
                    break;
                case "a guarded write":
                    await session.InsertAsync(Client(client.Email), Ct);
                    break;
                case "a batch":
                    var batch = session.CreateBatch();
                    batch.Execute($"UPDATE key_orders SET version = 2 WHERE id = {order.Id}");
                    await batch.RunAsync(Ct);
                    break;
                default:
                    await session.RunAsync(KeyOrderQueries.Ship(order.Customer, KeyOrderStatus.Shipped, null), Ct);
                    break;
            }
        };

        (await waits.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
    }

    [Fact]
    public async Task AFirstWriteThatIsRefused_IsTakenBack_AndTheTransactionKeepsItsTimeout() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var trips = fixture.Trips;
        trips.Clear();
        await using var session = NewSession();
        var stored = (await session.InsertAsync(Client(), Ct)).Value!;
        trips.Clear();
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(Impatient, Ct);

        (await session.InsertAsync(Client(stored.Email), Ct)).IsSuccess.Should().BeFalse();

        (await TimeoutAsync(session)).Should().Be("1234ms");
        trips.Sent.Count(trip => trip.Contains(SetsIt)).Should().BeLessThanOrEqualTo(1, "a failed round trip is not in the log");
        await scope.CommitAsync(Ct);
    }

    [Fact]
    public async Task AFirstStatementThatWasNeverSent_LeavesTheTimeoutToTheNext() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var session = NewSession();
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(Impatient, Ct);

        var cancelled = () => session.ExecuteAsync($"UPDATE write_settings SET value = {"v"} WHERE false", new CancellationToken(true));
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        (await TimeoutAsync(session)).Should().Be("1234ms");
        await scope.CommitAsync(Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASavepointBeforeTheFirstStatement_DoesNotTakeTheTimeoutBack(bool nested) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var session = NewSession();
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(Impatient, Ct);
        if (nested) {
            await using var inner = await work.BeginAsync(new UnitOfWorkOptions { LockTimeout = TimeSpan.FromSeconds(2) }, Ct);
            (await TimeoutAsync(session)).Should().Be("2s");
            await inner.RollbackAsync(Ct);
        }
        else {
            await scope.CreateSavepointAsync("before", Ct);
            await session.ExecuteAsync($"UPDATE write_settings SET value = {"v"} WHERE false", Ct);
            await scope.RollbackToSavepointAsync("before", Ct);
        }

        (await TimeoutAsync(session)).Should().Be("1234ms");
        await scope.CommitAsync(Ct);
    }

    [Fact]
    public async Task ANestedUnitOfWork_ReadsAndSetsTheTimeoutInOneRoundTrip_AndGivesItBack() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var trips = fixture.Trips;
        trips.Clear();
        await using var session = NewSession();
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(Impatient, Ct);
        await session.ExecuteAsync($"UPDATE write_settings SET value = {"v"} WHERE false", Ct);
        trips.Clear();

        await using (var inner = await work.BeginAsync(new UnitOfWorkOptions { LockTimeout = TimeSpan.FromSeconds(2) }, Ct)) {
            await inner.CommitAsync(Ct);
        }

        trips.Sent.Count(trip => trip.Contains("lock_timeout")).Should().Be(2, string.Join("\n", trips.Sent));
        (await TimeoutAsync(session)).Should().Be("1234ms");
        await scope.CommitAsync(Ct);
    }

    [Fact]
    public async Task AConnectionTakenBeforeTheTransaction_HasTheTimeoutFromItsBegin() {
        // Whoever has the connection may run a statement on it without asking the session again.
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var session = NewSession();
        var connection = await session.GetConnectionAsync(Ct);
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(Impatient, Ct);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT current_setting('lock_timeout')";

        (await command.ExecuteScalarAsync(Ct)).Should().Be("1234ms");
        await scope.CommitAsync(Ct);
    }

    [Fact]
    public async Task TheTransactionItself_MayBeUsedOnceTheConnectionWasTaken() {
        // Its savepoint is unknown to the session, so the timeout has to be set before it.
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var session = NewSession();
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(Impatient, Ct);
        await session.GetConnectionAsync(Ct);
        var transaction = session.CurrentTransaction!;

        await transaction.SaveAsync("own", Ct);
        await session.ExecuteAsync($"INSERT INTO write_settings (name, value) VALUES ({Name()}, {"v"})", Ct);
        await transaction.RollbackAsync("own", Ct);

        (await TimeoutAsync(session)).Should().Be("1234ms");
        await scope.CommitAsync(Ct);
    }

    [Fact]
    public async Task ABatchOfASessionWithoutABatchDriver_RunsWithTheTimeout() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var session = NewSession(batches: false);
        IUnitOfWork work = session;
        await using var scope = await work.BeginAsync(Impatient, Ct);

        var batch = session.CreateBatch();
        var seen = batch.QueryValue<string>($"SELECT current_setting('lock_timeout')");
        await batch.RunAsync(Ct);

        seen.Value.Should().Be("1234ms");
        await scope.CommitAsync(Ct);
    }
}
