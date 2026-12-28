using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Authorization.PostgreSql;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0143 on PostgreSQL: the principals a statement lists for a row are those whose own list has the row. Every test works
/// with a team of its own, which are the candidates.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlResourcePrincipalTests(PostgreSqlResourceFilterFixture fixture)
    : IClassFixture<PostgreSqlResourceFilterFixture> {
    private readonly Guid _team = Guid.CreateVersion7();
    private readonly AuthorizationOptions _grants = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SqlTestDirectory<Guid> Directory => new(
        new SqlStatement($"SELECT person_id AS principal_id, role FROM filtered_people_roles"),
        new SqlStatement($"SELECT person_id AS principal_id, type, value FROM filtered_people_claims"), _grants);

    private SqlSession NewSession() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    // A stored principal, and the live one it is when it signs in.
    private async Task<FakeCurrentUser> PersonAsync(ISqlSession session, string? role = null, string? permission = null) {
        var id = Guid.CreateVersion7();
        await session.ExecuteAsync($"INSERT INTO filtered_people VALUES ({id}, {_team})", Ct);
        if (role is not null) await session.ExecuteAsync($"INSERT INTO filtered_people_roles VALUES ({id}, {role})", Ct);
        if (permission is not null)
            await session.ExecuteAsync($"INSERT INTO filtered_people_claims VALUES ({id}, 'permission', {permission})", Ct);

        return new FakeCurrentUser {
            IsAuthenticated = true, UserId = id.ToString(), Roles = role is null ? [] : [role],
            Claims = permission is null ? [] : [("permission", permission)], Grants = _grants
        };
    }

    private static async Task<Guid> MemoAsync(
        ISqlSession session, FakeCurrentUser? owner = null, ResourcePrincipal? share = null, ResourceOperation? operation = null) {
        var id = Guid.CreateVersion7();
        await session.InsertAsync(new FilteredMemo {
            Id = id, OwnerId = owner is null ? null : Guid.Parse(owner.UserId), Name = "m"
        }, Ct);
        if (share is { } principal)
            await new PostgreSqlResourceGrantStore(session).GrantAsync(
                new ResourceGrant("Memo", id.ToString(), principal, operation ?? ResourceOperation.Read), Ct);
        return id;
    }

    [Fact]
    public async Task FR002_ThePrincipalsOfARow_AreThoseWhoseListHasIt() {
        _grants.Grant("Editors", "memos.manage");
        await using var session = NewSession();
        var owner = await PersonAsync(session);
        var support = await PersonAsync(session, role: "Support");
        FakeCurrentUser[] people = [
            owner, support, await PersonAsync(session), await PersonAsync(session, role: "support"),
            await PersonAsync(session, role: "Admin"), await PersonAsync(session, role: "Editors"),
            await PersonAsync(session, permission: "memos.manage"), await PersonAsync(session, permission: "memos.read")
        ];
        Guid[] memos = [
            await MemoAsync(session), await MemoAsync(session, owner),
            await MemoAsync(session, share: ResourcePrincipal.User(people[2].UserId)),
            await MemoAsync(session, owner, ResourcePrincipal.Role("Support")),
            await MemoAsync(session, share: ResourcePrincipal.Role("Support"), operation: ResourceOperation.Update)
        ];
        List<int> sizes = [];

        foreach (var operation in new[] { ResourceOperation.Read, ResourceOperation.Update })
        foreach (var memo in memos) {
            List<Guid> expected = [];
            foreach (var person in people)
                if (await session.QueryValueAsync<bool>(
                        $"SELECT EXISTS (SELECT 1 FROM filtered_memos WHERE id = {memo} AND {FilteredMemoAccess.Allows(person, operation)})",
                        Ct))
                    expected.Add(Guid.Parse(person.UserId));

            var allowed = await session.QueryValuesAsync<Guid>(
                $"""
                 SELECT p.id FROM filtered_people p JOIN filtered_memos m ON m.id = {memo}
                 WHERE p.team = {_team} AND {FilteredMemoAccess.AllowsPrincipal(Directory, "p.id", operation, "m")}
                 """, Ct);
            var denied = await session.QueryValuesAsync<Guid>(
                $"""
                 SELECT p.id FROM filtered_people p JOIN filtered_memos ON filtered_memos.id = {memo}
                 WHERE p.team = {_team} AND {FilteredMemoAccess.DeniesPrincipal(Directory, "p.id", operation)}
                 """, Ct);

            allowed.Should().BeEquivalentTo(expected);
            denied.Should().BeEquivalentTo(people.Select(static person => Guid.Parse(person.UserId)).Except(expected));
            sizes.Add(allowed.Count);
        }

        // The three bypass holders see everything; beside them the owner, the shared person and Support.
        sizes.Should().Equal(3, 4, 4, 5, 3, 3, 4, 3, 4, 4);
    }

    [Fact]
    public async Task ThePrincipalsOfEveryRowOfASelection_AreAskedByTheComplement() {
        await using var session = NewSession();
        var owner = await PersonAsync(session);
        var other = await PersonAsync(session);
        var admin = await PersonAsync(session, role: "Admin");
        var both = await MemoAsync(session, owner, ResourcePrincipal.User(other.UserId));
        var owned = await MemoAsync(session, owner);
        var nobodys = await MemoAsync(session);

        (await OfAll(both)).Should().BeEquivalentTo([Id(owner), Id(other), Id(admin)]);
        (await OfAll(both, owned)).Should().BeEquivalentTo([Id(owner), Id(admin)]);
        (await OfAll(both, nobodys)).Should().BeEquivalentTo([Id(admin)], "a row without an owner is denied, not unknown");

        static Guid Id(FakeCurrentUser user) {
            return Guid.Parse(user.UserId);
        }

        async Task<List<Guid>> OfAll(params Guid[] selected) {
            return await session.QueryValuesAsync<Guid>(
                $"""
                 SELECT p.id FROM filtered_people p
                 WHERE p.team = {_team} AND NOT EXISTS (
                     SELECT 1 FROM filtered_memos m
                     WHERE m.id IN {selected} AND {FilteredMemoAccess.DeniesPrincipal(Directory, "p.id", ResourceOperation.Read, "m")})
                 """, Ct);
        }
    }
}
