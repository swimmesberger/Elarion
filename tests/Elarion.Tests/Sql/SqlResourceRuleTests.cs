using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0138 without a database: the predicate a <c>[SqlResourceFilter]</c> makes of each caller, its parameters, and
/// that a caller the rule knows nothing about gets no row.
/// </summary>
public sealed class SqlResourceRuleTests {
    private static readonly SqlResourceColumn<FilteredNote> Owner =
        new(FilteredNote.SqlColumns.OwnerId, SqlResourceValueKind.String);

    private static readonly SqlResourceColumn<FilteredNote> Tenant =
        new(FilteredNote.SqlColumns.TenantId, SqlResourceValueKind.Int32);

    private static FakeCurrentUser User(string id = "alice", string? org = "7", params string[] roles) {
        return new FakeCurrentUser {
            IsAuthenticated = true, UserId = id, Roles = roles, Claims = org is null ? [] : [("org", org)]
        };
    }

    [Fact]
    public void OwnerInTenant_NamesTheTable_AndBindsTheCaller() {
        var predicate = FilteredNoteAccess.Allows(User("a' OR 1=1 --"), ResourceOperation.Read);

        predicate.Text.Should().Be("((filtered_notes.tenant_id = @p0) AND ((filtered_notes.owner_id = @p1)))");
        predicate.ParameterValues.Should().Equal(7, "a' OR 1=1 --");
    }

    [Fact]
    public void AnAlias_NamesTheColumns() {
        FilteredNoteAccess.Allows(User(), ResourceOperation.Read, "n").Text
            .Should().Be("((n.tenant_id = @p0) AND ((n.owner_id = @p1)))");
    }

    [Theory]
    [InlineData("")]
    [InlineData("n; DROP TABLE x")]
    [InlineData("1n")]
    [InlineData("a.b")]
    [InlineData("\"n\"")]
    [InlineData("Elarion_Share")]
    public void AnAliasThatIsNoPlainName_IsRefused_ForAnAnonymousCallerToo(string alias) {
        var signedIn = () => FilteredNoteAccess.Allows(User(), ResourceOperation.Read, alias);
        var anonymous = () => FilteredNoteAccess.Denies(new FakeCurrentUser(), ResourceOperation.Read, alias);

        signedIn.Should().Throw<ArgumentException>();
        anonymous.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void TheDefaultOperation_IsRefused() {
        var act = () => FilteredNoteAccess.Allows(User(), default);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AnAnonymousCaller_GetsNothing_AndNoMethodIsAsked() {
        var asked = false;
        var rule = new SqlResourceRule<FilteredNote> {
            BypassRole = "Admin",
            Allow = [_ => { asked = true; return SqlRows.All; }]
        };
        var anonymous = new FakeCurrentUser { IsAuthenticated = false, UserId = "alice", Roles = ["Admin"] };

        rule.Allows(anonymous, ResourceOperation.Read).Should().BeSameAs(SqlRows.None);
        rule.Denies(anonymous, ResourceOperation.Read).Should().BeSameAs(SqlRows.All);
        asked.Should().BeFalse();
        SqlRows.None.Text.Should().Be("FALSE");
        SqlRows.All.Text.Should().Be("TRUE");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-number")]
    [InlineData("99999999999")]
    public void WithoutAUsableTenantClaim_NobodyGetsARow_ABypassIncluded(string? org) {
        FilteredNoteAccess.Allows(User(org: org), ResourceOperation.Read).Should().BeSameAs(SqlRows.None);
        FilteredNoteAccess.Allows(User(org: org, roles: "Admin"), ResourceOperation.Read)
            .Should().BeSameAs(SqlRows.None);
    }

    [Fact]
    public void ABypass_LiftsTheGrants_AndKeepsTheScope() {
        FilteredNoteAccess.Allows(User(roles: "Admin"), ResourceOperation.Read).Text
            .Should().Be("(filtered_notes.tenant_id = @p0)");
    }

    [Fact]
    public void AFilterOfScopesAlone_AllowsEveryRowInScope() {
        var user = new FakeCurrentUser { IsAuthenticated = true, UserId = "", Claims = [("tenant", "7")] };

        FilteredNoteTenant.Allows(user, ResourceOperation.Read).Text.Should().Be("(filtered_notes.tenant_id = @p0)");
    }

    [Fact]
    public void AnOwnerIdOfAnotherType_OwnsNothing() {
        var rule = new SqlResourceRule<FilteredNote> { Owner = Tenant };

        rule.Allows(User("not-a-number"), ResourceOperation.Read).Should().BeSameAs(SqlRows.None);
        rule.Allows(User(""), ResourceOperation.Read).Should().BeSameAs(SqlRows.None);
        new SqlResourceRule<FilteredNote> { Owner = Owner }.Allows(User(""), ResourceOperation.Read)
            .Should().BeSameAs(SqlRows.None);
    }

    [Fact]
    public void Allow_AddsAGrant_AndRequireAScope() {
        SqlStatement grant = SqlRows.None, scope = SqlRows.All;
        var rule = new SqlResourceRule<FilteredNote> {
            Owner = Owner, BypassRole = "Admin", Allow = [_ => grant], Require = [_ => scope]
        };

        Text(User()).Should().Be("((filtered_notes.owner_id = @p0))");
        grant = new SqlStatement($"a OR b");
        Text(User()).Should().Be("(((filtered_notes.owner_id = @p0) OR (a OR b)))");
        scope = new SqlStatement($"c OR d");
        Text(User()).Should().Be("((c OR d) AND (((filtered_notes.owner_id = @p0) OR (a OR b))))");
        Text(User(roles: "Admin")).Should().Be("(c OR d)");
        grant = SqlRows.All;
        Text(User()).Should().Be("(c OR d)");
        scope = SqlRows.None;
        rule.Allows(User(roles: "Admin"), ResourceOperation.Read).Should().BeSameAs(SqlRows.None);

        string Text(ICurrentUser user) {
            return rule.Allows(user, ResourceOperation.Read).Text;
        }
    }

    [Fact]
    public void AMethodThatAnswersNull_Throws_RatherThanDropItsScope() {
        var rule = new SqlResourceRule<FilteredNote> { Require = [_ => null!] };

        var act = () => rule.Allows(User(), ResourceOperation.Read);

        act.Should().Throw<InvalidOperationException>().WithMessage("*SqlRows.None*");
    }

    [Fact]
    public void Denies_IsTheComplement_AlsoForNull() {
        FilteredNoteTenant.Denies(
                new FakeCurrentUser { IsAuthenticated = true, Claims = [("tenant", "7")] }, ResourceOperation.Read, "n").Text
            .Should().Be("((n.tenant_id = @p0) IS NOT TRUE)");
    }

    [Fact]
    public void ARequestsId_IsConvertedOnlyWhenItIsTheColumnsValue() {
        var guid = Guid.NewGuid();
        var guids = new SqlResourceColumn<FilteredContact>(FilteredContact.SqlColumns.Id, SqlResourceValueKind.Guid);
        var longs = new SqlResourceColumn<FilteredNote>(FilteredNote.SqlColumns.Id, SqlResourceValueKind.Int64);

        Convert(guids, guid).Should().Be(guid);
        Convert(guids, new FilteredContactId(guid)).Should().Be(guid, "a typed id is stored as its value");
        Convert(guids, guid.ToString()).Should().Be(guid);
        Convert(guids, 5).Should().BeNull();
        Convert(longs, 5).Should().Be(5L);
        Convert(longs, 5L).Should().Be(5L);
        Convert(longs, "5").Should().Be(5L);
        Convert(longs, 5.5m).Should().BeNull();
        Convert(longs, DayOfWeek.Friday).Should().BeNull();
        Convert(Tenant, 5L).Should().BeNull("a long is not narrowed");
        Convert(Owner, 5).Should().Be("5");
        Convert(Owner, "").Should().BeNull();

        static object? Convert<T>(SqlResourceColumn<T> column, object id) {
            return column.TryConvert(id, out var value) ? value : null;
        }
    }

    [Fact]
    public void TheRegistration_LeavesTheApplicationsOwnCheck() {
        var own = new StubResourceAuthorizer();
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IResourceAuthorizer>(typeof(FilteredNote), own);

        services.AddElarionSqlResourceFilter<FilteredNote, FilteredNoteAccess>();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredKeyedService<IResourceAuthorizer>(typeof(FilteredNote)).Should().BeSameAs(own);
    }
}
