using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Paging;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Services;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for spec 0103: creates the tables of the batch tests once.</summary>
public sealed class PostgreSqlBatchFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString { get; private set; } = "";

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            ConnectionString = container.GetConnectionString();
            _dataSource = NpgsqlDataSource.Create(ConnectionString);
            await using var command = _dataSource.CreateCommand(
                SqlBatchTests.Schema
                + "CREATE TABLE batch_deferred (id int UNIQUE DEFERRABLE INITIALLY DEFERRED);");
            await command.ExecuteNonQueryAsync();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>Spec 0103 on PostgreSQL: the shared scenarios, and how results and failures are matched to statements.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBatchTests(PostgreSqlBatchFixture fixture)
    : SqlBatchTests, IClassFixture<PostgreSqlBatchFixture> {
    private static readonly SqlSortMap<BatchRow> Sort = SqlSortMap<BatchRow>
        .CreateBuilder("amount", BatchRow.SortBy.Amount)
        .ThenBy(BatchRow.SortBy.Id)
        .Build();

    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource, PostgreSqlBatchDriver.Instance));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL042",
        Justification = "The texts are the constants of this class's theories.")]
    private static SqlStatement Text(string constant) {
        return SqlStatement.Verbatim(constant);
    }

    private static async Task<List<Activity>> SpansAsync(Func<Task> work) {
        // The collector hears the whole process: only spans of this trace are the test's.
        using var collector = new ActivityCollector("Npgsql");
        using var root = new Activity("batch").Start();
        await work();
        return collector.Activities.Where(a => a.TraceId == root.TraceId).ToList();
    }

    // ---- One round trip (FR-006, FR-024) --------------------------------------------------------------

    [Fact]
    public async Task ABatch_IsSentAsOne() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        await session.QueryValueAsync<int>($"SELECT 1", Ct);

        var spans = await SpansAsync(async () => {
            var batch = session.CreateBatch();
            batch.Execute($"SET lock_timeout = '1s'");
            batch.QueryValue<int>($"SELECT {1}");
            batch.Execute(InsertRow("a", 1));
            await batch.RunAsync(Ct);
        });

        spans.Should().ContainSingle();
    }

    [Fact]
    public async Task EverySessionOfADatabaseWithTheDriver_SendsABatchAsOne() {
        SkipUnlessAvailable();
        var driver = PostgreSqlBatchDriver.Instance;
        var database = new DataSourceSqlDatabase(fixture.DataSource, driver);
        var catalog = new DataSourceCatalogDatabase(fixture.DataSource, driver);
        await using var opened = await database.OpenSessionAsync(Ct);
        await using var begun = await opened.BeginTransactionAsync(cancellationToken: Ct);
        await using var transaction = await database.BeginTransactionAsync(Ct);
        await using var onCatalog = await catalog.OpenSessionAsync(Ct);
        await using var inCatalog = await catalog.BeginTransactionAsync(Ct);
        await using var connection = await fixture.DataSource.OpenConnectionAsync(Ct);

        foreach (ISqlStatementSession session in new ISqlStatementSession[] {
                     opened, begun, transaction, onCatalog, inCatalog, connection.AsSqlSession(batchDriver: driver)
                 }) {
            var spans = await SpansAsync(async () => {
                var batch = session.CreateBatch();
                batch.QueryValue<int>($"SELECT 1");
                batch.QueryValue<int>($"SELECT 2");
                await batch.RunAsync(Ct);
            });

            spans.Should().ContainSingle();
        }
    }

    [Fact]
    public async Task AnOffsetPage_ReadsItsCountAndItsRowsAsOne_AndAnEmptyListIsEmpty() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b", "c");
        await using var session = NewSession();
        await session.QueryValueAsync<int>($"SELECT 1", Ct);
        OffsetPage<BatchRow>? page = null, empty = null;

        var spans = await SpansAsync(async () => page = await session.QueryOffsetPageAsync(
            $"{BatchRow.Select} WHERE run = {Run}", new PageRequest(2, 2), Sort, Ct));
        var emptySpans = await SpansAsync(async () => empty = await session.QueryOffsetPageAsync(
            $"{BatchRow.Select} WHERE run = {"none"}", new PageRequest(1, 2), Sort, Ct));

        spans.Should().ContainSingle();
        page!.Total.Should().Be(3);
        page.Items.Select(row => row.Name).Should().Equal("c");
        (page.HasPrevious, page.HasNext).Should().Be((true, false));
        emptySpans.Should().ContainSingle();
        empty!.Total.Should().Be(0);
        empty.Items.Should().BeEmpty();
        empty.HasNext.Should().BeFalse();
    }

    private sealed record PageRequest(int Page, int Size) : IOffsetPageRequest {
        public string? Sort => null;
    }

    // ---- Matching results and failures to statements (FR-009, FR-010, FR-015) --------------------------

    [Fact]
    public async Task StatementsWithoutRows_BetweenReads_LeaveEveryResultWithItsStatement() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b");
        await using var session = NewSession();

        var batch = session.CreateBatch();
        batch.Execute($"SET LOCAL lock_timeout = '1s'");
        batch.Execute($"SELECT pg_advisory_xact_lock(1)");
        var update = batch.Execute($"UPDATE batch_rows SET amount = 9 WHERE run = {Run}");
        var amounts = batch.QueryValues<int>($"SELECT amount FROM batch_rows WHERE run = {Run}");
        var shown = batch.QueryValue<string>($"SHOW lock_timeout");
        var version = batch.QueryValue<string>($"SHOW server_version_num");
        var written = batch.Execute(
            $"WITH gone AS (DELETE FROM batch_rows WHERE run = {Run} RETURNING id) SELECT count(*) FROM gone");
        var left = batch.QueryValue<long>($"SELECT count(*) FROM batch_rows WHERE run = {Run}");
        batch.Execute($"SET LOCAL lock_timeout = '2s'");
        await batch.RunAsync(Ct);

        update.Value.Should().Be(2);
        amounts.Value.Should().Equal(9, 9);
        shown.Value.Should().Be("1s");
        version.Value.Should().StartWith("17");
        written.Value.Should().Be(-1, "it is what ExecuteAsync answers for a SELECT");
        left.Value.Should().Be(0);
    }

    [Theory]
    [InlineData("SET LOCAL lock_timeout = '1s'")]
    [InlineData("SELECT id INTO TEMP batch_copy FROM batch_rows WHERE false")]
    [InlineData("WITH none AS (SELECT 1) UPDATE batch_rows SET amount = 1 WHERE false")]
    [InlineData("LISTEN batch_channel")]
    public async Task AReadOfAStatementWithoutRows_IsFound_WhateverTheStatement(string text) {
        SkipUnlessAvailable();
        await using var session = NewSession();
        foreach (var last in new[] { false, true }) {
            var batch = session.CreateBatch();
            batch.QueryValue<int>($"SELECT 1");
            var wrong = batch.QueryValue<int>(Text(text));
            if (!last) {
                batch.QueryValue<int>($"SELECT 2");
                batch.Execute($"SELECT 3");
            }

            var run = () => batch.RunAsync(Ct);

            await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tatement 2*");
            batch.Failed.Should().BeSameAs(wrong);
            await session.ExecuteAsync($"DROP TABLE IF EXISTS pg_temp.batch_copy", Ct);
        }
    }

    public static TheoryData<string[], int> Failures => new() {
        // The statements in order, "!" marking a read, and the position of the one that fails.
        { ["SET LOCAL lock_timeout = '1s'", "SET LOCAL nonsense_setting = '1'", "!SELECT 1"], 2 },
        { ["SET LOCAL lock_timeout = '1s'", "UPDATE batch_rows SET amount = 1 WHERE false", "SELECT 1/0"], 3 },
        { ["!SELECT 1", "!SELECT 1/(3 - i) FROM generate_series(1, 5) AS i", "!SELECT 2"], 2 },
        { ["!SELECT 1", "SELECT 1/(3 - i) FROM generate_series(1, 5) AS i", "!SELECT 2"], 2 },
        { ["UPDATE batch_rows SET amount = 1 WHERE false RETURNING amount", "INSERT INTO nowhere VALUES (1)"], 2 },
        { ["!SELECT 1", "UPDATE batch_rows SET amount = 1 WHERE false", "NOTIFY batch_channel", "!SELECT 1/0"], 4 },
        { ["DELETE FROM batch_rows WHERE false", "DELETE FROM batch_rows WHERE 1/0 = 1"], 2 }
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailure_NamesItsStatement_WhateverStandsBeforeIt(string[] statements, int failing) {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        foreach (var statement in statements)
            if (statement[0] == '!') batch.QueryValues<int>(Text(statement[1..]));
            else batch.Execute(Text(statement));

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<PostgresException>();
        batch.Failed!.Position.Should().Be(failing);
    }

    // A statement the driver prepared answers without the messages of its first runs.
    [Fact]
    public async Task PreparedStatements_AreMatchedLikeNewOnes() {
        SkipUnlessAvailable();
        await using var source = NpgsqlDataSource.Create(
            fixture.ConnectionString + ";Max Auto Prepare=20;Auto Prepare Min Usages=2");
        await using var session = new SqlSession(new DataSourceSqlDatabase(source, PostgreSqlBatchDriver.Instance));
        for (var i = 0; i < 6; i++) {
            var batch = session.CreateBatch();
            var update = batch.Execute($"UPDATE batch_rows SET amount = 1 WHERE false");
            var none = batch.QueryValues<int>($"UPDATE batch_rows SET amount = 1 WHERE false RETURNING amount");
            batch.Execute($"SET application_name = 'batch'");
            var empty = batch.QueryValues<int>($"SELECT 1 WHERE false");
            var value = batch.QueryValue<int>($"SELECT {i}");
            await batch.RunAsync(Ct);

            (update.Value, value.Value).Should().Be((0, i));
            none.Value.Should().BeEmpty();
            empty.Value.Should().BeEmpty();

            var failing = session.CreateBatch();
            failing.Execute($"UPDATE batch_rows SET amount = 1 WHERE false");
            failing.QueryValues<int>($"SELECT 1 WHERE false");
            var wrong = failing.QueryValue<int>($"SELECT 1/(1 - g) FROM generate_series(1, 1) AS g");
            failing.QueryValue<int>($"SELECT 1");
            var run = () => failing.RunAsync(Ct);
            await run.Should().ThrowAsync<PostgresException>();
            failing.Failed.Should().BeSameAs(wrong);
        }
    }

    // A result without columns is a result too: the plain way to lock rows, wherever it stands.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALockThatSelectsNoColumn_KeepsTheAnswersApart(bool oneRoundTrip) {
        SkipUnlessAvailable();
        await SeedAsync("a");
        await using var session = new SqlSession(
            new DataSourceSqlDatabase(fixture.DataSource, oneRoundTrip ? PostgreSqlBatchDriver.Instance : null));
        var batch = session.CreateBatch();
        batch.Execute($"SELECT FROM batch_rows WHERE run = {Run} FOR UPDATE");
        var updated = batch.Execute($"UPDATE batch_rows SET amount = 7 WHERE run = {Run}");
        batch.Execute($"SELECT FROM batch_rows WHERE run = {"no such run"} FOR UPDATE");
        var amount = batch.QueryValue<int>($"SELECT amount FROM batch_rows WHERE run = {Run}");
        var none = batch.Execute($"UPDATE batch_rows SET amount = 8 WHERE run = {"no such run"}");
        batch.Execute($"SELECT FROM batch_rows WHERE run = {"no such run"} FOR UPDATE");

        await batch.RunAsync(Ct);

        updated.Value.Should().Be(1);
        amount.Value.Should().Be(7);
        none.Value.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARead_OfAResultWithoutColumns_Fails_AndNamesIt(bool oneRoundTrip) {
        SkipUnlessAvailable();
        await using var session = new SqlSession(
            new DataSourceSqlDatabase(fixture.DataSource, oneRoundTrip ? PostgreSqlBatchDriver.Instance : null));
        var batch = session.CreateBatch();
        batch.QueryValue<int>($"SELECT 1");
        var wrong = batch.QueryValue<int>($"SELECT FROM generate_series(1, 2)");

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*returned none*");
        batch.Failed.Should().BeSameAs(wrong);
    }

    // The rows a first-row read leaves unread are still its own: an error among them is not the next statement's.
    [Fact]
    public async Task AFailureAfterTheFirstRow_IsStillTheFirstRowReads() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        var first = batch.QueryFirstOrDefault(new BatchNameMapper(),
            $"SELECT (1/(3 - i))::text FROM generate_series(1, 5) AS i");
        batch.QueryValue<int>($"SELECT 1");

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<PostgresException>();
        batch.Failed.Should().BeSameAs(first);
    }

    [Theory]
    [InlineData("SELECT 1", true)]
    [InlineData("INSERT INTO batch_deferred VALUES (-1)", false)]
    [InlineData("SET LOCAL lock_timeout = '1s'", false)]
    public async Task AConstraintCheckedAtTheCommit_IsNoStatementsFailure(string last, bool read) {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        batch.Execute($"INSERT INTO batch_deferred VALUES (1)");
        batch.Execute($"INSERT INTO batch_deferred VALUES (1)");
        if (read) batch.QueryValue<int>(Text(last));
        else batch.Execute(Text(last));

        var run = () => batch.RunAsync(Ct);

        (await run.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23505");
        batch.Failed.Should().BeNull();
        (await session.QueryValueAsync<long>($"SELECT count(*) FROM batch_deferred", Ct)).Should().Be(0);
    }

    [Fact]
    public async Task ALostConnection_IsNoStatementsFailure() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var pid = await session.QueryValueAsync<int>($"SELECT pg_backend_pid()", Ct);
        await using (var other = NewSession()) await other.ExecuteAsync($"SELECT pg_terminate_backend({pid}, 5000)", Ct);
        var batch = session.CreateBatch();
        var value = batch.QueryValue<int>($"SELECT 1");

        var run = () => batch.RunAsync(Ct);

        // The server's farewell (57P01) may still be read from the socket; it is no statement's error either.
        var error = (await run.Should().ThrowAsync<NpgsqlException>()).Which;
        batch.Failed.Should().BeNull();
        var read = () => value.Value;
        read.Should().Throw<InvalidOperationException>().Which.InnerException.Should().BeSameAs(error);
    }

    // ---- Transactions and cancellation (FR-011, FR-012, FR-017) ----------------------------------------

    [Fact]
    public async Task InATransactionAtRepeatableRead_EveryReadSeesOneMoment() {
        SkipUnlessAvailable();
        await SeedAsync("a");
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(
            new UnitOfWorkOptions { IsolationLevel = System.Data.IsolationLevel.RepeatableRead }, Ct);
        await session.QueryValueAsync<int>($"SELECT 1", Ct);
        await SeedAsync("b");

        var batch = session.CreateBatch();
        var level = batch.QueryValue<string>($"SHOW transaction_isolation");
        var count = batch.QueryValue<long>($"SELECT count(*) FROM batch_rows WHERE run = {Run}");
        await batch.RunAsync(Ct);

        level.Value.Should().Be("repeatable read");
        count.Value.Should().Be(1);
    }

    [Fact]
    public async Task ACancelledBatch_StopsItsStatement_WritesNothing_AndLeavesTheSessionUsable() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        await session.QueryValueAsync<int>($"SELECT 1", Ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var batch = session.CreateBatch();
        batch.Execute(InsertRow("a", 1));
        var slow = batch.Execute($"SELECT pg_sleep(60)");
        batch.Execute(InsertRow("b", 2));

        var run = batch.RunAsync(cancellation.Token);
        cancellation.CancelAfter(200);
        var awaiting = () => run;

        await awaiting.Should().ThrowAsync<OperationCanceledException>();
        batch.Failed.Should().BeSameAs(slow);
        (await session.QueryValueAsync<int>($"SELECT 1", Ct)).Should().Be(1);
        (await StoredAsync()).Should().BeEmpty();
    }

    // FR-015: Npgsql binds every value before it sends anything, and does not say whose it could not bind.
    [Fact]
    public async Task AValueTheDriverCannotBind_FailsBeforeAnythingIsSent() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        batch.Execute(InsertRow("a", 1));
        batch.Execute($"UPDATE batch_rows SET name = {new Version(1, 2)} WHERE run = {Run}");
        var alone = () => session.ExecuteAsync(
            $"UPDATE batch_rows SET name = {new Version(1, 2)} WHERE run = {Run}", Ct);
        var run = () => batch.RunAsync(Ct);

        var error = (await run.Should().ThrowAsync<Exception>()).Which;

        error.Should().BeOfType((await alone.Should().ThrowAsync<Exception>()).Which.GetType());
        batch.Failed.Should().BeNull();
        (await StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task OutsideATransaction_ABatchRunsAtTheDatabasesDefaultIsolationLevel() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        var level = batch.QueryValue<string>($"SHOW transaction_isolation");

        await batch.RunAsync(Ct);

        level.Value.Should().Be("read committed");
    }

    [Fact]
    public async Task OfTwoBatchesThatDeadlock_TheVictimThrowsTheDatabasesError_AndNamesItsStatement() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b");
        await using var one = NewSession();
        await using var other = NewSession();
        await using var oneScope = await ((IUnitOfWork)one).BeginAsync(new UnitOfWorkOptions(), Ct);
        await using var otherScope = await ((IUnitOfWork)other).BeginAsync(new UnitOfWorkOptions(), Ct);
        await one.ExecuteAsync($"UPDATE batch_rows SET amount = 10 WHERE run = {Run} AND name = 'a'", Ct);
        await other.ExecuteAsync($"UPDATE batch_rows SET amount = 20 WHERE run = {Run} AND name = 'b'", Ct);

        // Each asks for the row the other holds. The one that wins waits until the victim's transaction is taken back.
        var batches = await Task.WhenAll(Task.Run(() => CrossAsync(one, oneScope, "b"), Ct),
            Task.Run(() => CrossAsync(other, otherScope, "a"), Ct));

        batches.Should().ContainSingle(batch => batch == 0);
        batches.Should().ContainSingle(batch => batch == 2);

        async Task<int> CrossAsync(SqlSession session, IUnitOfWorkScope scope, string name) {
            var batch = session.CreateBatch();
            batch.QueryValue<int>($"SELECT 1");
            batch.Execute($"UPDATE batch_rows SET amount = 30 WHERE run = {Run} AND name = {name}");
            try {
                await batch.RunAsync(Ct);
                return 0;
            }
            catch (PostgresException exception) {
                await scope.RollbackAsync(Ct);
                exception.SqlState.Should().Be(PostgresErrorCodes.DeadlockDetected);
                return batch.Failed!.Position;
            }
        }
    }

    // FR-014: the pipeline reads the provider's exception, so a batch that loses to another command runs again.
    [Fact]
    public async Task ASerializationFailureInABatch_RunsTheCommandAgain() {
        SkipUnlessAvailable();
        await SeedAsync("a");
        await using var session = NewSession();
        var handler = new RacingHandler(session, Run, async () => {
            await using var other = NewSession();
            await other.ExecuteAsync($"UPDATE batch_rows SET amount = 100 WHERE run = {Run}", Ct);
        });
        var command = new TransactionDecorator<RaceCommand, Result<int>>(handler, session, [], [],
            declaration: new TransactionDeclaration(System.Data.IsolationLevel.RepeatableRead));

        var result = await command.HandleAsync(new RaceCommand(), Ct);

        result.Value.Should().Be(101);
        handler.Runs.Should().Be(2);
        handler.FirstFailed!.Position.Should().Be(2);
    }

    private sealed record RaceCommand : ICommand;

    private sealed class RacingHandler(ISqlSession db, string run, Func<Task> elsewhere)
        : IHandler<RaceCommand, Result<int>> {
        public int Runs { get; private set; }

        public SqlBatchResult? FirstFailed { get; private set; }

        public async ValueTask<Result<int>> HandleAsync(RaceCommand request, CancellationToken ct) {
            // The read takes the snapshot; what another transaction changes after it cannot be updated.
            await db.QueryValueAsync<int>($"SELECT amount FROM batch_rows WHERE run = {run}", ct);
            if (++Runs == 1) await elsewhere();

            var batch = db.CreateBatch();
            batch.QueryValue<int>($"SELECT 1");
            batch.Execute($"UPDATE batch_rows SET amount = amount + 1 WHERE run = {run}");
            var amount = batch.QueryValue<int>($"SELECT amount FROM batch_rows WHERE run = {run}");
            try {
                await batch.RunAsync(ct);
            }
            catch {
                FirstFailed ??= batch.Failed;
                throw;
            }

            return amount.Value;
        }
    }

    // PostgreSQL holds small answers back until the batch ends, so the driver waits for all statements at once: the
    // connection's command timeout is the batch's, though each statement alone stays below it.
    [Fact]
    public async Task TheCommandTimeout_CountsForTheWholeBatch_AndNamesTheStatementThatRan() {
        SkipUnlessAvailable();
        await using var source = NpgsqlDataSource.Create(fixture.ConnectionString + ";Command Timeout=2");
        await using var session = new SqlSession(new DataSourceSqlDatabase(source, PostgreSqlBatchDriver.Instance));
        var batch = session.CreateBatch();
        batch.QueryValue<int>($"SELECT 1 FROM pg_sleep(1.4)");
        var second = batch.QueryValue<int>($"SELECT 2 FROM pg_sleep(1.4)");

        var run = () => batch.RunAsync(Ct);

        (await run.Should().ThrowAsync<NpgsqlException>()).Which.InnerException.Should().BeOfType<TimeoutException>();
        batch.Failed.Should().BeSameAs(second);
    }

    // One text per call: PostgreSQL's extended protocol takes one statement per command of a batch.
    [Fact]
    public async Task TwoStatementsInOneText_AreRefused() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        batch.Execute($"SELECT 1; SELECT 2");

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<Exception>();
        (await session.QueryValueAsync<int>($"SELECT 1", Ct)).Should().Be(1);
    }

    // ---- Declared queries (FR-028, FR-031) ------------------------------------------------------------

    [Fact]
    public async Task ADeclaredQuery_BindsWhatItsCollectionHeldAtTheCall() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b", "c");
        await using var session = NewSession();
        var batch = session.CreateBatch();
        List<int> amounts = [1];
        var first = batch.Add(BatchQueries.WithAmounts(Run, amounts));
        amounts.Clear();
        amounts.AddRange([2, 3]);
        var second = batch.Add(BatchQueries.WithAmounts(Run, amounts));
        amounts.Clear();

        await batch.RunAsync(Ct);

        first.Value.Should().Equal("a");
        second.Value.Should().Equal("b", "c");
    }

    [Fact]
    public async Task ADeclaredQueryWithoutItsCollection_FailsWhereItIsAdded() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();

        var add = () => batch.Add(BatchQueries.WithAmounts(Run, null!));

        add.Should().Throw<ArgumentNullException>().WithParameterName("amounts");
        await batch.RunAsync(Ct);
    }
}

/// <summary>
/// Spec 0103 on PostgreSQL without a batch driver: the shared scenarios hold when the statements run one after another.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBatchWithoutDriverTests(PostgreSqlBatchFixture fixture)
    : SqlBatchTests, IClassFixture<PostgreSqlBatchFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    [Fact]
    public async Task ALostConnection_IsNoStatementsError() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var pid = await session.QueryValueAsync<int>($"SELECT pg_backend_pid()", Ct);
        await using (var other = NewSession()) await other.ExecuteAsync($"SELECT pg_terminate_backend({pid}, 5000)", Ct);
        var batch = session.CreateBatch();
        batch.QueryValue<int>($"SELECT 1");

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<NpgsqlException>();
        batch.Failed.Should().BeNull();
    }

    [Fact]
    public async Task ACancelledStatement_IsNamed() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        await session.QueryValueAsync<int>($"SELECT 1", Ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var batch = session.CreateBatch();
        batch.QueryValue<int>($"SELECT 1");
        var slow = batch.Execute($"SELECT pg_sleep(60)");

        var run = batch.RunAsync(cancellation.Token);
        cancellation.CancelAfter(200);
        var awaiting = () => run;

        await awaiting.Should().ThrowAsync<OperationCanceledException>();
        batch.Failed.Should().BeSameAs(slow);
        (await session.QueryValueAsync<int>($"SELECT 1", Ct)).Should().Be(1);
    }

    // One statement runs at a time, so this says more than one round trip can: whose value it was.
    [Fact]
    public async Task AValueTheDriverCannotBind_NamesItsStatement() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        batch.QueryValue<int>($"SELECT 1");
        var wrong = batch.Execute($"UPDATE batch_rows SET name = {new Version(1, 2)} WHERE run = {Run}");

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<Exception>();
        batch.Failed.Should().BeSameAs(wrong);
    }
}
