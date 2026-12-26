using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>A row of the statement batch tests; <see cref="Run"/> keeps the tests of a shared database apart.</summary>
[SqlRecord("batch_rows")]
public sealed partial record BatchRow {
    [SqlKey] public required Guid Id { get; init; }

    public required string Run { get; init; }

    public required string Name { get; init; }

    public required int Amount { get; init; }
}

/// <summary>Reads the name only: a mapper of the caller's.</summary>
internal sealed class BatchNameMapper : ISqlRowMapper<string> {
    public string Read(DbDataReader reader) {
        return "mapped " + reader.GetString(0);
    }

    public List<string> ReadAll(DbDataReader reader) {
        var names = new List<string>();
        while (reader.Read()) names.Add(Read(reader));
        return names;
    }

    public async Task<List<string>> ReadAllAsync(DbDataReader reader, CancellationToken cancellationToken = default) {
        var names = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) names.Add(Read(reader));
        return names;
    }

    public async IAsyncEnumerable<string> ReadAllStreamAsync(DbDataReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
        while (await reader.ReadAsync(cancellationToken)) yield return Read(reader);
    }

    public void BindParameters(DbCommand command, string row) {
        throw new NotSupportedException();
    }
}

/// <summary>
/// The acceptance scenarios of spec 0103 (several statements in one round trip) that hold on every supported database,
/// run by a derived class per database.
/// </summary>
public abstract partial class SqlBatchTests {
    internal const string Schema =
        """
        CREATE TABLE batch_rows (
            id uuid PRIMARY KEY,
            run text NOT NULL,
            name text NOT NULL,
            amount int NOT NULL
        );
        CREATE UNIQUE INDEX ux_batch_rows_name ON batch_rows (run, name);
        """;

    private protected readonly string Run = Guid.CreateVersion7().ToString("N");

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    private protected SqlStatement InsertRow(string name, int amount) {
        return new SqlStatement(
            $"INSERT INTO batch_rows (id, run, name, amount) VALUES ({Guid.CreateVersion7()}, {Run}, {name}, {amount})");
    }

    private protected async Task SeedAsync(params string[] names) {
        await using var session = NewSession();
        for (var i = 0; i < names.Length; i++) await session.ExecuteAsync(InsertRow(names[i], i + 1), Ct);
    }

    // The names stored for this test, read by a session of its own.
    private protected async Task<List<string>> StoredAsync() {
        await using var session = NewSession();
        return await session.QueryValuesAsync<string>($"SELECT name FROM batch_rows WHERE run = {Run} ORDER BY name", Ct);
    }

    // ---- Results (FR-001 to FR-005, FR-008) -----------------------------------------------------------

    [Fact]
    public async Task EveryRead_AnswersWhatTheSessionsMethodAnswers() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b", "c");
        await using var session = NewSession();
        var rows = new SqlStatement($"{BatchRow.Select} WHERE run = {Run} ORDER BY name");
        var none = new SqlStatement($"{BatchRow.Select} WHERE run = {"none"}");
        var one = new SqlStatement($"{BatchRow.Select} WHERE run = {Run} AND name = {"b"}");
        var count = new SqlStatement($"SELECT count(*) FROM batch_rows WHERE run = {Run}");
        var missing = new SqlStatement($"SELECT amount FROM batch_rows WHERE run = {"none"}");
        var names = new SqlStatement($"SELECT name FROM batch_rows WHERE run = {Run} ORDER BY name");
        var mapper = new BatchNameMapper();

        var batch = session.CreateBatch();
        var query = batch.Query<BatchRow>(rows);
        var queryNone = batch.Query<BatchRow>(none);
        var first = batch.QueryFirstOrDefault<BatchRow>(rows);
        var firstNone = batch.QueryFirstOrDefault<BatchRow>(none);
        var single = batch.QuerySingleOrDefault<BatchRow>(one);
        var singleNone = batch.QuerySingleOrDefault<BatchRow>(none);
        var value = batch.QueryValue<long>(count);
        var valueNone = batch.QueryValueOrDefault<int?>(missing);
        var values = batch.QueryValues<string>(names);
        var mapped = batch.Query(mapper, names);
        var mappedFirst = batch.QueryFirstOrDefault(mapper, names);
        await batch.RunAsync(Ct);

        query.Value.Should().Equal(await session.QueryAsync<BatchRow>(rows, Ct)).And.HaveCount(3);
        queryNone.Value.Should().BeEmpty();
        first.Value.Should().Be(await session.QueryFirstOrDefaultAsync<BatchRow>(rows, Ct)).And.NotBeNull();
        firstNone.Value.Should().BeNull();
        single.Value.Should().Be(await session.QuerySingleOrDefaultAsync<BatchRow>(one, Ct)).And.NotBeNull();
        singleNone.Value.Should().BeNull();
        value.Value.Should().Be(3);
        valueNone.Value.Should().BeNull();
        values.Value.Should().Equal("a", "b", "c");
        mapped.Value.Should().Equal("mapped a", "mapped b", "mapped c");
        mappedFirst.Value.Should().Be("mapped a");
        batch.Failed.Should().BeNull();
    }

    [Fact]
    public async Task InterpolatedStatements_BindTheirValues_AndSeeWhatTheOnesBeforeWrote() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        const string hostile = "x'; DROP TABLE batch_rows; --";
        string[] both = ["a", hostile];

        var batch = session.CreateBatch();
        var before = batch.QueryValue<long>($"SELECT count(*) FROM batch_rows WHERE run = {Run}");
        var inserted = batch.Execute(
            $"INSERT INTO batch_rows (id, run, name, amount) VALUES ({Guid.CreateVersion7()}, {Run}, {hostile}, {1})");
        var second = batch.Execute(InsertRow("a", 2));
        var changed = batch.Execute($"UPDATE batch_rows SET amount = amount + {10} WHERE run = {Run} AND name IN {both}");
        var returned = batch.QueryValues<int>(
            $"UPDATE batch_rows SET amount = amount + 1 WHERE run = {Run} AND name = {hostile} RETURNING amount");
        var ignored = batch.Execute($"UPDATE batch_rows SET amount = amount WHERE run = {Run} RETURNING amount");
        var missed = batch.Execute($"DELETE FROM batch_rows WHERE run = {"none"}");
        var after = batch.Query<BatchRow>($"{BatchRow.Select} WHERE run = {Run} ORDER BY name DESC");
        await batch.RunAsync(Ct);

        before.Value.Should().Be(0);
        inserted.Value.Should().Be(1);
        second.Value.Should().Be(1);
        changed.Value.Should().Be(2);
        returned.Value.Should().Equal(12);
        ignored.Value.Should().Be(2);
        missed.Value.Should().Be(0);
        after.Value.Select(row => (row.Name, row.Amount)).Should().Equal((hostile, 12), ("a", 12));
    }

    // A write whose RETURNING has no row still answers a result, an empty one, which is its own and nobody else's.
    [Fact]
    public async Task AWriteThatMatchesNoRow_AnswersItsOwnEmptyResult_WhereverItStands() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b");
        await using var session = NewSession();
        var update = new SqlStatement($"UPDATE batch_rows SET amount = 9 WHERE run = {"none"} RETURNING amount");
        var insert = new SqlStatement(
            $"""
             INSERT INTO batch_rows (id, run, name, amount) VALUES ({Guid.CreateVersion7()}, {Run}, 'a', 5)
             ON CONFLICT (run, name) DO NOTHING RETURNING name
             """);

        var batch = session.CreateBatch();
        var first = batch.QueryValueOrDefault<int?>(update);
        var ignored = batch.Execute(update);
        var a = batch.QueryValues<string>($"SELECT name FROM batch_rows WHERE run = {Run} AND amount = 1");
        var inserted = batch.QueryFirstOrDefault(new BatchNameMapper(), insert);
        var b = batch.QueryValues<string>($"SELECT name FROM batch_rows WHERE run = {Run} AND amount = 2");
        var ignoredBeforeAWrite = batch.Execute(update);
        var changed = batch.Execute($"UPDATE batch_rows SET amount = amount WHERE run = {Run} RETURNING amount");
        var last = batch.QueryValues<int>(update);
        await batch.RunAsync(Ct);

        first.Value.Should().Be(await session.QueryValueOrDefaultAsync<int?>(update, Ct)).And.BeNull();
        ignored.Value.Should().Be(0);
        a.Value.Should().Equal("a");
        inserted.Value.Should().BeNull();
        b.Value.Should().Equal("b");
        ignoredBeforeAWrite.Value.Should().Be(0);
        changed.Value.Should().Be(2);
        last.Value.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStatementAddedUnderACondition_LeavesTheOtherResultsAsTheyAre(bool added) {
        SkipUnlessAvailable();
        await SeedAsync("a", "b");
        await using var session = NewSession();

        var batch = session.CreateBatch();
        var first = batch.QueryValue<string>($"SELECT name FROM batch_rows WHERE run = {Run} AND amount = 1");
        var optional = added ? batch.QueryValue<long>($"SELECT count(*) FROM batch_rows WHERE run = {Run}") : null;
        var second = batch.QueryValue<string>($"SELECT name FROM batch_rows WHERE run = {Run} AND amount = 2");
        await batch.RunAsync(Ct);

        (first.Value, optional?.Value, second.Value).Should().Be(("a", added ? 2L : null, "b"));
    }

    [Fact]
    public async Task Execute_OfAStatementThatReturnsRows_IgnoresThem_WhereverItStands() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b");
        await using var session = NewSession();

        var batch = session.CreateBatch();
        batch.Execute($"SELECT name FROM batch_rows WHERE run = {Run}");
        var first = batch.QueryValue<string>($"SELECT name FROM batch_rows WHERE run = {Run} AND amount = 1");
        batch.Execute($"SELECT 1 AS server_version_num");
        batch.Execute($"SELECT name FROM batch_rows WHERE run = {"none"}");
        var second = batch.QueryValue<string>($"SELECT name FROM batch_rows WHERE run = {Run} AND amount = 2");
        batch.Execute($"SELECT name FROM batch_rows WHERE run = {Run}");
        await batch.RunAsync(Ct);

        first.Value.Should().Be("a");
        second.Value.Should().Be("b");
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL079",
        Justification = "The test is about a batch before it runs.")]
    public async Task AValue_BeforeTheRun_Throws_AndSaysTheBatchHasNotRun() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        var value = batch.QueryValue<int>($"SELECT 1");

        var read = () => value.Value;

        read.Should().Throw<InvalidOperationException>().WithMessage("*RunAsync*");
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL079",
        Justification = "The test is about a batch before it runs.")]
    public async Task AStatementThatCannotBeBuilt_ThrowsWhereItIsAdded() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        int[] empty = [];

        var emptyList = () => batch.Query<BatchRow>($"{BatchRow.Select} WHERE amount IN {empty}");
        var notReadable = () => batch.QueryValue<object>($"SELECT 1");

        emptyList.Should().Throw<InvalidOperationException>();
        notReadable.Should().Throw<NotSupportedException>();
    }

    // ---- Once (FR-007) --------------------------------------------------------------------------------

    // FR-032: the database answers nothing to such a text, so the answers after it could not be told apart.
    [Fact]
    public async Task ATextWithoutAStatement_IsRefusedWhereItIsAdded() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        Action[] refused = [
            () => batch.Execute($""), () => batch.Execute($" ; \n;"), () => batch.Execute($"-- nothing"),
            () => batch.QueryValue<int>($"-- one\n  -- two\n"), () => batch.Execute($"/* a * / b */ ;"),
            () => batch.Execute($"/* never closed")
        ];
        foreach (var add in refused) add.Should().Throw<ArgumentException>().WithMessage("*no statement*");

        var one = batch.QueryValue<int>($"-- first\nSELECT 1");
        var two = batch.QueryValue<int>($"/* a / * b */ SELECT 2 /* c */");
        await batch.RunAsync(Ct);

        one.Value.Should().Be(1);
        two.Value.Should().Be(2);
    }

    [Fact]
    public async Task ABatch_RunsOnce_AndTakesNoStatementAfterwards() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        batch.QueryValue<int>($"SELECT 1");
        await batch.RunAsync(Ct);

        var again = () => batch.RunAsync(Ct);
        var add = () => batch.QueryValue<int>($"SELECT 2");

        await again.Should().ThrowAsync<InvalidOperationException>();
        add.Should().Throw<InvalidOperationException>();
    }

    // ---- Reads without rows (FR-009) ------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AReadOfAStatementWithoutRows_Fails_AndNoResultHoldsAnothersAnswer(int position) {
        SkipUnlessAvailable();
        await SeedAsync("a");
        await using var session = NewSession();
        var batch = session.CreateBatch();
        SqlBatchResult<List<int>>? wrong = null;
        for (var i = 0; i < 3; i++)
            if (i == position)
                wrong = batch.QueryValues<int>($"UPDATE batch_rows SET amount = 5 WHERE run = {Run}");
            else
                batch.QueryValues<int>($"SELECT amount FROM batch_rows WHERE run = {Run}");

        var run = () => batch.RunAsync(Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*Execute*tatement {position + 1}*");
        batch.Failed.Should().BeSameAs(wrong);
    }

    // ---- Transactions (FR-011, FR-012) ----------------------------------------------------------------

    [Fact]
    public async Task InAUnitOfWork_TheBatchCommitsAndRollsBackWithIt() {
        SkipUnlessAvailable();
        await using (var session = NewSession()) {
            IUnitOfWork unitOfWork = session;
            await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var batch = session.CreateBatch();
            batch.Execute(InsertRow("gone", 1));
            await batch.RunAsync(Ct);
            (await session.QueryValueAsync<long>($"SELECT count(*) FROM batch_rows WHERE run = {Run}", Ct)).Should().Be(1);
        }

        (await StoredAsync()).Should().BeEmpty();

        await using (var session = NewSession()) {
            IUnitOfWork unitOfWork = session;
            await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var batch = session.CreateBatch();
            batch.Execute(InsertRow("kept", 1));
            await batch.RunAsync(Ct);
            await scope.CommitAsync(Ct);
        }

        (await StoredAsync()).Should().Equal("kept");
    }

    [Fact]
    public async Task OutsideATransaction_AFailingLastStatement_TakesEveryWriteBack() {
        SkipUnlessAvailable();
        await SeedAsync("taken");
        await using var session = NewSession();
        var batch = session.CreateBatch();
        var first = batch.Execute(InsertRow("a", 1));
        batch.Execute(InsertRow("b", 2));
        var last = batch.Execute(InsertRow("taken", 3));

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<DbException>();
        batch.Failed.Should().BeSameAs(last);
        var read = () => first.Value;
        read.Should().Throw<InvalidOperationException>().WithMessage("*tatement 3*")
            .WithInnerException<DbException>();
        (await StoredAsync()).Should().Equal("taken");
        // The session goes on.
        (await session.QueryValueAsync<int>($"SELECT 1", Ct)).Should().Be(1);
    }

    // ---- Errors (FR-014 to FR-016) --------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AFailure_IsTheStatementsOwnException_AndNamesItsResult(int position) {
        SkipUnlessAvailable();
        await SeedAsync("taken");
        await using var session = NewSession();
        var alone = async () => await session.ExecuteAsync(InsertRow("taken", 1), Ct);
        var expected = (await alone.Should().ThrowAsync<DbException>()).Which;

        var batch = session.CreateBatch();
        var results = new List<SqlBatchResult>();
        for (var i = 0; i < 3; i++) results.Add(batch.Execute(InsertRow(i == position ? "taken" : "n" + i, i)));
        var run = () => batch.RunAsync(Ct);
        var actual = (await run.Should().ThrowAsync<DbException>()).Which;

        actual.Should().BeOfType(expected.GetType());
        actual.SqlState.Should().Be(expected.SqlState);
        actual.ErrorCode.Should().Be(expected.ErrorCode);
        batch.Failed.Should().BeSameAs(results[position]);
        batch.Failed!.Position.Should().Be(position + 1);
    }

    [Fact]
    public async Task ASingleRowRead_ThatFindsTwo_NamesTheStatement_WithoutAValue() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b");
        await using var session = NewSession();
        var batch = session.CreateBatch();
        batch.QueryValue<int>($"SELECT 1");
        var two = batch.QuerySingleOrDefault<BatchRow>($"{BatchRow.Select} WHERE run = {Run}");
        batch.QueryValue<int>($"SELECT 3");

        var run = () => batch.RunAsync(Ct);

        var error = (await run.Should().ThrowAsync<InvalidOperationException>()).Which;
        error.Message.Should().Contain("more than one row").And.Contain("tatement 2").And.Contain("FROM batch_rows")
            .And.NotContain(Run);
        two.ToString().Should().Contain("2").And.Contain("FROM batch_rows").And.NotContain(Run);
        batch.Failed.Should().BeSameAs(two);
        (await session.QueryValueAsync<int>($"SELECT 1", Ct)).Should().Be(1);
    }

    // ---- Cancellation (FR-017) and listeners (FR-019) --------------------------------------------------

    [Fact]
    public async Task ACancelledToken_ThrowsAndWritesNothing() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        await session.QueryValueAsync<int>($"SELECT 1", Ct);
        var batch = session.CreateBatch();
        batch.Execute(InsertRow("a", 1));

        var run = () => batch.RunAsync(new CancellationToken(true));

        await run.Should().ThrowAsync<OperationCanceledException>();
        batch.Failed.Should().BeNull();
        (await StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AListener_SeesEachStatementOnce_InOrder_BeforeAnyIsSent() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var connection = await session.GetConnectionAsync(Ct);
        var seen = new BatchListener(connection);
        var batch = session.CreateBatch();
        batch.Execute($"SELECT {Run}");
        batch.QueryValue<int>($"SELECT {7}");
        batch.Execute($"INSERT INTO nowhere VALUES ({1})");

        using (SqlCommandListeners.Add(seen)) {
            var run = () => batch.RunAsync(Ct);
            await run.Should().ThrowAsync<DbException>();
        }

        seen.Commands.Should().Equal(
            $"SELECT @p0 [{Run}]", "SELECT @p0 [7]", "INSERT INTO nowhere VALUES (@p0) [1]");
    }

    private sealed class BatchListener(DbConnection connection) : ISqlCommandListener {
        public List<string> Commands { get; } = [];

        public void OnCommand(DbCommand command) {
            // The list of listeners is the process's: other tests' commands run on other connections.
            if (!ReferenceEquals(command.Connection, connection)) return;

            Commands.Add(command.CommandText + " ["
                + string.Join(", ", command.Parameters.Cast<DbParameter>().Select(p => p.Value)) + "]");
        }
    }
}
