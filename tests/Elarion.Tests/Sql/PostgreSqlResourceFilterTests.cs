using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Authorization.PostgreSql;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for spec 0138: the filtered tables and the grants table.</summary>
public sealed class PostgreSqlResourceFilterFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        // Outside the catch: a schema that does not apply is a failure, not a missing container.
        _dataSource = NpgsqlDataSource.Create(_container.GetConnectionString());
        await using var command = _dataSource.CreateCommand(
            """
            CREATE TABLE filtered_contacts (
                id uuid PRIMARY KEY, owner_id uuid NULL, tenant_id uuid NOT NULL, hidden boolean NULL, name text NOT NULL);
            CREATE TABLE filtered_contact_members (
                id uuid NOT NULL, contact_id uuid NOT NULL, user_id uuid NOT NULL, owner_id uuid NULL);
            CREATE TABLE filtered_memos (id uuid PRIMARY KEY, owner_id uuid NULL, name text NOT NULL);
            CREATE TABLE filtered_people (id uuid PRIMARY KEY, team uuid NOT NULL);
            CREATE TABLE filtered_people_roles (person_id uuid NOT NULL, role text NOT NULL);
            CREATE TABLE filtered_people_claims (person_id uuid NOT NULL, type text NOT NULL, value text NOT NULL);
            CREATE TABLE filtered_documents (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, owner_id uuid NOT NULL);
            """);
        await command.ExecuteNonQueryAsync();
        await ResourceGrantSchema.CreateAsync(_container.GetConnectionString());
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>
/// Spec 0138 on PostgreSQL: which rows a list that splices the filter returns for each caller, and that the point check of
/// <c>[RequireResource]</c> and the hidden rows agree with it. Every test works in a tenant of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlResourceFilterTests(PostgreSqlResourceFilterFixture fixture)
    : IClassFixture<PostgreSqlResourceFilterFixture> {
    private static readonly Guid Alice = Guid.Parse("a11ce000-0000-0000-0000-000000000001");
    private static readonly Guid Bob = Guid.Parse("b0b00000-0000-0000-0000-000000000002");

    private readonly Guid _tenant = Guid.CreateVersion7();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SqlSession NewSession(ITenantContext? tenant = null) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource), tenant: tenant);
    }

    private FakeCurrentUser User(Guid id, string[]? roles = null, params string[] permissions) {
        return new FakeCurrentUser {
            IsAuthenticated = true, UserId = id.ToString(), Roles = roles ?? [],
            Claims = [("tenant", _tenant.ToString()), .. permissions.Select(static p => ("permission", p))]
        };
    }

    private async Task<Guid> AddAsync(ISqlSession session, Guid? owner, bool? hidden = false, Guid? tenant = null) {
        var id = Guid.CreateVersion7();
        await session.InsertAsync(new FilteredContact {
            Id = new FilteredContactId(id), OwnerId = owner, TenantId = tenant ?? _tenant, Hidden = hidden, Name = "c"
        }, Ct);
        return id;
    }

    private static ValueTask ShareAsync(ISqlSession session, Guid id, ResourcePrincipal with, ResourceOperation operation) {
        return new PostgreSqlResourceGrantStore(session).GrantAsync(
            new ResourceGrant(ResourceTypeDiscriminator.For(typeof(FilteredContact)), id.ToString(), with, operation), Ct);
    }

    private static async Task<List<Guid>> ListAsync(
        ISqlSession session, ICurrentUser user, ResourceOperation? operation = null) {
        var rows = await session.QueryAsync<FilteredContact>(
            $"{FilteredContact.Select} WHERE {FilteredContactAccess.Allows(user, operation ?? ResourceOperation.Read)}", Ct);
        return [.. rows.Select(static row => row.Id.Value)];
    }

    private static async Task<bool> CheckAsync<TRecord, TFilter>(
        ISqlSession session, ICurrentUser user, object? id, ResourceOperation? operation = null)
        where TRecord : ISqlRecord<TRecord> where TFilter : ISqlResourceFilter<TRecord> {
        var services = new ServiceCollection();
        services.AddSingleton(session);
        services.AddElarionSqlResourceFilter<TRecord, TFilter>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        // Through the grants authorizer, as [RequireResource] reaches it.
        return await new PostgreSqlGrantResourceAuthorizer(session, scope.ServiceProvider).AuthorizeResourceAsync(
            new ResourceAuthorizationContext(user, typeof(TRecord), ResourceTypeDiscriminator.For(typeof(TRecord)),
                operation ?? ResourceOperation.Read, id), Ct);
    }

    private static Task<bool> CheckAsync(
        ISqlSession session, ICurrentUser user, object? id, ResourceOperation? operation = null) {
        return CheckAsync<FilteredContact, FilteredContactAccess>(session, user, id, operation);
    }

    [Fact]
    public async Task AList_HoldsTheOwnersRows_TheSharedOnes_AndTheGroups() {
        await using var session = NewSession();
        var owned = await AddAsync(session, Alice);
        var sharedWithUser = await AddAsync(session, Bob);
        var sharedWithRole = await AddAsync(session, Bob);
        var writable = await AddAsync(session, null);
        var member = await AddAsync(session, Bob);
        await AddAsync(session, Bob);
        await AddAsync(session, null);
        await ShareAsync(session, sharedWithUser, ResourcePrincipal.User(Alice.ToString()), ResourceOperation.Read);
        await ShareAsync(session, sharedWithRole, ResourcePrincipal.Role("Support"), ResourceOperation.Read);
        await ShareAsync(session, writable, ResourcePrincipal.Role("Support"), ResourceOperation.Update);
        await session.ExecuteAsync(
            $"INSERT INTO filtered_contact_members VALUES ({Guid.NewGuid()}, {member}, {Alice}, {Bob})", Ct);
        var alice = User(Alice, ["Other", "Support"]);

        (await ListAsync(session, alice)).Should().BeEquivalentTo([owned, sharedWithUser, sharedWithRole, member]);
        (await ListAsync(session, alice, ResourceOperation.Update)).Should().BeEquivalentTo([owned, writable]);
        (await ListAsync(session, User(Alice, ["support"]))).Should()
            .BeEquivalentTo([owned, sharedWithUser, member], "a role is compared case-sensitively");
        // A user id equal to a role's name is not that role, and an id that owns nothing still has its roles.
        (await ListAsync(session, new FakeCurrentUser {
            IsAuthenticated = true, UserId = "Support", Claims = [("tenant", _tenant.ToString())]
        })).Should().BeEmpty();
        (await ListAsync(session, new FakeCurrentUser {
            IsAuthenticated = true, UserId = "not-a-guid", Roles = ["Support"], Claims = [("tenant", _tenant.ToString())]
        })).Should().BeEquivalentTo([sharedWithRole]);
    }

    [Fact]
    public async Task AScope_HoldsForTheOwner_TheShare_AndTheBypass() {
        await using var session = NewSession();
        var mine = await AddAsync(session, Bob);
        var hidden = await AddAsync(session, Alice, hidden: true);
        var elsewhere = await AddAsync(session, Alice, tenant: Guid.CreateVersion7());
        foreach (var id in new[] { hidden, elsewhere })
            await ShareAsync(session, id, ResourcePrincipal.User(Alice.ToString()), ResourceOperation.Read);

        (await ListAsync(session, User(Alice))).Should().BeEmpty();
        (await ListAsync(session, User(Alice, null, "contacts.manage"))).Should().BeEquivalentTo([mine]);
        (await ListAsync(session, User(Alice, ["Admin"]))).Should().BeEquivalentTo([mine]);
        (await CheckAsync(session, User(Alice, ["Admin"]), elsewhere)).Should().BeFalse();
        (await CheckAsync(session, User(Alice, ["Admin"]), hidden)).Should().BeFalse();
    }

    [Fact]
    public async Task TheList_ThePointCheck_AndTheHiddenRows_AgreeForEveryCaller() {
        await using var session = NewSession();
        List<Guid> rows = [];
        foreach (var owner in new Guid?[] { Alice, Bob, null })
        foreach (var hidden in new bool?[] { false, true, null })
        foreach (var share in new ResourcePrincipal?[] {
                     null, ResourcePrincipal.User(Alice.ToString()), ResourcePrincipal.Role("Support")
                 }) {
            var id = await AddAsync(session, owner, hidden);
            rows.Add(id);
            if (share is { } principal) await ShareAsync(session, id, principal, ResourceOperation.Read);
        }

        ICurrentUser[] callers = [
            User(Alice), User(Bob, ["Support"]), User(Guid.NewGuid()), User(Guid.NewGuid(), ["Support"]),
            User(Guid.NewGuid(), ["Admin"]), User(Guid.NewGuid(), null, "contacts.manage"),
            new FakeCurrentUser { IsAuthenticated = true, UserId = Alice.ToString(), Roles = ["Admin"] },
            new FakeCurrentUser {
                IsAuthenticated = false, UserId = Alice.ToString(), Roles = ["Admin", "Support"],
                Claims = [("tenant", _tenant.ToString())]
            }
        ];
        var sizes = new List<int>();
        foreach (var caller in callers)
        foreach (var operation in new[] { ResourceOperation.Read, ResourceOperation.Update }) {
            var listed = (await ListAsync(session, caller, operation)).Where(rows.Contains).ToList();
            sizes.Add(listed.Count);
            foreach (var id in rows)
                (await CheckAsync(session, caller, id, operation)).Should().Be(listed.Contains(id));

            var denied = await session.QueryAsync<FilteredContact>(
                $"""
                 SELECT c.* FROM filtered_contacts c
                 WHERE tenant_id = {_tenant} AND {FilteredContactAccess.Denies(caller, operation, "c")}
                 """, Ct);
            denied.Select(static row => row.Id.Value).Should().BeEquivalentTo(rows.Except(listed));
        }

        // Read and update: Alice, Bob in Support, an outsider, an outsider in Support, two bypasses, no tenant, anonymous.
        sizes.Should().Equal(5, 3, 5, 3, 0, 0, 3, 0, 9, 9, 9, 9, 0, 0, 0, 0);
    }

    [Fact]
    public async Task ThePointCheck_TakesTheFormsOfAnId_AndDeniesWhatNamesNoRow() {
        await using var session = NewSession();
        var id = await AddAsync(session, Alice);
        var admin = User(Guid.NewGuid(), ["Admin"]);

        (await CheckAsync(session, admin, id)).Should().BeTrue();
        (await CheckAsync(session, admin, new FilteredContactId(id))).Should().BeTrue();
        (await CheckAsync(session, admin, id.ToString())).Should().BeTrue();
        (await CheckAsync(session, admin, Guid.NewGuid())).Should().BeFalse("no such row");
        (await CheckAsync(session, admin, "x' OR true --")).Should().BeFalse();
        (await CheckAsync(session, admin, 5)).Should().BeFalse();
        (await CheckAsync(session, admin, null)).Should().BeFalse();
    }

    [Fact]
    public async Task ATenantScopedRecord_IsCheckedInTheSessionsTenant() {
        var other = Guid.CreateVersion7();
        var document = new FilteredDocument { Id = Guid.CreateVersion7(), OwnerId = Alice };
        await using (var inTenant = NewSession(new FixedTenant(_tenant)))
            document = await inTenant.InsertAsync(document, Ct);

        await using var own = NewSession(new FixedTenant(_tenant));
        await using var foreign = NewSession(new FixedTenant(other));
        (await CheckAsync<FilteredDocument, FilteredDocumentAccess>(own, User(Alice), document.Id)).Should().BeTrue();
        (await CheckAsync<FilteredDocument, FilteredDocumentAccess>(own, User(Bob), document.Id)).Should().BeFalse();
        (await CheckAsync<FilteredDocument, FilteredDocumentAccess>(foreign, User(Alice), document.Id))
            .Should().BeFalse();
        (await CheckAsync<FilteredDocument, FilteredDocumentAccess>(foreign, User(Alice, ["Admin"]), document.Id))
            .Should().BeFalse();
    }

    private sealed class FixedTenant(Guid tenant) : ITenantContext {
        public string? TenantId => tenant.ToString();

        public bool IsSystemScope => false;

        public IDisposable SystemScope() {
            throw new NotSupportedException();
        }

        public IDisposable Scope(string tenantId) {
            throw new NotSupportedException();
        }
    }
}
