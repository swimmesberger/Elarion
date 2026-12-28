using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Authorization;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Spec 0138, FR-015: a filter without shares on SQLite, and shares refused by name.</summary>
public sealed class SqliteResourceFilterTests : IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_filter_" + Guid.CreateVersion7().ToString("N") + ".db");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public SqliteResourceFilterTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE filtered_notes (id INTEGER PRIMARY KEY, owner_id TEXT NOT NULL, tenant_id INTEGER NOT NULL);
            INSERT INTO filtered_notes VALUES (1, 'alice', 7), (2, 'bob', 7), (3, 'alice', 8);
            CREATE TABLE filtered_contacts (id TEXT PRIMARY KEY, owner_id TEXT, tenant_id TEXT, hidden INTEGER, name TEXT);
            """;
        command.ExecuteNonQuery();
    }

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    public void Dispose() {
        File.Delete(_path);
    }

    private SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
    }

    [Fact]
    public async Task TheList_ThePointCheck_AndTheHiddenRows_Agree() {
        await using var session = NewSession();
        foreach (var (user, expected) in new (ICurrentUser, long[])[] {
                     (User("alice", true), [1]), (User("root", true, "Admin"), [1, 2]), (User("carol", true), []),
                     (User("alice", false), [])
                 }) {
            (await Ids(FilteredNoteAccess.Allows(user, ResourceOperation.Read))).Should().Equal(expected);
            (await Ids(FilteredNoteAccess.Denies(user, ResourceOperation.Read)))
                .Should().Equal(new long[] { 1, 2, 3 }.Except(expected));
            for (var id = 1L; id <= 4; id++)
                (await new SqlFilterResourceAuthorizer<FilteredNote, FilteredNoteAccess>(session).AuthorizeResourceAsync(
                        new ResourceAuthorizationContext(
                            user, typeof(FilteredNote), "note", ResourceOperation.Read, id), Ct))
                    .Should().Be(expected.Contains(id));
        }

        async Task<IEnumerable<long>> Ids(SqlStatement predicate) {
            return (await session.QueryAsync<FilteredNote>($"{FilteredNote.Select} WHERE {predicate} ORDER BY id", Ct))
                .Select(static note => note.Id);
        }
    }

    [Fact]
    public async Task APageOfAFilteredList_IsFilled_AndEndsWithTheLastVisibleRow() {
        await using var session = NewSession();
        var admin = User("root", true, "Admin");
        var newest = SqlSortMap<FilteredNote>.CreateBuilder("id", FilteredNote.SortBy.Id, SortDirection.Descending).Build();

        var first = await Page(null);
        var second = await Page(first.EndCursor);

        // Note 3 is the newest and of another tenant: it takes no place of the first page.
        first.Items.Select(static note => note.Id).Should().Equal(2);
        first.HasNext.Should().BeTrue();
        second.Items.Select(static note => note.Id).Should().Equal(1);
        second.HasNext.Should().BeFalse();

        async Task<Page<FilteredNote>> Page(string? after) {
            return await session.QueryKeysetPageAsync<FilteredNote>(
                $"{FilteredNote.Select} WHERE {FilteredNoteAccess.Allows(admin, ResourceOperation.Read)}",
                new PageRequest(after), newest, cancellationToken: Ct);
        }
    }

    private sealed record PageRequest(string? After) : IKeysetPageRequest {
        public string? Before => null;

        public int Size => 1;
    }

    [Fact]
    public async Task Spec0143_FR008_ThePrincipalsOfARow_AreItsOwnerAndTheBypassHolders() {
        await using var session = NewSession();
        await session.ExecuteAsync($"CREATE TABLE people (id TEXT PRIMARY KEY, role TEXT, permission TEXT)", Ct);
        await session.ExecuteAsync(
            $"""
             INSERT INTO people VALUES ('alice', NULL, NULL), ('bob', 'admin', NULL), ('carol', 'Admin', NULL),
                                       ('dave', 'Editors', NULL), ('erin', NULL, 'notes.manage'), ('frank', NULL, 'notes')
             """, Ct);
        var grants = new AuthorizationOptions();
        grants.Grant("Editors", "notes.manage");
        var directory = new SqlTestDirectory<string>(
            new SqlStatement($"SELECT id AS principal_id, role FROM people WHERE role IS NOT NULL"),
            new SqlStatement(
                $"SELECT id AS principal_id, 'permission' AS type, permission AS value FROM people WHERE permission IS NOT NULL"),
            grants);

        (await Of(FilteredNoteReaders.AllowsPrincipal(directory, "p.id", ResourceOperation.Read, "n")))
            .Should().Equal("alice", "carol", "dave", "erin");
        (await Of(FilteredNoteReaders.DeniesPrincipal(directory, "p.id", ResourceOperation.Read, "n")))
            .Should().Equal("bob", "frank");

        async Task<List<string>> Of(SqlStatement predicate) {
            return await session.QueryValuesAsync<string>(
                $"SELECT p.id FROM people p JOIN filtered_notes n ON n.id = {1L} WHERE {predicate} ORDER BY p.id", Ct);
        }
    }

    [Fact]
    public async Task Shares_AreRefusedByName() {
        await using var session = NewSession();
        var user = new FakeCurrentUser {
            IsAuthenticated = true, UserId = Guid.NewGuid().ToString(), Claims = [("tenant", Guid.NewGuid().ToString())]
        };

        var act = async () => await session.QueryAsync<FilteredContact>(
            $"{FilteredContact.Select} WHERE {FilteredContactAccess.Allows(user, ResourceOperation.Read)}", Ct);

        await act.Should().ThrowAsync<NotSupportedException>();
    }

    private static FakeCurrentUser User(string id, bool authenticated, params string[] roles) {
        return new FakeCurrentUser {
            IsAuthenticated = authenticated, UserId = id, Roles = roles, Claims = [("org", "7")]
        };
    }
}
