using AwesomeAssertions;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The generated statements over tables whose names only quoted SQL reaches (ADR-0185), as EF Core creates them on
/// Npgsql, on every supported database: the key statements, the writes of many rows, the copy, a page, and a
/// hand-written statement built from column tokens. A derived class supplies the database.
/// </summary>
public abstract class SqlQuotedNamesTests {
    /// <summary>The tables, in a dialect both databases accept.</summary>
    internal const string Schema =
        """
        CREATE TABLE "QuotedMembers" (
            "Id" uuid PRIMARY KEY,
            "WorkspaceId" uuid NOT NULL,
            "UserId" text NOT NULL,
            "Role" text NOT NULL,
            "Rank" int NOT NULL
        );

        CREATE TABLE "QuotedDocuments" (
            "Id" uuid PRIMARY KEY,
            "Title" text NOT NULL,
            "user" text NOT NULL,
            "Version" int NOT NULL
        );
        """;

    private static readonly SqlSortMap<QuotedMember> Sort = SqlSortMap<QuotedMember>
        .CreateBuilder("rank", QuotedMember.SortBy.Rank, SortDirection.Ascending)
        .ThenBy(QuotedMember.SortBy.Id)
        .Build();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    private static List<QuotedMember> Members(Guid workspace, int count, string role = "member") {
        return [
            .. Enumerable.Range(0, count).Select(i => new QuotedMember {
                Id = Guid.CreateVersion7(), WorkspaceId = workspace, UserId = "u-" + i, Role = role, Rank = i
            })
        ];
    }

    private async Task<List<QuotedMember>> InWorkspaceAsync(Guid workspace) {
        await using var session = NewSession();
        return await session.QueryAsync<QuotedMember>(
            $"{QuotedMember.Select} WHERE {QuotedMember.SqlColumns.WorkspaceId} = {workspace} ORDER BY {QuotedMember.SqlColumns.Rank}",
            Ct);
    }

    [Fact]
    public async Task KeyStatements_FindInsertOverwriteUpsertAndDeleteByKey() {
        SkipUnlessAvailable();
        var member = Members(Guid.CreateVersion7(), 1)[0];
        await using var session = NewSession();

        (await session.InsertAsync(member, Ct)).Should().Be(member);
        (await session.FindAsync(QuotedMember.ByKey(member.Id), Ct)).Should().Be(member);

        var overwritten = await session.OverwriteAsync(member with { Role = "admin" }, Ct);
        overwritten.IsSuccess.Should().BeTrue();
        (await session.UpdateAsync(QuotedMember.ByKey(member.Id), QuotedMember.Set.UserId("u-renamed"))).Should().BeTrue();
        var upserted = await session.UpsertAsync(member with { Role = "owner", Rank = 9 }, Ct);
        upserted.Should().Be(member with { Role = "owner", Rank = 9 });
        (await session.InsertOrGetAsync(member with { Role = "ignored" }, Ct)).Inserted.Should().BeFalse();
        (await session.FindAsync(QuotedMember.ByKey(member.Id), Ct))!.Role.Should().Be("owner");

        (await session.DeleteAsync(QuotedMember.ByKey(member.Id), Ct)).Should().BeTrue();
        (await session.FindAsync(QuotedMember.ByKey(member.Id), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task VersionedKeyStatements_UpdateTheRowAndItsVersion_InAReservedWordColumnToo() {
        SkipUnlessAvailable();
        var document = new QuotedDocument { Id = Guid.CreateVersion7(), Title = "Draft", Owner = "ada", Version = 1 };
        await using var session = NewSession();
        await session.InsertAsync(document, Ct);

        var updated = await session.UpdateAsync(document with { Title = "Final" }, Ct);
        updated.Value.Should().Be(document with { Title = "Final", Version = 2 });
        var assigned = await session.UpdateAsync(updated.Value!, QuotedDocument.Set.Owner("bob"));
        assigned.Value.Should().Be(document with { Title = "Final", Owner = "bob", Version = 3 });
        (await session.UpdateAsync(document, Ct)).IsSuccess.Should().BeFalse("the stored row is at another version");

        (await session.DeleteAsync(assigned.Value!, Ct)).IsSuccess.Should().BeTrue();
        (await session.FindAsync(QuotedDocument.ByKey(document.Id), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task ManyRows_AreInsertedCopiedUpdatedAndDeletedByKey() {
        SkipUnlessAvailable();
        var workspace = Guid.CreateVersion7();
        var inserted = Members(workspace, 3);
        var batched = Members(workspace, 2).Select(m => m with { Rank = m.Rank + 10 }).ToList();
        var copied = Members(workspace, 2).Select(m => m with { Rank = m.Rank + 20 }).ToList();
        await using var session = NewSession();

        (await session.InsertManyAsync(inserted, cancellationToken: Ct)).Should().Be(3);
        (await session.InsertManyAsync(batched, " ON CONFLICT DO NOTHING", Ct)).Should().Be(2);
        (await session.CopyInAsync(copied, Ct)).Should().Be(2);
        List<QuotedMember> all = [.. inserted, .. batched, .. copied];
        (await InWorkspaceAsync(workspace)).Should().Equal(all);

        var keys = QuotedMember.ByKeys(inserted.Select(static m => m.Id));
        (await session.FindManyAsync(keys, Ct)).Should().HaveCount(3);
        (await session.UpdateManyAsync(keys, QuotedMember.Set.Role("reader"))).Should().Be(3);
        (await session.OverwriteManyAsync(batched.Select(static m => m with { Role = "writer" }).ToList(), Ct)).Should().Be(2);
        (await InWorkspaceAsync(workspace)).Select(static m => m.Role).Should()
            .Equal("reader", "reader", "reader", "writer", "writer", "member", "member");

        (await session.DeleteManyAsync(QuotedMember.ByKeys(all.Select(static m => m.Id)), Ct)).Should().Be(7);
        (await InWorkspaceAsync(workspace)).Should().BeEmpty();
    }

    [Fact]
    public async Task ManyVersionedRows_AreUpdatedAtTheirVersion() {
        SkipUnlessAvailable();
        List<QuotedDocument> documents = [
            new() { Id = Guid.CreateVersion7(), Title = "One", Owner = "ada", Version = 1 },
            new() { Id = Guid.CreateVersion7(), Title = "Two", Owner = "bob", Version = 1 }
        ];
        await using var session = NewSession();
        await session.InsertManyAsync(documents, cancellationToken: Ct);

        var updated = await session.UpdateManyAsync([.. documents.Select(static d => d with { Title = d.Title + "!" })], Ct);

        updated.IsSuccess.Should().BeTrue();
        updated.Value.Select(static d => (d.Title, d.Version)).Should().Equal(("One!", 2), ("Two!", 2));
    }

    [Fact]
    public async Task APage_SortsBySortColumnsOfQuotedNames() {
        SkipUnlessAvailable();
        var workspace = Guid.CreateVersion7();
        var members = Members(workspace, 5);
        await using var session = NewSession();
        await session.InsertManyAsync(members, cancellationToken: Ct);
        var statement = new SqlStatement($"{QuotedMember.Select} WHERE {QuotedMember.SqlColumns.WorkspaceId} = {workspace}");

        var offset = await session.QueryOffsetPageAsync(statement, new OffsetPageRequest { Page = 2, Size = 2, Sort = "-rank" },
            Sort, cancellationToken: Ct);
        var first = await session.QueryKeysetPageAsync(statement, new KeysetPageRequest { Size = 3 }, Sort, cancellationToken: Ct);
        var next = await session.QueryKeysetPageAsync(statement, new KeysetPageRequest { After = first.EndCursor, Size = 3 }, Sort,
            cancellationToken: Ct);

        offset.Items.Select(static m => m.Rank).Should().Equal(2, 1);
        offset.Total.Should().Be(5);
        first.Items.Select(static m => m.Rank).Should().Equal(0, 1, 2);
        next.Items.Select(static m => m.Rank).Should().Equal(3, 4);
    }

    [Fact]
    public async Task AHandWrittenStatement_BuiltFromColumnTokens_ReadsTheQuotedColumns() {
        SkipUnlessAvailable();
        var workspace = Guid.CreateVersion7();
        await using var session = NewSession();
        await session.InsertManyAsync(Members(workspace, 3, "owner"), cancellationToken: Ct);

        var users = await session.QueryAsync<QuotedMember>(
            $"SELECT {QuotedMember.SqlColumns.Id.Qualified}, {QuotedMember.SqlColumns.WorkspaceId}, {QuotedMember.SqlColumns.UserId}, "
            + $"{QuotedMember.SqlColumns.Role}, {QuotedMember.SqlColumns.Rank} FROM {QuotedMember.Table} "
            + $"WHERE {QuotedMember.SqlColumns.WorkspaceId.Qualified} = {workspace} "
            + $"{SqlOrderBy.Descending(QuotedMember.SqlColumns.Rank)}", Ct);
        var count = await session.ExecuteScalarAsync<long>(
            $"SELECT count(*) FROM {QuotedMember.Table} WHERE {QuotedMember.SqlColumns.Role} = {"owner"} "
            + $"AND {QuotedMember.SqlColumns.WorkspaceId} = {workspace}", Ct);

        users.Select(static m => m.UserId).Should().Equal("u-2", "u-1", "u-0");
        count.Should().Be(3);
    }
}
