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

    private static object Case<T, TError1, TError2>(Result<T, TError1, TError2> result) {
        return ((Result<T, TError1, TError2>.IUnionMembers)result).Value!;
    }

    private static object Case<T, TError1>(Result<T, TError1> result) {
        return ((Result<T, TError1>.IUnionMembers)result).Value!;
    }

    private async Task<int> CountAsync(SqlStatement table) {
        await using var session = NewSession();
        return (int)await session.ExecuteScalarAsync<long>($"SELECT count(*) FROM {table}", Ct);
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

        (await CountAsync(WriteClient.Table)).Should().Be(2);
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
        (await CountAsync(WriteSetting.Table)).Should().Be(1);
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

    private static async Task<long> CountInSessionAsync(SqlSession session, string pattern) {
        return await session.ExecuteScalarAsync<long>(
            $"SELECT count(*) FROM {WriteCopy.Table} WHERE name LIKE {pattern}", Ct);
    }
}
