using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>A principal directory over the statements and grants a test gives it.</summary>
internal sealed class SqlTestDirectory<TKey>(SqlStatement roles, SqlStatement claims, IPermissionGrants? grants = null)
    : ISqlPrincipalDirectory<TKey>
    where TKey : notnull {
    public SqlStatement Roles => roles;

    public SqlStatement Claims => claims;

    public IPermissionGrants Grants => grants ?? PermissionGrants.None;
}

/// <summary>Spec 0143: the text of a rule asked for a principal, and what it refuses.</summary>
public sealed class SqlResourcePrincipalTests {
    private static SqlTestDirectory<TKey> Directory<TKey>(IPermissionGrants? grants = null) where TKey : notnull {
        return new SqlTestDirectory<TKey>(new SqlStatement($"SELECT 1 AS r"), new SqlStatement($"SELECT 2 AS c"), grants);
    }

    [Fact]
    public void FR001_ThePredicate_ComparesTheRowWithTheNamedPrincipal() {
        var statement = FilteredNoteReaders.AllowsPrincipal(Directory<string>(), "u.id", ResourceOperation.Read, "n");

        statement.Text.Should().StartWith("((n.owner_id = u.id) OR (EXISTS (SELECT 1 FROM (SELECT 2 AS c) AS elarion_claim")
            .And.Contain("elarion_claim.principal_id = u.id").And.Contain("(SELECT 1 AS r) AS elarion_role")
            .And.Contain("(elarion_role.role = @p2)");
        FilteredNoteReaders.AllowsPrincipal(Directory<string>(), "u.id", ResourceOperation.Read).Text
            .Should().StartWith("((filtered_notes.owner_id = u.id)");
    }

    [Fact]
    public void FR003_TheComplement_AnswersNullToo() {
        new SqlResourceRule<FilteredNote> {
                Owner = new SqlResourceColumn<FilteredNote>(FilteredNote.SqlColumns.OwnerId, SqlResourceValueKind.String)
            }.DeniesPrincipal(Directory<string>(), "u.id", ResourceOperation.Read).Text
            .Should().Be("((filtered_notes.owner_id = u.id) IS NOT TRUE)");
    }

    [Fact]
    public void ABypassEverybodyHolds_AdmitsEveryPrincipal() {
        var grants = new AuthorizationOptions();
        grants.GrantToAuthenticated("notes.manage");

        FilteredNoteReaders.AllowsPrincipal(Directory<string>(grants), "u.id", ResourceOperation.Read)
            .Should().BeSameAs(SqlRows.All);
        FilteredNoteReaders.DeniesPrincipal(Directory<string>(grants), "u.id", ResourceOperation.Read)
            .Should().BeSameAs(SqlRows.None);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("")]
    [InlineData("u.")]
    [InlineData(".id")]
    [InlineData("app.users.id")]
    [InlineData("u.id OR true")]
    [InlineData("elarion_share.principal_id")]
    [InlineData("ELARION_ROLE.principal_id")]
    public void FR005_APrincipalASubqueryCouldTake_IsRefused(string principalId) {
        var act = () => FilteredNoteReaders.AllowsPrincipal(Directory<string>(), principalId, ResourceOperation.Read);

        act.Should().Throw<ArgumentException>().WithParameterName("principalId");
    }

    [Theory]
    [InlineData("elarion_claim")]
    [InlineData("n; --")]
    public void FR005_AnAliasOfThePredicatesOwn_IsRefused(string alias) {
        var act = () => FilteredNoteReaders.AllowsPrincipal(Directory<string>(), "u.id", ResourceOperation.Read, alias);

        act.Should().Throw<ArgumentException>().WithParameterName("alias");
    }

    [Fact]
    public void FR006_ADirectoryOfAnotherIdType_IsRefused_AndNamesBoth() {
        var act = () => FilteredNoteReaders.AllowsPrincipal(Directory<Guid>(), "u.id", ResourceOperation.Read);

        act.Should().Throw<NotSupportedException>().WithMessage("*filtered_notes.owner_id*String*Guid ids*");
    }

    [Fact]
    public void FR007_TheOperation_IsStated() {
        var act = () => FilteredNoteReaders.AllowsPrincipal(Directory<string>(), "u.id", default);

        act.Should().Throw<ArgumentException>().WithParameterName("operation");
    }

    [Fact]
    public void ARuleWithoutACompleteAnswer_ThrowsForHandWrittenCallers() {
        SqlResourceRule<FilteredNote>[] rules = [
            new() { Tenant = new SqlResourceColumn<FilteredNote>(FilteredNote.SqlColumns.TenantId, SqlResourceValueKind.Int32) },
            new() { Allow = [_ => SqlRows.None] },
            new() { Require = [_ => SqlRows.All] }
        ];

        foreach (var rule in rules) {
            var act = () => rule.AllowsPrincipal(Directory<string>(), "u.id", ResourceOperation.Read);
            act.Should().Throw<NotSupportedException>();
        }
    }
}
