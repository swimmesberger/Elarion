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
