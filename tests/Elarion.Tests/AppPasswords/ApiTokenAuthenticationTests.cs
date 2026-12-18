using System.Net;
using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// The API token scheme over HTTP (spec 0081): Bearer only for the <c>api</c> scope (FR-006), the app-password scheme
/// never for it (FR-007), and the token's permission ceiling on the principal (FR-012). Forwarding (FR-008) and the
/// ceiling at the operations are covered end to end by <c>ApiTokenEndToEndTests</c>.
/// </summary>
public sealed class ApiTokenAuthenticationTests {
    private static readonly AppPasswordScope Ledger = AppPasswordScope.Api("ledger.read", "ledger:keep");

    private static Task<AppPasswordTestHost> StartAsync(Action<AppPasswordAuthenticationOptions>? configure = null,
        Action<IServiceCollection>? services = null) {
        return AppPasswordTestHost.StartAsync(
            s => {
                s.AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore();
                s.AddSingleton<IPermissionCatalog>(ApiTokenTests.Catalog());
                services?.Invoke(s);
            },
            configureApiTokens: configure ?? (static _ => { }));
    }

    [Fact]
    public async Task Spec0081_FR006_FR012_AnApiToken_OverBearer_SignsItsUserIn_UnderItsCeiling() {
        await using var host = await StartAsync();
        var issued = await host.CreateAsync("user-1", Ledger, "Export");

        var response = await host.GetWithBearerAsync("/api/whoami", issued.Secret);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AppPasswordTestHost.BodyAsync(response)).Should()
            .Be($"user-1|{issued.Password.Id}|api:ledger.read,ledger:keep|Test|ledger.read,ledger:keep");
    }

    [Fact]
    public async Task Spec0081_FR006_NoToken_IsAnsweredWithABearerChallenge() {
        await using var host = await StartAsync(options => options.Realm = "Example API");

        var response = await host.GetWithBearerAsync("/api/whoami", null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer realm=\"Example API\"");
    }

    [Theory]
    [InlineData("elap_wrong")]
    [InlineData("not-a-token")]
    public async Task Spec0081_FR006_ARefusedToken_SaysTheTokenIsInvalid(string token) {
        await using var host = await StartAsync();

        var response = await host.GetWithBearerAsync("/api/whoami", token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer realm=\"API\", error=\"invalid_token\"");
    }

    [Fact]
    public async Task Spec0081_FR006_ACalendarAppsPasswordOrAFeedToken_IsNoApiToken() {
        await using var host = await StartAsync();
        var dav = await host.CreateAsync("user-1", AppPasswordScope.Dav);
        var feed = await host.CreateAsync("user-1", AppPasswordScope.CalendarFeed("shifts", "u-1"));

        (await host.GetWithBearerAsync("/api/whoami", dav.Secret)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetWithBearerAsync("/api/whoami", feed.Secret)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0081_FR006_AnApiToken_IsRefused_OnceItExpired_OrWasRevoked() {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var host = await StartAsync(services: s => s.AddSingleton<TimeProvider>(time));
        var expiring = await host.CreateAsync("user-1", Ledger, "Short",
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow().AddHours(1) });
        var revoked = await host.CreateAsync("user-1", Ledger, "Revoked");
        (await host.GetWithBearerAsync("/api/whoami", expiring.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);

        time.Advance(TimeSpan.FromHours(1));
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IAppPasswords>()
                .RevokeAsync("user-1", revoked.Password.Id, TestContext.Current.CancellationToken);

        var expired = await host.GetWithBearerAsync("/api/whoami", expiring.Secret);
        expired.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        expired.Headers.WwwAuthenticate.ToString().Should().Contain("error=\"invalid_token\"");
        (await host.GetWithBearerAsync("/api/whoami", revoked.Secret)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0081_FR007_AnApiToken_NeverWorksOnTheDavRoutes() {
        await using var host = await StartAsync();
        var issued = await host.CreateAsync("user-1", Ledger, "Export");

        (await host.GetAsync("/dav/whoami", "user-1", issued.Secret)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "an API token is no Basic password");
        (await host.GetWithBearerAsync("/dav/whoami", issued.Secret)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "the app-password scheme reads no Bearer token");
    }

    [Fact]
    public async Task Spec0081_FR007_AVerifierThatReturnsAnApiMatch_StillCannotSignInOverBasic() {
        await using var host = await AppPasswordTestHost.StartAsync(
            s => s.AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore(),
            options => options.Events.OnVerifyCredential = static _ => ValueTask.FromResult<AppPasswordMatch?>(
                new AppPasswordMatch { Id = "x", UserId = "user-1", Scope = AppPasswordScope.Api("ledger.read") }));

        (await host.GetAsync("/dav/whoami", "user-1", "anything")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0081_ASchemeThatForwardsToItself_DoesNotStart() {
        var start = () => StartAsync(options =>
            options.ForwardWithoutCredentialTo = ApiTokenAuthenticationDefaults.AuthenticationScheme);

        await start.Should().ThrowAsync<OptionsValidationException>().WithMessage("*forward*itself*");
    }
}
