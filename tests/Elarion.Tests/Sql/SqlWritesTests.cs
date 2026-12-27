using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0040 (SQL tier writes and rows) that hold on every supported database, run by a
/// derived class per database.
/// </summary>
public abstract class SqlWritesTests {
    /// <summary>The tables of the write records, in a dialect both databases accept.</summary>
    internal const string Schema =
        """
        CREATE TABLE write_clients (
            id uuid PRIMARY KEY,
            email text NOT NULL,
            handle text NOT NULL,
            name text NOT NULL,
            version int NOT NULL
        );
        CREATE UNIQUE INDEX ux_write_clients_email ON write_clients (email);
        CREATE UNIQUE INDEX ux_write_clients_handle ON write_clients (lower(handle));

        CREATE TABLE write_tags (
            code text PRIMARY KEY,
            label text NOT NULL
        );
        CREATE UNIQUE INDEX ux_write_tags_label ON write_tags (label);

        CREATE TABLE write_settings (
            name text PRIMARY KEY,
            value text NOT NULL
        );

        CREATE TABLE write_copies (
            id uuid PRIMARY KEY,
            name text NOT NULL,
            source text NOT NULL DEFAULT 'db'
        );

        CREATE TABLE write_seats (
            row_name text NOT NULL,
            number int NOT NULL,
            label text NOT NULL,
            PRIMARY KEY (row_name, number)
        );
        """;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    private static WriteClient NewClient(string email, string handle) {
        return new WriteClient { Id = Guid.CreateVersion7(), Email = email, Handle = handle, Name = "Client " + handle };
    }

    private static object Case<T, TError1, TError2>(Result<T, TError1, TError2> result)
        where TError1 : IDeclaredError<TError1>
        where TError2 : IDeclaredError<TError2> {
        return ((Result<T, TError1, TError2>.IUnionMembers)result).Value!;
    }

    private static object Case<T, TError1>(Result<T, TError1> result) where TError1 : IDeclaredError<TError1> {
        return ((Result<T, TError1>.IUnionMembers)result).Value!;
    }

    // The tables are shared by the tests of a class on PostgreSQL: a count names the rows of its own test.
    private async Task<int> CountAsync<TRecord>(SqlStatement table, SqlColumn<TRecord> column, string[] values) {
        await using var session = NewSession();
        var count = 0;
        foreach (var value in values)
            count += (int)await session.QueryValueAsync<long>($"SELECT count(*) FROM {table} WHERE {column} = {value}", Ct);
        return count;
    }

    // ---- Unique constraints as declared errors (FR-001 to FR-006) -------------------------------------

    [Fact]
    public async Task Insert_ViolatingAMappedIndexInATransaction_AnswersTheErrorFromTheRow_AndTheTransactionGoesOn() {
        SkipUnlessAvailable();
        var first = NewClient("ann@example.com", "ann");
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using (var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            var stored = await session.InsertAsync(first, Ct);
            stored.IsSuccess.Should().BeTrue();

            var taken = await session.InsertAsync(NewClient("ann@example.com", "other"), Ct);
            taken.IsSuccess.Should().BeFalse();
            Case(taken).Should().Be(new WriteClientEmailTaken("ann@example.com"));

            // The transaction is usable after the answered violation: the next write and the commit succeed.
            (await session.InsertAsync(NewClient("bob@example.com", "bob"), Ct)).IsSuccess.Should().BeTrue();
            await scope.CommitAsync(Ct);
        }

        (await CountAsync(WriteClient.Table, WriteClient.SqlColumns.Email, ["ann@example.com", "bob@example.com"]))
            .Should().Be(2);
    }

    [Fact]
    public async Task Insert_ViolatingAnIndexOverAnExpression_AnswersItsError() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        (await session.InsertAsync(NewClient("cid@example.com", "Cid"), Ct)).IsSuccess.Should().BeTrue();

        var taken = await session.InsertAsync(NewClient("other@example.com", "CID"), Ct);

        Case(taken).Should().Be(new WriteClientHandleTaken { Handle = "CID" });
    }

    [Fact]
    public async Task Insert_ViolatingAConstraintItDoesNotMap_StillThrows() {
        SkipUnlessAvailable();
        var client = NewClient("dee@example.com", "dee");
        await using var session = NewSession();
        await session.InsertAsync(client, Ct);

        var again = async () => await session.InsertAsync(client with { Email = "dee2@example.com", Handle = "dee2" }, Ct);

        await again.Should().ThrowAsync<DbException>();
    }

    [Fact]
    public async Task UpdateRow_ViolatingAMappedIndex_AnswersTheError_AndLeavesTheStoredRow() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        await session.InsertAsync(NewClient("eve@example.com", "eve"), Ct);
        var fay = (await session.InsertAsync(NewClient("fay@example.com", "fay"), Ct)).Value;

        var taken = await session.UpdateAsync(fay with { Email = "eve@example.com" }, Ct);

        Case(taken).Should().Be(new WriteClientEmailTaken("eve@example.com"));
        (await session.FindAsync(WriteClient.ByKey(fay.Id), Ct))!.Email.Should().Be("fay@example.com");
        var renamed = await session.UpdateAsync(fay with { Name = "Fay" }, Ct);
        renamed.IsSuccess.Should().BeTrue();
        renamed.Value.Version.Should().Be(fay.Version + 1);
    }

    [Fact]
    public async Task UpdateRow_OfAChangedRow_StillAnswersTheConflict() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var gus = (await session.InsertAsync(NewClient("gus@example.com", "gus"), Ct)).Value;
        (await session.UpdateAsync(gus with { Name = "Gus" }, Ct)).IsSuccess.Should().BeTrue();

        var stale = await session.UpdateAsync(gus with { Name = "Stale" }, Ct);

        Case(stale).Should().BeOfType<AppError>().Which.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
    }

    [Fact]
    public async Task UpsertAndOverwrite_ViolatingAMappedIndex_AnswerTheError() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        (await session.UpsertAsync(new WriteTag { Code = "a", Label = "Alpha" }, Ct)).IsSuccess.Should().BeTrue();
        (await session.UpsertAsync(new WriteTag { Code = "b", Label = "Beta" }, Ct)).IsSuccess.Should().BeTrue();

        var upsert = await session.UpsertAsync(new WriteTag { Code = "c", Label = "Alpha" }, Ct);
        var overwrite = await session.OverwriteAsync(new WriteTag { Code = "b", Label = "Alpha" }, Ct);

        Case(upsert).Should().Be(new WriteTagLabelTaken("c", "Alpha"));
        Case(overwrite).Should().Be(new WriteTagLabelTaken("b", "Alpha"));
        (await session.FindAsync(WriteTag.ByKey("b"), Ct))!.Label.Should().Be("Beta");
    }

    [Fact]
    public async Task InsertOrGet_InsertsANewRow_AndReturnsTheStoredOneForAKeyThatExists() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        var inserted = await session.InsertOrGetAsync(new WriteSetting { Name = "theme", Value = "dark" }, Ct);
        var existing = await session.InsertOrGetAsync(new WriteSetting { Name = "theme", Value = "light" }, Ct);

        inserted.Should().Be(new SqlInsertOrGet<WriteSetting>(new WriteSetting { Name = "theme", Value = "dark" }, true));
        existing.Should().Be(new SqlInsertOrGet<WriteSetting>(new WriteSetting { Name = "theme", Value = "dark" }, false));
        (await CountAsync(WriteSetting.Table, WriteSetting.SqlColumns.Name, ["theme"])).Should().Be(1);
    }

    [Fact]
    public async Task InsertOrGet_OfARecordWithAMappedIndex_AnswersItsViolation_AndGetsByKey() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);

        var inserted = await session.InsertOrGetAsync(new WriteTag { Code = "x", Label = "Ex" }, Ct);
        var existing = await session.InsertOrGetAsync(new WriteTag { Code = "x", Label = "Other" }, Ct);
        var taken = await session.InsertOrGetAsync(new WriteTag { Code = "y", Label = "Ex" }, Ct);

        inserted.Value.Inserted.Should().BeTrue();
        existing.Value.Should().Be(new SqlInsertOrGet<WriteTag>(new WriteTag { Code = "x", Label = "Ex" }, false));
        Case(taken).Should().Be(new WriteTagLabelTaken("y", "Ex"));
        await scope.CommitAsync(Ct);
    }

    // ---- Binary COPY (FR-008 to FR-010) ------------------------------------------------------------------

    private static WriteCopy[] NewCopies(string prefix, int count) {
        return [.. Enumerable.Range(0, count).Select(i => new WriteCopy { Id = Guid.CreateVersion7(), Name = prefix + i })];
    }

    private async Task<int> CopiesNamedAsync(string prefix) {
        await using var session = NewSession();
        var rows = await session.QueryAsync<WriteCopy>(
            $"{WriteCopy.Select} WHERE name LIKE {prefix + "%"}", Ct);
        rows.Should().OnlyContain(row => row.Source == "db");
        return rows.Count;
    }

    [Fact]
    public async Task CopyIn_WritesEveryRow_AndLeavesAGeneratedColumnToTheDatabase() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        var written = await session.CopyInAsync(NewCopies("plain-", 250), Ct);

        written.Should().Be(250);
        (await CopiesNamedAsync("plain-")).Should().Be(250);
    }

    [Fact]
    public async Task CopyIn_InsideAUnitOfWork_JoinsItsTransaction() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using (await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            (await session.CopyInAsync(NewCopies("rolled-", 3), Ct)).Should().Be(3);
            (await CountInSessionAsync(session, "rolled-%")).Should().Be(3);
            // Disposed without a commit: the copy is rolled back with the rest of the unit of work.
        }

        (await CopiesNamedAsync("rolled-")).Should().Be(0);
    }

    [Fact]
    public async Task CopyIn_ARowViolatingAConstraint_FailsTheWholeCopy() {
        SkipUnlessAvailable();
        var rows = NewCopies("dup-", 3);
        await using var session = NewSession();

        var copy = async () => await session.CopyInAsync([.. rows, rows[0]], Ct);

        await copy.Should().ThrowAsync<DbException>();
        (await CopiesNamedAsync("dup-")).Should().Be(0);
    }

    // ---- Insert many rows (ADR-0179) ----------------------------------------------------------------------

    public static TheoryData<int, string> ChunkBoundaries => new() {
        { 1, "array" },
        { SqlWriteExtensions.ArrayChunkRows, "array" },
        { SqlWriteExtensions.ArrayChunkRows + 1, "list" },
        { SqlWriteExtensions.BatchChunkRows + 1, "sequence" },
        { 2 * SqlWriteExtensions.ArrayChunkRows + 1, "sequence" }
    };

    [Theory]
    [MemberData(nameof(ChunkBoundaries))]
    public async Task InsertMany_EveryRowAcrossChunks_IsWritten_AndAGeneratedColumnIsLeftToTheDatabase(int count, string source) {
        SkipUnlessAvailable();
        var prefix = $"many-{source}-{count}-";
        var copies = NewCopies(prefix, count);
        IEnumerable<WriteCopy> rows = source switch {
            "array" => copies,
            "list" => copies.ToList(),
            _ => copies.Select(static row => row)
        };
        await using var session = NewSession();

        var written = await session.InsertManyAsync(rows, cancellationToken: Ct);

        written.Should().Be(count);
        (await CopiesNamedAsync(prefix)).Should().Be(count);
    }

    [Fact]
    public async Task InsertMany_NoRow_SendsNothing_AndAnswersZero() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        (await session.InsertManyAsync(Array.Empty<WriteCopy>(), cancellationToken: Ct)).Should().Be(0);
        (await session.InsertManyAsync(Enumerable.Empty<WriteCopy>(), " ON CONFLICT DO NOTHING", Ct)).Should().Be(0);
    }

    [Fact]
    public async Task InsertMany_TakesTheCancellationTokenAfterTheRows_AndHonorsIt() {
        SkipUnlessAvailable();
        await using (var session = NewSession())
            (await session.InsertManyAsync(NewCopies("many-ct-", 2), Ct)).Should().Be(2);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await using var other = NewSession();
        var insert = async () => await other.InsertManyAsync(NewCopies("many-ct-cancelled-", 2), cancelled.Token);

        await insert.Should().ThrowAsync<OperationCanceledException>();
        (await CopiesNamedAsync("many-ct-")).Should().Be(2);
    }

    [Fact]
    public async Task InsertMany_ARowViolatingAConstraintInTheLastChunk_WritesNoRow() {
        SkipUnlessAvailable();
        var rows = NewCopies("many-dup-", SqlWriteExtensions.ArrayChunkRows + 10);
        await using var session = NewSession();

        var insert = async () => await session.InsertManyAsync(rows.Select(static row => row).Append(rows[0]), cancellationToken: Ct);

        await insert.Should().ThrowAsync<DbException>();
        (await CopiesNamedAsync("many-dup-")).Should().Be(0);
    }

    [Fact]
    public async Task InsertMany_InsideAUnitOfWork_JoinsItsTransaction() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using (await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            (await session.InsertManyAsync(NewCopies("many-rolled-", 3), cancellationToken: Ct)).Should().Be(3);
            (await CountInSessionAsync(session, "many-rolled-%")).Should().Be(3);
            // Disposed without a commit: the insert is rolled back with the rest of the unit of work.
        }

        (await CopiesNamedAsync("many-rolled-")).Should().Be(0);
    }

    [Fact]
    public async Task InsertMany_OnConflictDoNothing_SkipsAStoredKeyAndAKeyGivenTwice() {
        SkipUnlessAvailable();
        var stored = NewCopies("many-skip-", 1)[0];
        var fresh = NewCopies("many-skip-", 2);
        await using var session = NewSession();
        await session.InsertAsync(stored, Ct);

        var written = await session.InsertManyAsync(
            [stored with { Name = "many-skip-again" }, fresh[0], fresh[1], fresh[1] with { Name = "many-skip-twice" }],
            " ON CONFLICT DO NOTHING", Ct);

        written.Should().Be(2);
        (await CopiesNamedAsync("many-skip-")).Should().Be(3);
        (await session.FindAsync(WriteCopy.ByKey(fresh[1].Id), Ct))!.Name.Should().Be(fresh[1].Name);
    }

    [Fact]
    public async Task InsertMany_OnConflictDoUpdate_AppliesToEachRowInTurn() {
        // A DO UPDATE suffix keeps one insert per row: the second row with a key updates the row the first inserted,
        // where one statement over every row would fail on a row it affects twice.
        SkipUnlessAvailable();
        await using var session = NewSession();

        var written = await session.InsertManyAsync(
            [
                new WriteSetting { Name = "many-upsert-a", Value = "1" },
                new WriteSetting { Name = "many-upsert-b", Value = "1" },
                new WriteSetting { Name = "many-upsert-a", Value = "2" }
            ],
            " ON CONFLICT (name) DO UPDATE SET value = excluded.value", Ct);

        written.Should().Be(3);
        (await session.FindAsync(WriteSetting.ByKey("many-upsert-a"), Ct))!.Value.Should().Be("2");
        (await session.FindAsync(WriteSetting.ByKey("many-upsert-b"), Ct))!.Value.Should().Be("1");
    }

    // ---- Copy a stream (spec 0091, FR-019 to FR-024; spec 0140, FR-001) -------------------------------------

    /// <summary>The rows as a stream that suspends, and then fails when <paramref name="failure"/> is given.</summary>
    protected static async IAsyncEnumerable<T> StreamAsync<T>(IEnumerable<T> rows, Exception? failure = null) {
        foreach (var row in rows) {
            await Task.Yield();
            yield return row;
        }

        if (failure is not null) throw failure;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(SqlWriteExtensions.ArrayChunkRows + 1)]
    public async Task CopyIn_AStream_WritesEveryRow(int count) {
        SkipUnlessAvailable();
        var prefix = $"stream-{count}-";
        await using var session = NewSession();

        (await session.CopyInAsync(StreamAsync(NewCopies(prefix, count)), Ct)).Should().Be(count);

        (await CopiesNamedAsync(prefix)).Should().Be(count);
    }

    [Fact]
    public async Task ManyRows_AStreamWithoutARow_NeverAsksForTheConnection() {
        // No database behind this session: asking for its connection throws.
        await using var session = new SqlSession(new NoDatabase());

        (await session.CopyInAsync(StreamAsync(Array.Empty<WriteCopy>()), Ct)).Should().Be(0);
        (await session.UpsertManyAsync(StreamAsync(Array.Empty<WriteSetting>()), Ct)).Should().Be(0);
        (await session.UpsertManyAsync(StreamAsync(Array.Empty<WriteSetting>()), $"ON CONFLICT DO NOTHING", Ct)).Should().Be(0);
        (await session.UpsertManyAsync(Array.Empty<WriteSetting>(), Ct)).Should().Be(0);
    }

    private sealed class NoDatabase : ISqlDatabase {
        public DbDataSource GetDataSource() {
            throw new InvalidOperationException("The session asked for a connection.");
        }
    }

    [Fact]
    public async Task CopyIn_AStreamThatThrows_ThrowsItsException_WritesNoRow_AndTheSessionGoesOn() {
        SkipUnlessAvailable();
        var failure = new InvalidDataException("line 1001");
        await using var session = NewSession();

        var copy = async () => await session.CopyInAsync(StreamAsync(NewCopies("broken-", 1_000), failure), Ct);

        (await copy.Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(failure);
        (await session.QueryValueAsync<long>($"SELECT count(*) FROM {WriteCopy.Table} WHERE name LIKE 'broken-%'", Ct))
            .Should().Be(0);
    }

    [Fact]
    public async Task CopyIn_AStreamWhoseTokenIsCancelled_StopsReading_AndWritesNoRow() {
        SkipUnlessAvailable();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var read = 0;
        await using var session = NewSession();

        var copy = async () => await session.CopyInAsync(CancelAsync(), cancellation.Token);

        await copy.Should().ThrowAsync<OperationCanceledException>();
        read.Should().BeLessThan(200);
        (await CopiesNamedAsync("cancelled-")).Should().Be(0);

        async IAsyncEnumerable<WriteCopy> CancelAsync() {
            foreach (var row in NewCopies("cancelled-", 10_000)) {
                if (++read == 100) await cancellation.CancelAsync();
                yield return row;
            }
        }
    }

    // ---- Upsert many rows by key (spec 0140, FR-002 to FR-007, FR-011) ------------------------------------------

    private static WriteSetting[] Settings(string prefix, params (string Name, string Value)[] settings) {
        return [.. settings.Select(s => new WriteSetting { Name = prefix + s.Name, Value = s.Value })];
    }

    private async Task<string[]> ValuesAsync(string prefix) {
        await using var session = NewSession();
        return [
            .. (await session.QueryAsync<WriteSetting>(
                    $"{WriteSetting.Select} WHERE name LIKE {prefix + "%"} ORDER BY name", Ct))
                .Select(row => row.Name[prefix.Length..] + "=" + row.Value)
        ];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertMany_InsertsNewKeys_UpdatesStoredOnes_AndAnswersBoth(bool stream) {
        SkipUnlessAvailable();
        var prefix = stream ? "ups-" : "upl-";
        await using var session = NewSession();
        await session.InsertManyAsync(Settings(prefix, ("a", "1"), ("b", "1")), Ct);
        var rows = Settings(prefix, ("c", "2"), ("b", "2"));

        var written = stream
            ? await session.UpsertManyAsync(StreamAsync(rows), Ct)
            : await session.UpsertManyAsync(rows, Ct);

        written.Should().Be(2);
        (await ValuesAsync(prefix)).Should().Equal("a=1", "b=2", "c=2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertMany_MoreRowsThanOneInsertChunk_WritesThemAll(bool stream) {
        SkipUnlessAvailable();
        var prefix = stream ? "upms-" : "upml-";
        var rows = Enumerable.Range(0, SqlWriteExtensions.ArrayChunkRows + 1)
            .Select(i => new WriteSetting { Name = prefix + i, Value = "new" }).ToArray();
        await using var session = NewSession();
        await session.InsertManyAsync(rows.Where((_, i) => i % 2 == 0).Select(row => row with { Value = "old" }), Ct);

        var written = stream
            ? await session.UpsertManyAsync(StreamAsync(rows), Ct)
            : await session.UpsertManyAsync(rows.Reverse(), Ct);

        written.Should().Be(rows.Length);
        (await session.QueryValueAsync<long>(
                $"SELECT count(*) FROM {WriteSetting.Table} WHERE name LIKE {prefix + "%"} AND value = 'new'", Ct))
            .Should().Be(rows.Length);
    }

    [Fact]
    public async Task UpsertMany_AKeyGivenTwiceInAList_IsRefusedBeforeAnyStatement() {
        await using var session = new SqlSession(new NoDatabase());

        var upsert = async () => await session.UpsertManyAsync(Settings("", ("a", "1"), ("b", "1"), ("a", "2")), Ct);

        (await upsert.Should().ThrowAsync<ArgumentException>()).WithMessage("*position 2 is given twice*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertMany_AStreamThatYieldsAKeyTwice_IsRefused_AndStoresNothing(bool inUnitOfWork) {
        SkipUnlessAvailable();
        var prefix = inUnitOfWork ? "uptu-" : "upt-";
        await using var session = NewSession();
        await session.InsertManyAsync(Settings(prefix, ("a", "1")), Ct);
        var rows = StreamAsync(Settings(prefix, ("a", "2"), ("b", "2"), ("a", "3")));
        IUnitOfWork unitOfWork = session;
        await using (inUnitOfWork ? await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct) : null) {
            var upsert = async () => await session.UpsertManyAsync(rows, Ct);

            (await upsert.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("rows");
        }

        (await ValuesAsync(prefix)).Should().Equal("a=1");
    }

    [Fact]
    public async Task UpsertMany_AStreamThatThrows_StoresNothing_AndTheSessionGoesOn() {
        SkipUnlessAvailable();
        var failure = new InvalidDataException("line 3");
        await using var session = NewSession();

        var upsert = async () => await session.UpsertManyAsync(
            StreamAsync(Settings("upx-", ("a", "1"), ("b", "1")), failure), Ct);

        (await upsert.Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(failure);
        (await session.UpsertManyAsync(Settings("upx-", ("c", "1")), Ct)).Should().Be(1);
        (await ValuesAsync("upx-")).Should().Equal("c=1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertMany_ARowViolatingAnotherConstraint_Throws_AndStoresNone(bool stream) {
        SkipUnlessAvailable();
        var prefix = stream ? "upv-s-" : "upv-l-";
        await using var session = NewSession();
        await session.UpsertAsync(new WriteTag { Code = prefix + "a", Label = prefix + "A" }, Ct);
        WriteTag[] rows = [
            new() { Code = prefix + "b", Label = prefix + "B" }, new() { Code = prefix + "c", Label = prefix + "A" }
        ];

        var upsert = async () => stream
            ? await session.UpsertManyAsync(StreamAsync(rows), Ct)
            : await session.UpsertManyAsync(rows, Ct);

        await upsert.Should().ThrowAsync<DbException>();
        (await session.FindManyAsync(WriteTag.ByKeys([prefix + "a", prefix + "b", prefix + "c"]), Ct))
            .Select(row => row.Code).Should().Equal(prefix + "a");
    }

    [Fact]
    public async Task UpsertMany_InsideAUnitOfWork_JoinsItsTransaction() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using (await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            (await session.UpsertManyAsync(Settings("upr-", ("a", "1")), Ct)).Should().Be(1);
            (await session.UpsertManyAsync(StreamAsync(Settings("upr-", ("a", "2"), ("b", "2"))), Ct)).Should().Be(2);
            (await session.UpsertManyAsync(StreamAsync(Settings("upr-", ("b", "3"))), Ct)).Should().Be(1);
            (await session.FindAsync(WriteSetting.ByKey("upr-b"), Ct))!.Value.Should().Be("3");
            // Disposed without a commit: the upserts are rolled back with the rest of the unit of work.
        }

        (await ValuesAsync("upr-")).Should().BeEmpty();
    }

    [Fact]
    public async Task UpsertMany_ACompositeKeyAndAGeneratedColumn_AreWrittenAsUpsertWritesOneRow() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        WriteSeat Seat(int number, string label) => new() { Row = "upsert", Number = number, Label = label };
        (await session.UpsertManyAsync([Seat(2, "a"), Seat(1, "a")], Ct)).Should().Be(2);
        (await session.UpsertManyAsync([Seat(2, "b"), Seat(3, "b")], Ct)).Should().Be(2);

        (await session.QueryAsync<WriteSeat>($"{WriteSeat.Select} WHERE row_name = 'upsert' ORDER BY number", Ct))
            .Should().Equal(Seat(1, "a"), Seat(2, "b"), Seat(3, "b"));
        // Another test reads the whole table.
        await session.ExecuteAsync($"DELETE FROM {WriteSeat.Table} WHERE row_name = 'upsert'", Ct);

        var copy = NewCopies("upg-", 1)[0];
        (await session.UpsertManyAsync([copy with { Source = "not sent" }], Ct)).Should().Be(1);
        (await CopiesNamedAsync("upg-")).Should().Be(1);
    }

    [Fact]
    public async Task UpsertMany_AClauseWithoutOnConflict_IsRefusedBeforeAnyStatement() {
        await using var session = new SqlSession(new NoDatabase());

        var upsert = async () => await session.UpsertManyAsync(Settings("", ("a", "1")), $"DO NOTHING", Ct);

        await upsert.Should().ThrowAsync<ArgumentException>();
    }

    private static async Task<long> CountInSessionAsync(SqlSession session, string pattern) {
        return await session.QueryValueAsync<long>(
            $"SELECT count(*) FROM {WriteCopy.Table} WHERE name LIKE {pattern}", Ct);
    }

    // ---- Many rows by key (FR-011 to FR-013) ---------------------------------------------------------------

    [Fact]
    public async Task DeleteMany_DeletesTheRowsWithTheKeys_AndAKeyNoRowHasIsNoError() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        foreach (var name in new[] { "dm-a", "dm-b", "dm-c" })
            await session.InsertAsync(new WriteSetting { Name = name, Value = "v" }, Ct);

        var deleted = await session.DeleteManyAsync(WriteSetting.ByKeys(["dm-a", "dm-c", "dm-missing"]), Ct);

        deleted.Should().Be(2);
        (await session.FindManyAsync(WriteSetting.ByKeys(["dm-a", "dm-b", "dm-c"]), Ct))
            .Select(row => row.Name).Should().Equal("dm-b");
        (await session.DeleteManyAsync(WriteSetting.ByKeys([]), Ct)).Should().Be(0);
    }

    [Fact]
    public async Task ManyByKeys_KeysOfAnArrayAListOrASequence_FindUpdateAndDeleteTheSameRows() {
        // ADR-0179: the keys of an array or a list bind it as it is, those of another sequence a copy of it.
        SkipUnlessAvailable();
        await using var session = NewSession();
        foreach (var name in new[] { "kv-a", "kv-b", "kv-c" })
            await session.InsertAsync(new WriteSetting { Name = name, Value = "v" }, Ct);
        string[] array = ["kv-a", "kv-b", "kv-missing"];
        List<string> list = [.. array];

        (await session.FindManyAsync(WriteSetting.ByKeys(array), Ct)).Select(row => row.Name).Should().Equal("kv-a", "kv-b");
        (await session.UpdateManyAsync(WriteSetting.ByKeys(list), WriteSetting.Set.Value("w"))).Should().Be(2);
        (await session.FindManyAsync(WriteSetting.ByKeys(list.Select(static name => name)), Ct))
            .Select(row => row.Value).Should().Equal("w", "w");
        (await session.DeleteManyAsync(WriteSetting.ByKeys(array.Where(static name => name != "kv-b")), Ct)).Should().Be(1);
        (await session.FindManyAsync(WriteSetting.ByKeys(["kv-a", "kv-b", "kv-c"]), Ct))
            .Select(row => row.Name).Should().Equal("kv-b", "kv-c");
    }

    [Fact]
    public async Task UpdateManyByKeys_AssignsTheValues_AndIncrementsTheVersion() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var ann = (await session.InsertAsync(NewClient("um-ann@example.com", "um-ann"), Ct)).Value;
        var bob = (await session.InsertAsync(NewClient("um-bob@example.com", "um-bob"), Ct)).Value;
        var cid = (await session.InsertAsync(NewClient("um-cid@example.com", "um-cid"), Ct)).Value;

        var changed = await session.UpdateManyAsync(WriteClient.ByKeys([ann.Id, bob.Id]), WriteClient.Set.Name("Renamed"));

        changed.Should().Be(2);
        var stored = await session.FindManyAsync(WriteClient.ByKeys([ann.Id, bob.Id, cid.Id]), Ct);
        stored.Single(row => row.Id == ann.Id).Should().Be(ann with { Name = "Renamed", Version = ann.Version + 1 });
        stored.Single(row => row.Id == bob.Id).Should().Be(bob with { Name = "Renamed", Version = bob.Version + 1 });
        stored.Single(row => row.Id == cid.Id).Should().Be(cid);
    }

    [Fact]
    public async Task OverwriteMany_WritesEveryRowWithItsKey_AndAnswersHowMany() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        await session.UpsertAsync(new WriteTag { Code = "om-a", Label = "om A" }, Ct);
        await session.UpsertAsync(new WriteTag { Code = "om-b", Label = "om B" }, Ct);

        var written = await session.OverwriteManyAsync([
            new WriteTag { Code = "om-a", Label = "om A2" }, new WriteTag { Code = "om-b", Label = "om B2" },
            new WriteTag { Code = "om-missing", Label = "om M" }
        ], Ct);

        written.Should().Be(2);
        (await session.FindManyAsync(WriteTag.ByKeys(["om-a", "om-b", "om-missing"]), Ct)).Should().Equal(
            new WriteTag { Code = "om-a", Label = "om A2" }, new WriteTag { Code = "om-b", Label = "om B2" });
    }

    [Fact]
    public async Task UpdateManyRows_EveryRowAtItsVersion_WritesThemAll_AndAnswersThemInTheOrderGiven() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var ann = (await session.InsertAsync(NewClient("ur-ann@example.com", "ur-ann"), Ct)).Value;
        var bob = (await session.InsertAsync(NewClient("ur-bob@example.com", "ur-bob"), Ct)).Value;

        var updated = await session.UpdateManyAsync([bob with { Name = "Bob" }, ann with { Name = "Ann" }], Ct);

        updated.IsSuccess.Should().BeTrue();
        updated.Value.Should().Equal(
            bob with { Name = "Bob", Version = bob.Version + 1 }, ann with { Name = "Ann", Version = ann.Version + 1 });
    }

    [Fact]
    public async Task UpdateManyRows_OneChangedAndOneGone_WritesNone_AndNamesTheirPositions() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var ann = (await session.InsertAsync(NewClient("us-ann@example.com", "us-ann"), Ct)).Value;
        var bob = (await session.InsertAsync(NewClient("us-bob@example.com", "us-bob"), Ct)).Value;
        var cid = (await session.InsertAsync(NewClient("us-cid@example.com", "us-cid"), Ct)).Value;
        (await session.UpdateAsync(bob with { Name = "Changed" }, Ct)).IsSuccess.Should().BeTrue();
        (await session.DeleteAsync(WriteClient.ByKey(cid.Id), Ct)).Should().BeTrue();

        var updated = await session.UpdateManyAsync([ann with { Name = "A" }, bob with { Name = "B" }, cid with { Name = "C" }], Ct);

        updated.IsSuccess.Should().BeFalse();
        updated.Error!.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        updated.Error.Data.Should().BeEquivalentTo(new StaleRowsData { Changed = [1], Missing = [2] });
        // Nothing was written, and the unit of work goes on.
        (await session.FindAsync(WriteClient.ByKey(ann.Id), Ct)).Should().Be(ann);
        (await session.UpdateManyAsync([ann with { Name = "A" }], Ct)).IsSuccess.Should().BeTrue();
        await scope.CommitAsync(Ct);
    }

    [Fact]
    public async Task ManyRows_AKeyGivenTwice_IsRefusedBeforeAnyStatement() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var tag = new WriteTag { Code = "twice", Label = "Twice" };

        var overwrite = async () => await session.OverwriteManyAsync([tag, tag with { Label = "Again" }], Ct);

        (await overwrite.Should().ThrowAsync<ArgumentException>()).WithMessage("*position 1 is given twice*");
    }

    [Fact]
    public async Task CompositeKeys_DeleteUpdateAndOverwriteMany() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        foreach (var number in new[] { 1, 2, 3 })
            await session.InsertAsync(new WriteSeat { Row = "A", Number = number, Label = "free" }, Ct);

        (await session.UpdateManyAsync([WriteSeat.ByKey("A", 1), WriteSeat.ByKey("A", 2)], WriteSeat.Set.Label("held")))
            .Should().Be(2);
        (await session.OverwriteManyAsync([new WriteSeat { Row = "A", Number = 2, Label = "sold" }], Ct)).Should().Be(1);
        (await session.DeleteManyAsync([WriteSeat.ByKey("A", 3), WriteSeat.ByKey("B", 3)], Ct)).Should().Be(1);

        (await session.QueryAsync<WriteSeat>($"{WriteSeat.Select} ORDER BY number", Ct)).Should().Equal(
            new WriteSeat { Row = "A", Number = 1, Label = "held" }, new WriteSeat { Row = "A", Number = 2, Label = "sold" });
    }
}
