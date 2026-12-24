using AwesomeAssertions;
using Elarion.AppPasswords;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// Replacing an app password (spec 0094, FR-010 to FR-018), over the in-memory store.
/// <c>PostgreSqlMachineCredentialTests</c> holds the durable store to the same rules.
/// </summary>
public sealed class AppPasswordRotationTests {
    private const string User = "user-1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0094_FR010_FR011_TheSuccessorWorksAtOnce_AndTheOldSecretFor24Hours() {
        var (appPasswords, time) = Create();
        var old = (await appPasswords.CreateAsync(User, "Fleet", AppPasswordScope.Dav, Ct)).Value;
        time.Advance(TimeSpan.FromDays(3));

        var issued = (await appPasswords.RotateAsync(User, old.Password.Id, cancellationToken: Ct)).Value;

        issued.Secret.Should().NotBe(old.Secret);
        issued.Password.Name.Should().Be("Fleet");
        issued.Password.Scope.Should().Be(AppPasswordScope.Dav);
        issued.Password.UserId.Should().Be(User);
        issued.Password.ExpiresAt.Should().BeNull();
        issued.Replaced!.Id.Should().Be(old.Password.Id);
        issued.Replaced.ExpiresAt.Should().Be(time.GetUtcNow().AddHours(24));
        issued.ToString().Should().NotContain(issued.Secret);

        (await Verify(appPasswords, issued.Secret))!.ReplacedAt.Should().BeNull();
        (await Verify(appPasswords, old.Secret))!.ReplacedAt.Should().Be(time.GetUtcNow());

        time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        (await Verify(appPasswords, old.Secret)).Should().NotBeNull();
        time.Advance(TimeSpan.FromSeconds(1));
        (await Verify(appPasswords, old.Secret)).Should().BeNull();
        (await Verify(appPasswords, issued.Secret)).Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0094_FR011_TheOverlapComesFromTheOptions_ACallMayGiveAnother_AndTheOldExpiryStaysTheLimit() {
        var (appPasswords, time) = Create(static options => options.RotationOverlap = TimeSpan.FromHours(2));
        var configured = (await appPasswords.CreateAsync(User, "a", AppPasswordScope.Dav, Ct)).Value.Password.Id;
        var asked = (await appPasswords.CreateAsync(User, "b", AppPasswordScope.Dav, Ct)).Value.Password.Id;
        var expiring = (await appPasswords.CreateAsync(User, "c", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow().AddMinutes(10) }, Ct)).Value.Password.Id;

        (await appPasswords.RotateAsync(User, configured, cancellationToken: Ct)).Value.Replaced!.ExpiresAt
            .Should().Be(time.GetUtcNow().AddHours(2));
        (await appPasswords.RotateAsync(User, asked, Overlap(TimeSpan.FromDays(7)), Ct)).Value.Replaced!.ExpiresAt
            .Should().Be(time.GetUtcNow().AddDays(7));
        (await appPasswords.RotateAsync(User, expiring, cancellationToken: Ct)).Value.Replaced!.ExpiresAt
            .Should().Be(time.GetUtcNow().AddMinutes(10), "a rotation never prolongs the old secret");
    }

    [Fact]
    public async Task Spec0094_FR012_AnOverlapOfZero_EndsTheOldOne_AndEveryOneItReplaced() {
        var (appPasswords, _) = Create();
        var first = (await appPasswords.CreateAsync(User, "Fleet", AppPasswordScope.Dav, Ct)).Value;
        var second = (await appPasswords.RotateAsync(User, first.Password.Id, cancellationToken: Ct)).Value;

        var third = (await appPasswords.RotateAsync(User, second.Password.Id, Overlap(TimeSpan.Zero), Ct)).Value;

        third.Replaced.Should().BeNull();
        (await Verify(appPasswords, first.Secret)).Should().BeNull("the leaked secret may be the older one");
        (await Verify(appPasswords, second.Secret)).Should().BeNull();
        (await Verify(appPasswords, third.Secret)).Should().NotBeNull();
        (await appPasswords.ListAsync(User, Ct)).Should().ContainSingle().Which.Id.Should().Be(third.Password.Id);
    }

    [Fact]
    public async Task Spec0094_FR013_TheSuccessorGetsTheSameLifetimeAgain_UnlessTheCallNamesAnExpiry() {
        var (appPasswords, time) = Create();
        var created = time.GetUtcNow();
        var old = (await appPasswords.CreateAsync(User, "90 days", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = created.AddDays(90) }, Ct)).Value;
        time.Advance(TimeSpan.FromDays(80));

        var second = (await appPasswords.RotateAsync(User, old.Password.Id, cancellationToken: Ct)).Value;
        second.Password.ExpiresAt.Should().Be(time.GetUtcNow().AddDays(90));

        var third = (await appPasswords.RotateAsync(User, second.Password.Id,
            new AppPasswordRotateOptions { ExpiresAt = time.GetUtcNow().AddDays(1) }, Ct)).Value;
        third.Password.ExpiresAt.Should().Be(time.GetUtcNow().AddDays(1));

        (await appPasswords.RotateAsync(User, third.Password.Id,
                new AppPasswordRotateOptions { ExpiresAt = time.GetUtcNow() }, Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.InvalidExpiry);
        (await Verify(appPasswords, third.Secret)).Should().NotBeNull("a refused rotation changes nothing");
    }

    [Fact]
    public async Task Spec0094_FR013_ALifetimeWithoutAPracticalEnd_StaysOne() {
        var (appPasswords, time) = Create();
        var old = (await appPasswords.CreateAsync(User, "Forever", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = DateTimeOffset.MaxValue }, Ct)).Value;
        time.Advance(TimeSpan.FromDays(1));

        (await appPasswords.RotateAsync(User, old.Password.Id, cancellationToken: Ct)).Value.Password.ExpiresAt
            .Should().Be(DateTimeOffset.MaxValue);
    }

    [Fact]
    public async Task Spec0094_FR010_AnExpiredAppPassword_CanStillBeRotated_WithoutAnOverlap() {
        var (appPasswords, time) = Create();
        var old = (await appPasswords.CreateAsync(User, "30 days", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow().AddDays(30) }, Ct)).Value;
        time.Advance(TimeSpan.FromDays(31));

        var issued = (await appPasswords.RotateAsync(User, old.Password.Id, cancellationToken: Ct)).Value;

        issued.Replaced.Should().BeNull();
        issued.Password.ExpiresAt.Should().Be(time.GetUtcNow().AddDays(30));
        (await Verify(appPasswords, issued.Secret)).Should().NotBeNull();
        (await Verify(appPasswords, old.Secret)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0094_FR014_AReplacedAppPassword_IsNotRotatedAgain_AndAnothersIsNotFound() {
        var (appPasswords, _) = Create();
        var old = (await appPasswords.CreateAsync(User, "Fleet", AppPasswordScope.Dav, Ct)).Value;
        await appPasswords.RotateAsync(User, old.Password.Id, cancellationToken: Ct);

        (await appPasswords.RotateAsync(User, old.Password.Id, cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.AlreadyReplaced);
        (await appPasswords.RotateAsync("user-2", old.Password.Id, cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.NotFound);
        (await appPasswords.RotateAsync(User, Guid.CreateVersion7(), cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.NotFound);
    }

    [Fact]
    public async Task Spec0094_FR015_ReplacedOnes_DoNotCountTowardTheCap_ButHaveOneOfTheirOwn() {
        var (appPasswords, time) = Create(static options => options.MaxPerUser = 2);
        await appPasswords.CreateAsync(User, "Other", AppPasswordScope.Dav, Ct);
        var current = (await appPasswords.CreateAsync(User, "Fleet", AppPasswordScope.Dav, Ct)).Value.Password.Id;

        current = (await appPasswords.RotateAsync(User, current, cancellationToken: Ct)).Value.Password.Id;
        current = (await appPasswords.RotateAsync(User, current, cancellationToken: Ct)).Value.Password.Id;
        (await appPasswords.RotateAsync(User, current, cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.LimitReached);
        (await appPasswords.CreateAsync(User, "Third", AppPasswordScope.Dav, Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.LimitReached, "two current ones are the cap");

        time.Advance(TimeSpan.FromHours(24));
        (await appPasswords.RotateAsync(User, current, cancellationToken: Ct)).IsSuccess
            .Should().BeTrue("the replaced ones have expired");
    }

    [Fact]
    public async Task Spec0094_FR016_Revoking_EndsTheReplacedOnesToo_AndRevokingAReplacedOneLeavesItsSuccessor() {
        var (appPasswords, _) = Create();
        var first = (await appPasswords.CreateAsync(User, "Fleet", AppPasswordScope.Dav, Ct)).Value;
        var second = (await appPasswords.RotateAsync(User, first.Password.Id, cancellationToken: Ct)).Value;
        var third = (await appPasswords.RotateAsync(User, second.Password.Id, cancellationToken: Ct)).Value;

        (await appPasswords.RevokeAsync(User, second.Password.Id, Ct)).IsSuccess.Should().BeTrue();
        (await Verify(appPasswords, second.Secret)).Should().BeNull();
        (await Verify(appPasswords, first.Secret)).Should().NotBeNull();
        (await Verify(appPasswords, third.Secret)).Should().NotBeNull();

        (await appPasswords.RevokeAsync(User, third.Password.Id, Ct)).IsSuccess.Should().BeTrue();
        (await Verify(appPasswords, third.Secret)).Should().BeNull();
        (await Verify(appPasswords, first.Secret)).Should().BeNull("to its owner the old secret is the same credential");
        (await appPasswords.ListAsync(User, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0094_FR017_TheListing_SaysWhatReplacedWhat_AndTracksTheLastUseOfEach() {
        var (appPasswords, time) = Create();
        var first = (await appPasswords.CreateAsync(User, "Fleet", AppPasswordScope.Dav, Ct)).Value;
        time.Advance(TimeSpan.FromHours(1));
        var second = (await appPasswords.RotateAsync(User, first.Password.Id, cancellationToken: Ct)).Value;
        var replacedAt = time.GetUtcNow();
        time.Advance(TimeSpan.FromHours(1));
        await Verify(appPasswords, first.Secret);
        time.Advance(TimeSpan.FromHours(1));
        var third = (await appPasswords.RotateAsync(User, second.Password.Id, cancellationToken: Ct)).Value;

        var listed = await appPasswords.ListAsync(User, Ct);

        listed.Select(static password => password.Id)
            .Should().Equal(first.Password.Id, second.Password.Id, third.Password.Id);
        listed[0].ReplacedAt.Should().Be(replacedAt);
        listed[0].ReplacedById.Should().Be(third.Password.Id, "every replaced one names the current one");
        listed[0].ExpiresAt.Should().Be(replacedAt.AddHours(24), "a later rotation does not prolong it");
        listed[0].LastUsedAt.Should().Be(replacedAt.AddHours(1));
        listed[1].ReplacedById.Should().Be(third.Password.Id);
        listed[1].LastUsedAt.Should().BeNull();
        listed[2].ReplacedAt.Should().BeNull();
        listed[2].ReplacedById.Should().BeNull();
    }

    [Fact]
    public async Task Spec0094_FR018_ASecret_StartsWithTheHostsPrefix_AndFitsIntoAUrlPath() {
        var (appPasswords, _) = Create(static options => options.SecretPrefix = "acme_");

        for (var i = 0; i < 10; i++)
            (await appPasswords.CreateAsync(User, $"{i}", AppPasswordScope.Dav, Ct)).Value.Secret
                .Should().MatchRegex("^acme_[A-Za-z0-9_-]{49}$");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(366 * 24)]
    public async Task Spec0094_FR011_AnImpossibleOverlap_IsRefused(int hours) {
        var overlap = TimeSpan.FromHours(hours);
        var (appPasswords, _) = Create();
        var id = (await appPasswords.CreateAsync(User, "Fleet", AppPasswordScope.Dav, Ct)).Value.Password.Id;
        var services = new ServiceCollection()
            .AddElarionAppPasswords(configure: options => options.RotationOverlap = overlap).BuildServiceProvider();

        var rotate = async () => await appPasswords.RotateAsync(User, id, Overlap(overlap), Ct);
        var read = () => services.GetRequiredService<IOptions<AppPasswordOptions>>().Value;

        await rotate.Should().ThrowAsync<ArgumentOutOfRangeException>();
        read.Should().Throw<OptionsValidationException>().WithMessage("*RotationOverlap*");
    }

    [Fact]
    public void Spec0094_FR011_TheOverlap_BindsFromConfiguration() {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["AppPasswords:RotationOverlap"] = "2.00:00:00" }).Build();
        var services = new ServiceCollection()
            .AddElarionAppPasswords(configuration.GetSection(AppPasswordOptions.SectionName)).BuildServiceProvider();

        services.GetRequiredService<IOptions<AppPasswordOptions>>().Value.RotationOverlap
            .Should().Be(TimeSpan.FromDays(2));
    }

    private static ValueTask<AppPasswordMatch?> Verify(IAppPasswords appPasswords, string secret) {
        return appPasswords.VerifyAsync(secret, AppPasswordScope.Dav, Ct);
    }

    private static AppPasswordRotateOptions Overlap(TimeSpan overlap) {
        return new AppPasswordRotateOptions { Overlap = overlap };
    }

    private static (IAppPasswords AppPasswords, FakeTimeProvider Time) Create(
        Action<AppPasswordOptions>? configure = null) {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(time)
            .AddElarionAppPasswords(configure: configure)
            .AddElarionInMemoryAppPasswordStore()
            .BuildServiceProvider()
            .CreateScope().ServiceProvider;
        return (services.GetRequiredService<IAppPasswords>(), time);
    }
}
