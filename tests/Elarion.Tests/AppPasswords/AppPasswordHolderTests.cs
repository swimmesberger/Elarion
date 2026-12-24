using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.AppPasswords;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// What uses an app password for its owner (spec 0107), over the in-memory store.
/// <c>PostgreSqlAppPasswordHolderTests</c> holds the durable store to the same rules, and
/// <c>MachineCredentialAuthenticationTests</c> the schemes.
/// </summary>
public sealed class AppPasswordHolderTests {
    private const string User = "user-1";
    private static readonly AppPasswordHolder Session = new("agent-session", "8f3a");
    private static readonly AppPasswordHolder OtherSession = new("agent-session", "9b21");
    private static readonly AppPasswordHolder Job = new("build-job", "8f3a");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0107_FR001_FR004_TheHolder_IsReturnedWhereverTheAppPasswordIs_AndTheOwnerStays() {
        var (appPasswords, _) = Create();

        var issued = await CreateAsync(appPasswords, Session);
        var without = await CreateAsync(appPasswords, null);

        issued.Password.Holder.Should().Be(new AppPasswordHolder("agent-session", "8f3a"), "holders compare by value");
        issued.Password.UserId.Should().Be(User);
        without.Password.Holder.Should().BeNull();
        (await appPasswords.ListAsync(User, Ct)).Should().BeEquivalentTo([issued.Password, without.Password]);
        var match = await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct);
        match!.Holder.Should().Be(Session);
        match.UserId.Should().Be(User);
        match.PrincipalKind.Should().Be(AppPasswordPrincipalKind.User);
        (await appPasswords.VerifyAsync(without.Secret, AppPasswordScope.Dav, Ct))!.Holder.Should().BeNull();
    }

    [Theory]
    [InlineData("a", "1")]
    [InlineData("agent-session", "0199f0f0-0000-7000-8000-000000000001")]
    [InlineData("ci-job-2", "https://ci.example.com/acme/web/runs/42?attempt=1#build")]
    public void Spec0107_FR002_AKindAndAnId_AreTakenAsGiven(string kind, string id) {
        var holder = new AppPasswordHolder(kind, id);

        holder.Kind.Should().Be(kind);
        holder.Id.Should().Be(id);
    }

    [Theory]
    [InlineData("", "1")]
    [InlineData("Agent", "1")]
    [InlineData("agent session", "1")]
    [InlineData("agent_session", "1")]
    [InlineData("agént", "1")]
    [InlineData("user", "1")]
    [InlineData("service-account", "1")]
    [InlineData("agent", "")]
    [InlineData("agent", " ")]
    [InlineData("agent", "a b")]
    [InlineData("agent", "a\nadmin")]
    [InlineData("agent", "é")]
    public void Spec0107_FR002_AnythingElse_IsRefused(string kind, string id) {
        var create = () => new AppPasswordHolder(kind, id);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Spec0107_FR002_TheLengths_AreBounded() {
        var longest = () => new AppPasswordHolder(new string('k', 64), new string('i', 256));
        var kind = () => new AppPasswordHolder(new string('k', 65), "1");
        var id = () => new AppPasswordHolder("agent", new string('i', 257));

        longest.Should().NotThrow();
        kind.Should().Throw<ArgumentException>();
        id.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Spec0107_FR003_AServiceAccountsAppPassword_HasAHolderToo() {
        var (appPasswords, services) = Create();
        var account = (await services.GetRequiredService<IServiceAccounts>()
            .CreateAsync(new ServiceAccountDetails { Name = "build-server" }, Ct)).Value;

        var issued = (await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id), "Run 42",
            AppPasswordScope.Dav, new AppPasswordCreateOptions { Holder = Job }, Ct)).Value;

        var match = await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct);
        match!.Holder.Should().Be(Job);
        match.PrincipalKind.Should().Be(AppPasswordPrincipalKind.ServiceAccount);
        match.UserId.Should().Be(account.Id.ToString());
    }

    [Theory]
    [InlineData(24)]
    [InlineData(0)]
    public async Task Spec0107_FR008_ARotation_CarriesTheHolderOver(int overlapHours) {
        var (appPasswords, _) = Create();
        var old = await CreateAsync(appPasswords, Session);

        var issued = (await appPasswords.RotateAsync(User, old.Password.Id,
            new AppPasswordRotateOptions { Overlap = TimeSpan.FromHours(overlapHours) }, Ct)).Value;

        issued.Password.Holder.Should().Be(Session);
        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct))!.Holder.Should().Be(Session);
        if (overlapHours == 0) return;
        issued.Replaced!.Holder.Should().Be(Session);
        (await appPasswords.VerifyAsync(old.Secret, AppPasswordScope.Dav, Ct))!.Holder.Should().Be(Session);
    }

    [Fact]
    public async Task Spec0107_FR009_TheListingOfAll_IsNarrowedToAHolder_OrToAKind() {
        var (appPasswords, _) = Create();
        var mine = await CreateAsync(appPasswords, Session);
        await CreateAsync(appPasswords, null);
        var second = await CreateAsync(appPasswords, OtherSession);
        await CreateAsync(appPasswords, Job);
        var theirs = await CreateAsync(appPasswords, Session, "user-2");

        (await Ids(new AppPasswordQuery { Holder = Session })).Should()
            .BeEquivalentTo([mine.Password.Id, theirs.Password.Id]);
        (await Ids(new AppPasswordQuery { HolderKind = "agent-session" })).Should()
            .BeEquivalentTo([mine.Password.Id, second.Password.Id, theirs.Password.Id]);
        (await Ids(new AppPasswordQuery { HolderKind = "agent-session", Limit = 2 })).Should().HaveCount(2);
        (await Ids(new AppPasswordQuery {
            HolderKind = "agent-session", PrincipalKind = AppPasswordPrincipalKind.ServiceAccount,
        })).Should().BeEmpty();
        (await Ids(new AppPasswordQuery { HolderKind = "build-job", Holder = Session })).Should().BeEmpty();
        (await Ids(new AppPasswordQuery())).Should().HaveCount(5);

        async Task<IEnumerable<Guid>> Ids(AppPasswordQuery query) {
            return (await appPasswords.ListAllAsync(query, Ct)).Select(static password => password.Id);
        }
    }

    [Fact]
    public async Task Spec0107_FR010_RevokingAHolder_EndsAllItsAppPasswordsOfThatOwner_AndNoOthers() {
        var (appPasswords, _) = Create();
        var first = await CreateAsync(appPasswords, Session);
        var rotated = await CreateAsync(appPasswords, Session);
        var successor = (await appPasswords.RotateAsync(User, rotated.Password.Id, cancellationToken: Ct)).Value;
        AppPasswordIssued[] kept = [
            await CreateAsync(appPasswords, OtherSession), await CreateAsync(appPasswords, Job),
            await CreateAsync(appPasswords, null), await CreateAsync(appPasswords, Session, "user-2"),
        ];

        (await appPasswords.RevokeAllAsync(User, Session, Ct)).Should().Be(3);

        foreach (var revoked in new[] { first, rotated, successor })
            (await appPasswords.VerifyAsync(revoked.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        foreach (var other in kept)
            (await appPasswords.VerifyAsync(other.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
        (await appPasswords.RevokeAllAsync(User, Session, Ct)).Should().Be(0, "ending a session twice is no failure");
    }

    [Fact]
    public async Task Spec0107_FR011_AnAdministrator_RevokesAHolder_WhoeverOwnsItsAppPasswords() {
        var (appPasswords, _) = Create();
        var mine = await CreateAsync(appPasswords, Session);
        var theirs = await CreateAsync(appPasswords, Session, "user-2");
        var other = await CreateAsync(appPasswords, OtherSession, "user-2");

        (await appPasswords.RevokeAnyAsync(Session, Ct)).Should().Be(2);

        (await appPasswords.VerifyAsync(mine.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.VerifyAsync(theirs.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.VerifyAsync(other.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0107_FR012_FR013_AppPasswordsWithAHolder_HaveACapOfTheirOwn() {
        var (appPasswords, _) = Create(static options => {
            options.MaxPerUser = 1;
            options.MaxHeldPerUser = 2;
        });
        await CreateAsync(appPasswords, Session);
        await CreateAsync(appPasswords, OtherSession);
        await CreateAsync(appPasswords, null);

        var held = await appPasswords.CreateAsync(User, "x", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { Holder = Job }, Ct);
        var byHand = await appPasswords.CreateAsync(User, "x", AppPasswordScope.Dav, Ct);

        held.Error.Code.Should().Be(AppPasswordErrorCodes.LimitReached);
        held.Error.Data.Should().BeOfType<AppPasswordLimitReachedData>().Which.MaxPerUser.Should().Be(2);
        byHand.Error.Code.Should().Be(AppPasswordErrorCodes.LimitReached);
        byHand.Error.Data.Should().BeOfType<AppPasswordLimitReachedData>().Which.MaxPerUser.Should().Be(1);
    }

    [Fact]
    public async Task Spec0107_FR012_TheReplacedOnes_AreCountedApartToo() {
        var (appPasswords, _) = Create(static options => {
            options.MaxPerUser = 1;
            options.MaxHeldPerUser = 1;
        });
        var held = await CreateAsync(appPasswords, Session);
        var byHand = await CreateAsync(appPasswords, null);

        var heldSuccessor = (await appPasswords.RotateAsync(User, held.Password.Id, cancellationToken: Ct)).Value;
        (await appPasswords.RotateAsync(User, byHand.Password.Id, cancellationToken: Ct)).IsSuccess
            .Should().BeTrue("the replaced one of the session does not count");

        (await appPasswords.RotateAsync(User, heldSuccessor.Password.Id, cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.LimitReached);
    }

    [Fact]
    public void Spec0107_FR012_TheCap_Is100_IsBound_AndIsAtLeastOne() {
        new AppPasswordOptions().MaxHeldPerUser.Should().Be(100);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["AppPasswords:MaxHeldPerUser"] = "7" }).Build();
        var bound = new ServiceCollection()
            .AddElarionAppPasswords(configuration.GetSection(AppPasswordOptions.SectionName)).BuildServiceProvider();
        var none = new ServiceCollection()
            .AddElarionAppPasswords(configure: static options => options.MaxHeldPerUser = 0).BuildServiceProvider();

        bound.GetRequiredService<IOptions<AppPasswordOptions>>().Value.MaxHeldPerUser.Should().Be(7);
        var read = () => none.GetRequiredService<IOptions<AppPasswordOptions>>().Value;
        read.Should().Throw<OptionsValidationException>().WithMessage("*MaxHeldPerUser*");
    }

    [Fact]
    public void Spec0107_FR005_TheCurrentUser_NamesItsHolder_OnlyWhenBothClaimsAreReadable() {
        new Caller(("elarion:app_password_holder_kind", "agent-session"), ("elarion:app_password_holder_id", "8f3a"))
            .GetAppPasswordHolder().Should().Be(Session);

        new Caller().GetAppPasswordHolder().Should().BeNull();
        new Caller(("elarion:app_password_holder_kind", "agent-session")).GetAppPasswordHolder().Should().BeNull();
        new Caller(("elarion:app_password_holder_kind", "user"), ("elarion:app_password_holder_id", "1"))
            .GetAppPasswordHolder().Should().BeNull();
    }

    private static async Task<AppPasswordIssued> CreateAsync(IAppPasswords appPasswords, AppPasswordHolder? holder,
        string userId = User) {
        return (await appPasswords.CreateAsync(userId, "x", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { Holder = holder }, Ct)).Value;
    }

    private static (IAppPasswords AppPasswords, IServiceProvider Services) Create(
        Action<AppPasswordOptions>? configure = null) {
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero)))
            .AddElarionAppPasswords(configure: configure)
            .AddElarionInMemoryAppPasswordStore()
            .BuildServiceProvider()
            .CreateScope().ServiceProvider;
        return (services.GetRequiredService<IAppPasswords>(), services);
    }

    private sealed class Caller(params (string Type, string Value)[] claims) : ICurrentUser {
        public string UserId => User;
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }

        public IEnumerable<string> GetClaimValues(string type) {
            return claims.Where(claim => claim.Type == type).Select(static claim => claim.Value);
        }
    }
}
