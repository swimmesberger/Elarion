using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.Testing;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// What every <see cref="IPeopleDirectory"/> answers (spec 0053, P1 stories), run against each directory Elarion ships:
/// Jane Doe is in Finance and Staff, Sam Roe is in no group.
/// </summary>
public abstract class PeopleDirectoryContract {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The directory under test and the ids it knows the cast by, plus an id it does not know.</summary>
    protected sealed record Cast(
        IPeopleDirectory Directory,
        string Jane,
        string Sam,
        string Finance,
        string Staff,
        string Unknown);

    /// <summary>A directory that knows Jane Doe (in Finance and Staff), Sam Roe (in no group) and the two groups.</summary>
    protected abstract ValueTask<Cast> ArrangeAsync();

    [Fact]
    public async Task KnownPeople_AreNamed_AndAnUnknownIdIsAbsent() {
        var cast = await ArrangeAsync();

        var people = await cast.Directory.FindPeopleAsync([cast.Jane, cast.Sam, cast.Unknown], Ct);

        people.Should().HaveCount(2);
        people[cast.Jane].Should().Be(new DirectoryPerson { Id = cast.Jane, Name = "Jane Doe" });
        people[cast.Sam].Name.Should().Be("Sam Roe");
        people.Should().NotContainKey(cast.Unknown);
    }

    [Fact]
    public async Task Groups_AreNamed_AndAGroupIdIsNoPerson() {
        var cast = await ArrangeAsync();

        var groups = await cast.Directory.FindGroupsAsync([cast.Finance], Ct);
        var people = await cast.Directory.FindPeopleAsync([cast.Finance], Ct);

        groups[cast.Finance].Should().Be(new DirectoryGroup { Id = cast.Finance, Name = "Finance" });
        people.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEmptySet_GetsAnEmptyAnswer() {
        var cast = await ArrangeAsync();

        (await cast.Directory.FindPeopleAsync([], Ct)).Should().BeEmpty();
        (await cast.Directory.FindGroupsAsync([], Ct)).Should().BeEmpty();
        (await cast.Directory.GroupsOfAsync([], Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task ARepeatedId_IsAnsweredOnce() {
        var cast = await ArrangeAsync();

        var people = await cast.Directory.FindPeopleAsync([cast.Jane, cast.Jane], Ct);

        people.Keys.Should().Equal(cast.Jane);
    }

    [Fact]
    public async Task TheGroupsOfManyPeople_AreAnsweredInOneCall() {
        var cast = await ArrangeAsync();

        var groups = await cast.Directory.GroupsOfAsync([cast.Jane, cast.Sam, cast.Unknown], Ct);

        groups.Should().HaveCount(2);
        groups[cast.Jane].Should().BeEquivalentTo([cast.Finance, cast.Staff]);
        groups[cast.Sam].Should().BeEmpty("a known person in no group maps to an empty list");
        groups.Should().NotContainKey(cast.Unknown);
    }

    [Fact]
    public async Task TheSingleIdLookups_AnswerAsTheBatchMembers() {
        var cast = await ArrangeAsync();

        (await cast.Directory.FindPersonAsync(cast.Jane, Ct))!.Name.Should().Be("Jane Doe");
        (await cast.Directory.FindPersonAsync(cast.Unknown, Ct)).Should().BeNull();
        (await cast.Directory.FindGroupAsync(cast.Staff, Ct))!.Name.Should().Be("Staff");
        (await cast.Directory.GroupsOfAsync(cast.Jane, Ct)).Should().BeEquivalentTo([cast.Finance, cast.Staff]);
        (await cast.Directory.GroupsOfAsync(cast.Unknown, Ct)).Should().BeEmpty();
    }
}

/// <summary>The contract against <see cref="InMemoryPeopleDirectory"/>, the directory a module's tests register (P3).</summary>
public sealed class InMemoryPeopleDirectoryTests : PeopleDirectoryContract {
    protected override ValueTask<Cast> ArrangeAsync() {
        var directory = new InMemoryPeopleDirectory()
            .AddGroup("g-finance", "Finance")
            .AddGroup("g-staff", "Staff")
            .AddPerson("p-jane", "Jane Doe", "g-finance", "g-staff")
            .AddPerson("p-sam", "Sam Roe");
        return ValueTask.FromResult(new Cast(directory, "p-jane", "p-sam", "g-finance", "g-staff", "p-nobody"));
    }

    [Fact]
    public async Task IdsCompareOrdinally() {
        var cast = await ArrangeAsync();

        (await cast.Directory.FindPeopleAsync(["P-JANE"], Ct)).Should().BeEmpty();
    }
}
