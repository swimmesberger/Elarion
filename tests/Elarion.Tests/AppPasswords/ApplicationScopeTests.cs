using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// Scopes the application defines, without HTTP (spec 0094, FR-026), the ceiling that admits nothing (FR-028) and how a
/// challenge is written (FR-024).
/// </summary>
public sealed class ApplicationScopeTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0094_FR026_AnApplicationScope_IsANameAndAnArgument_AndReadsBack() {
        var scope = AppPasswordScope.Application("registry", "pull,push=acme/web:*");

        scope.Value.Should().Be("registry:pull,push=acme/web:*");
        scope.Kind.Should().Be(AppPasswordScopeKind.Application);
        scope.Name.Should().Be("registry");
        scope.Argument.Should().Be("pull,push=acme/web:*");
        scope.Permissions.Should().BeEmpty();
        AppPasswordScope.Parse(scope.Value).Should().Be(scope);
        AppPasswordScope.Application("webhooks").Value.Should().Be("webhooks");
        AppPasswordScope.Application("webhooks").Argument.Should().BeNull();
    }

    [Fact]
    public void Spec0094_FR026_ElarionsScopes_HaveANameAndAnArgumentToo() {
        AppPasswordScope.Dav.Name.Should().Be("dav");
        AppPasswordScope.Dav.Argument.Should().BeNull();
        AppPasswordScope.Api("ledger.read").Name.Should().Be("api");
        AppPasswordScope.CalendarFeed("shifts", "u-1").Argument.Should().Be("shifts.u-1");
    }

    [Theory]
    [InlineData("dav", null)]
    [InlineData("api", "ledger.read")]
    [InlineData("calendar-feed", "shifts.u-1")]
    [InlineData("", null)]
    [InlineData("Registry", null)]
    [InlineData("re:gistry", null)]
    [InlineData("registry", "")]
    [InlineData("registry", "has space")]
    [InlineData("registry", "ümlaut")]
    public void Spec0094_FR026_ElarionsNames_AndOtherCharacters_AreRefused(string name, string? argument) {
        var create = () => AppPasswordScope.Application(name, argument);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Spec0094_FR026_ANameOrAValueThatIsTooLong_IsRefused() {
        var name = () => AppPasswordScope.Application(new string('a', AppPasswordScope.MaxNameLength + 1));
        var value = () => AppPasswordScope.Application("a", new string('b', AppPasswordScope.MaxLength));

        name.Should().Throw<ArgumentException>();
        value.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Spec0094_FR026_AnApplicationScope_VerifiesByItself_ByAPredicate_AndNeverByItsKind() {
        await using var services = new ServiceCollection()
            .AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var appPasswords = scope.ServiceProvider.GetRequiredService<IAppPasswords>();
        var registry = AppPasswordScope.Application("registry", "pull=acme/web");
        var secret = (await appPasswords.CreateAsync("user-1", "Laptop", registry, Ct)).Value.Secret;

        (await appPasswords.VerifyAsync(secret, registry, Ct)).Should().NotBeNull();
        (await appPasswords.VerifyAsync(secret, static candidate => candidate.Name == "registry", Ct))!.Scope
            .Should().Be(registry);
        (await appPasswords.VerifyAsync(secret, AppPasswordScope.Application("registry"), Ct)).Should().BeNull();
        (await appPasswords.VerifyAsync(secret, AppPasswordScopeKind.Application, Ct))
            .Should().BeNull("a caller that takes any application scope would take one it does not know");
    }

    [Fact]
    public void Spec0094_FR028_ACeilingOfNothing_AdmitsNothing() {
        var user = new CeilingUser(PermissionCeiling.Nothing);

        PermissionCeiling.Applies(user).Should().BeTrue();
        PermissionCeiling.Admits(user, null, "ledger.read").Should().BeFalse();
        PermissionCeiling.Admits(user, null, PermissionCeiling.Nothing).Should().BeFalse();
        PermissionCeiling.Admits(new CeilingUser(PermissionCeiling.Nothing, "ledger.read"), null, "ledger.read")
            .Should().BeTrue();
    }

    [Fact]
    public void Spec0094_FR024_AChallenge_StaysOneWellFormedChallenge_WhateverAValueHolds() {
        var challenge = new AppPasswordChallenge("Bearer") {
            Parameters = {
                ["realm"] = "https://example.com/token",
                ["scope"] = "repository:a\", error=\"x\\:pull\r\nSet-Cookie: a=b ü",
            },
        };
        challenge.Parameters["Realm"] = "changed";

        challenge.ToString().Should()
            .Be("Bearer realm=\"changed\", scope=\"repository:a\\\", error=\\\"x\\\\:pull??Set-Cookie: a=b ?\"");
        new AppPasswordChallenge("Negotiate").ToString().Should().Be("Negotiate");
    }

    [Fact]
    public void Spec0094_FR024_ANameThatIsNoToken_IsRefused() {
        var scheme = () => new AppPasswordChallenge("Bearer realm=\"x\"");
        var parameter = () => new AppPasswordChallenge("Bearer") { Parameters = { ["a b"] = "c" } }.ToString();

        scheme.Should().Throw<ArgumentException>();
        parameter.Should().Throw<InvalidOperationException>();
    }

    private sealed class CeilingUser(params string[] ceiling) : ICurrentUser {
        public string UserId => "user-1";
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }

        public IEnumerable<string> GetClaimValues(string type) {
            return type == PermissionCeiling.ClaimType ? ceiling : [];
        }
    }
}
