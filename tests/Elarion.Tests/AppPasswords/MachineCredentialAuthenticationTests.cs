using System.Net;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Elarion.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// The API token scheme for machines and command-line tools over HTTP (spec 0094): how a token arrives (FR-019 to FR-022),
/// the challenge (FR-023 to FR-025), application scopes (FR-027 to FR-029) and the principal of a service account (FR-007).
/// What such a caller may do at compiled operations is covered by <c>ApiTokenEndToEndTests</c>.
/// </summary>
public sealed class MachineCredentialAuthenticationTests {
    private const string Path = "/api/whoami";
    private const string KeyHeader = "X-Api-Key";

    private static readonly AppPasswordScope Ledger = AppPasswordScope.Api("ledger.read");
    private static readonly AppPasswordScope Registry = AppPasswordScope.Application("registry", "pull=acme/web");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0094_FR019_FR020_WithItsDefaults_TheSchemeReadsBearerOnly() {
        await using var host = await StartAsync();
        var token = (await host.CreateAsync("user-1", Ledger)).Secret;

        (await host.GetWithBearerAsync(Path, token)).StatusCode.Should().Be(HttpStatusCode.OK);
        var basic = await host.GetAsync(Path, "any", token);
        basic.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        basic.Headers.WwwAuthenticate.ToString().Should().Be("Bearer realm=\"API\"", "Basic was not even read");
        (await SendAsync(host, header: token)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0094_FR019_WithAcceptBasic_ThePasswordIsTheToken_AndAnyUserNameDoes() {
        await using var host = await StartAsync(static options => options.AcceptBasic = true);
        var issued = await host.CreateAsync("user-1", Ledger);

        foreach (var userName in new[] { "", "token", "someone@example.com" }) {
            var response = await host.GetAsync(Path, userName, issued.Secret);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await AppPasswordTestHost.BodyAsync(response)).Should()
                .Be($"user-1|{issued.Password.Id}|api:ledger.read|Test|ledger.read", "the ceiling is the same as over Bearer");
        }

        (await host.GetAsync(Path, "token", "elap_wrong")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Spec0094_FR019_WithABasicUserName_OnlyThatOneDoes() {
        await using var host = await StartAsync(static options => {
            options.AcceptBasic = true;
            options.BasicUserName = "token";
        });
        var token = (await host.CreateAsync("user-1", Ledger)).Secret;

        (await host.GetAsync(Path, "token", token)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetAsync(Path, "Token", token)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Path, "user-1", token)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("Basic")]
    [InlineData("Basic not-base64!")]
    [InlineData("Basic bm9jb2xvbg==")]
    [InlineData("Basic dXNlcjo=")]
    public async Task Spec0094_FR019_AMalformedOrEmptyBasicCredential_IsRefused(string authorization) {
        await using var host = await StartAsync(static options => options.AcceptBasic = true);

        (await SendAsync(host, authorization)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0094_FR020_ANamedHeader_HoldsTheToken_AndDecidesAlone() {
        await using var host = await StartAsync(static options => options.TokenHeaders.Add(KeyHeader));
        var mine = await host.CreateAsync("user-1", Ledger);
        var other = await host.CreateAsync("user-2", Ledger);

        var response = await SendAsync(host, header: mine.Secret);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AppPasswordTestHost.BodyAsync(response)).Should().StartWith("user-1|").And.EndWith("|ledger.read");

        var both = await SendAsync(host, "Bearer " + other.Secret, mine.Secret);
        (await AppPasswordTestHost.BodyAsync(both)).Should().StartWith("user-1|", "the header the host named wins");
        (await SendAsync(host, "Bearer " + other.Secret, "elap_wrong")).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "a refused header does not fall back to another credential");
        (await SendAsync(host, "Bearer " + other.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Spec0094_FR021_ACalendarAppsPasswordOrAFeedToken_IsRefusedHoweverItArrives() {
        await using var host = await StartAsync(static options => {
            options.AcceptBasic = true;
            options.TokenHeaders.Add(KeyHeader);
            options.AcceptScope("registry", static _ => ValueTask.FromResult(AppPasswordScopeResult.Accept()));
        });
        var dav = (await host.CreateAsync("user-1", AppPasswordScope.Dav)).Secret;
        var feed = (await host.CreateAsync("user-1", AppPasswordScope.CalendarFeed("shifts", "u-1"))).Secret;

        foreach (var secret in new[] { dav, feed }) {
            (await host.GetWithBearerAsync(Path, secret)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await host.GetAsync(Path, "user-1", secret)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await SendAsync(host, header: secret)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        (await host.GetAsync("/dav/whoami", "user-1", dav)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Spec0094_FR021_AReplacedVerifier_CannotWidenWhatTheSchemeTakes() {
        await using var host = await StartAsync(static options => {
            options.AcceptBasic = true;
            options.Events.OnVerifyCredential = static context => ValueTask.FromResult<AppPasswordMatch?>(
                new AppPasswordMatch { Id = "x", UserId = "user-1", Scope = AppPasswordScope.Parse(context.Secret) });
        });

        (await host.GetAsync(Path, "any", "api:ledger.read")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetAsync(Path, "any", "dav")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Path, "any", "calendar-feed:shifts.u-1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Path, "any", "registry:pull")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0094_FR021_TheAppPasswordScheme_RefusesApiAndApplicationScopes() {
        await using var host = await StartAsync();
        var api = (await host.CreateAsync("user-1", Ledger)).Secret;
        var application = (await host.CreateAsync("user-1", Registry)).Secret;

        (await host.GetAsync("/dav/whoami", "user-1", api)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetAsync("/dav/whoami", "user-1", application)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetAsync($"/dav/feeds/{application}.ics")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Spec0094_FR022_OnlyARequestWithoutAnyCredentialTheSchemeReads_IsForwarded() {
        await using var host = await StartAsync(static options => {
            options.AcceptBasic = true;
            options.TokenHeaders.Add(KeyHeader);
            options.ForwardWithoutCredentialTo = AppPasswordTestHost.BrowserScheme;
        });
        var token = (await host.CreateAsync("user-1", Ledger)).Secret;

        (await AppPasswordTestHost.BodyAsync(await host.GetAsync(Path, browserUser: "browser-user")))
            .Should().StartWith("browser-user|");
        (await SendAsync(host, header: token, browserUser: "browser-user")).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var refused in new[] {
                     await SendAsync(host, "Bearer elap_wrong", browserUser: "browser-user"),
                     await SendAsync(host, "Basic " + Encode("any:elap_wrong"), browserUser: "browser-user"),
                     await SendAsync(host, header: "elap_wrong", browserUser: "browser-user"),
                 })
            refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a refused token does not become the browser's user");
    }

    [Fact]
    public async Task Spec0094_FR025_WithAcceptBasic_TheChallengeOffersBoth() {
        await using var host = await StartAsync(static options => options.AcceptBasic = true);

        var missing = await host.GetWithBearerAsync(Path, null);
        var refused = await host.GetAsync(Path, "any", "elap_wrong");

        Challenges(missing).Should().Equal("Bearer realm=\"API\"", "Basic realm=\"API\", charset=\"UTF-8\"");
        Challenges(refused).Should().Equal(
            "Bearer realm=\"API\", error=\"invalid_token\"", "Basic realm=\"API\", charset=\"UTF-8\"");
    }

    [Fact]
    public async Task Spec0094_FR023_TheHost_ReplacesTheChallenge_FromTheRequest() {
        await using var host = await StartAsync(static options => options.Events.OnChallenge = static context => {
            context.Challenges.Clear();
            context.Challenges.Add(new AppPasswordChallenge("Bearer") {
                Parameters = {
                    ["realm"] = "https://example.com/token",
                    ["service"] = "example.com",
                    ["scope"] = $"repository:{context.Request.Query["name"]}:pull",
                },
            });
            return ValueTask.CompletedTask;
        });

        var plain = await host.GetWithBearerAsync(Path + "?name=web", null);
        var hostile = await host.GetWithBearerAsync(Path + "?name=" + Uri.EscapeDataString("a\", realm=\"evil\r\nX: ü"), null);

        plain.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Challenges(plain).Should().Equal(
            "Bearer realm=\"https://example.com/token\", service=\"example.com\", scope=\"repository:web:pull\"");
        hostile.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Challenges(hostile).Should().Equal(
            "Bearer realm=\"https://example.com/token\", service=\"example.com\", "
            + "scope=\"repository:a\\\", realm=\\\"evil??X: ?:pull\"");
    }

    [Fact]
    public async Task Spec0094_FR023_TheHook_SeesARefusal_AddsAParameter_AndWritesABody() {
        await using var host = await StartAsync(static options => options.Events.OnChallenge = static async context => {
            context.Challenges[0].Parameters["error_description"] =
                context.AuthenticateFailure is null ? "no token" : "refused";
            context.Apply();
            await context.Response.WriteAsync("sign in first", context.CancellationToken);
        });

        var missing = await host.GetWithBearerAsync(Path, null);
        var refused = await host.GetWithBearerAsync(Path, "elap_wrong");

        missing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Challenges(missing).Should().Equal("Bearer realm=\"API\", error_description=\"no token\"");
        (await AppPasswordTestHost.BodyAsync(missing)).Should().Be("sign in first");
        Challenges(refused).Should().Equal("Bearer realm=\"API\", error=\"invalid_token\", error_description=\"refused\"");
    }

    [Fact]
    public async Task Spec0094_FR023_TheHook_AnswersItself_AndRunsForTheAppPasswordSchemeToo() {
        await using var host = await StartAsync(
            configureAppPasswords: static options => options.Events.OnChallenge = static context => {
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status418ImATeapot;
                return ValueTask.CompletedTask;
            });

        var dav = await host.GetAsync("/dav/whoami");
        var feed = await host.GetAsync("/dav/feeds/unknown.ics");

        dav.StatusCode.Should().Be((HttpStatusCode)StatusCodes.Status418ImATeapot);
        dav.Headers.WwwAuthenticate.Should().BeEmpty();
        feed.StatusCode.Should().Be(HttpStatusCode.NotFound, "a refused feed URL is a feed that does not exist");
    }

    [Fact]
    public async Task Spec0094_FR027_AnApplicationScope_IsTakenOnlyWhereNamed_AndOnlyWhenItsCheckAdmitsIt() {
        await using var refusing = await StartAsync();
        var elsewhere = (await refusing.CreateAsync("user-1", Registry)).Secret;
        (await refusing.GetWithBearerAsync(Path, elsewhere)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "a scheme that names no application scope takes none");

        await using var host = await StartAsync(static options => options.AcceptScope("registry", static context =>
            ValueTask.FromResult(context.Match.Scope.Argument == $"pull={context.Request.Query["name"]}"
                ? AppPasswordScopeResult.Accept("ledger.read", "ledger:keep")
                : AppPasswordScopeResult.Refuse)));
        var issued = await host.CreateAsync("user-1", Registry);
        var other = (await host.CreateAsync("user-1", AppPasswordScope.Application("webhooks"))).Secret;

        var admitted = await host.GetWithBearerAsync(Path + "?name=acme/web", issued.Secret);
        admitted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AppPasswordTestHost.BodyAsync(admitted)).Should()
            .Be($"user-1|{issued.Password.Id}|registry:pull=acme/web|Test|ledger.read,ledger:keep");
        (await host.GetWithBearerAsync(Path + "?name=acme/other", issued.Secret)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetWithBearerAsync(Path + "?name=acme/web", other)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0094_FR028_ACheckThatNamesNoPermission_GivesACeilingThatAdmitsNothing() {
        ClaimsPrincipal? principal = null;
        await using var host = await StartAsync(options => {
            options.AcceptScope("registry", static _ => ValueTask.FromResult(AppPasswordScopeResult.Accept()));
            options.Events.OnAuthenticated = context => {
                principal = context.Principal;
                return ValueTask.CompletedTask;
            };
        });

        (await host.GetWithBearerAsync(Path, (await host.CreateAsync("user-1", Registry)).Secret)).StatusCode
            .Should().Be(HttpStatusCode.OK);

        principal!.FindAll(PermissionCeiling.ClaimType).Should().ContainSingle()
            .Which.Value.Should().Be(PermissionCeiling.Nothing);
    }

    [Fact]
    public async Task Spec0094_FR029_ASchemeForApplicationScopesOnly_RefusesApiTokens() {
        await using var host = await StartAsync(static options => {
            options.AcceptApiScope = false;
            options.AcceptScope("registry", static _ => ValueTask.FromResult(AppPasswordScopeResult.Accept()));
        });

        (await host.GetWithBearerAsync(Path, (await host.CreateAsync("user-1", Ledger)).Secret)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetWithBearerAsync(Path, (await host.CreateAsync("user-1", Registry)).Secret)).StatusCode
            .Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Spec0094_FR007_AServiceAccount_SignsInAsItself_WithItsNameAndRoles_UnderTheHostsClaimTypes() {
        ClaimsPrincipal? principal = null;
        await using var host = await StartAsync(
            options => options.Events.OnAuthenticated = context => {
                principal = context.Principal;
                return ValueTask.CompletedTask;
            },
            static services => services.AddSingleton(new ClaimsCurrentUserOptions {
                UserIdClaimType = "uid", RoleClaimType = "groups",
            }));
        var (account, issued) = await CreateServiceAccountTokenAsync(host, "robot", "reader");

        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);

        principal!.FindFirst("uid")!.Value.Should().Be(account.Id.ToString());
        principal.Identity!.Name.Should().Be("build-server");
        principal.FindAll("groups").Select(static claim => claim.Value).Should().Equal("robot", "reader");
        principal.IsInRole("robot").Should().BeTrue();
        principal.FindFirst(AppPasswordClaimTypes.PrincipalKind)!.Value.Should().Be(AppPasswordClaimTypes.ServiceAccountKind);
        principal.FindAll(PermissionCeiling.ClaimType).Select(static claim => claim.Value).Should().Equal("ledger.read");

        await host.GetWithBearerAsync(Path, (await host.CreateAsync("user-1", Ledger)).Secret);
        principal.FindFirst(AppPasswordClaimTypes.PrincipalKind)!.Value.Should().Be(AppPasswordClaimTypes.UserKind);
    }

    [Fact]
    public async Task Spec0094_FR005_FR007_ADisabledServiceAccount_IsRefused_AndAHostMayRefuseOneItself() {
        await using var host = await StartAsync(static options => {
            var create = options.Events.OnCreateServiceAccountPrincipal;
            options.Events.OnCreateServiceAccountPrincipal = context =>
                context.Request.Query.ContainsKey("refuse")
                    ? ValueTask.FromResult<ClaimsPrincipal?>(null)
                    : create(context);
        });
        var (account, issued) = await CreateServiceAccountTokenAsync(host);

        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetWithBearerAsync(Path + "?refuse", issued.Secret)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);

        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IServiceAccounts>().DisableAsync(account.Id, Ct);
        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0094_FR007_AReplacedVerifier_ThatNamesNoAccount_SignsNoServiceAccountIn() {
        await using var host = await StartAsync(static options =>
            options.Events.OnVerifyCredential = static _ => ValueTask.FromResult<AppPasswordMatch?>(new AppPasswordMatch {
                Id = "x", UserId = "robot", PrincipalKind = AppPasswordPrincipalKind.ServiceAccount, Scope = Ledger,
            }));

        (await host.GetWithBearerAsync(Path, "anything")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0094_FR011_DuringTheOverlap_BothSecretsSignIn_AndTheHostSeesWhichIsReplaced() {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var replaced = new List<bool>();
        await using var host = await StartAsync(
            options => options.Events.OnAuthenticated = context => {
                replaced.Add(context.Match.ReplacedAt is not null);
                return ValueTask.CompletedTask;
            },
            services => services.AddSingleton<TimeProvider>(time));
        var old = await host.CreateAsync("user-1", Ledger);
        AppPasswordIssued issued;
        await using (var scope = host.Services.CreateAsyncScope())
            issued = (await scope.ServiceProvider.GetRequiredService<IAppPasswords>()
                .RotateAsync("user-1", old.Password.Id, cancellationToken: Ct)).Value;

        (await host.GetWithBearerAsync(Path, old.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
        replaced.Should().Equal(true, false);

        time.Advance(TimeSpan.FromHours(24));
        (await host.GetWithBearerAsync(Path, old.Secret)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Spec0107_FR005_FR006_TheHolder_IsTwoClaims_AndChangesNothingElse() {
        var principals = new List<ClaimsPrincipal>();
        await using var host = await StartAsync(options => options.Events.OnAuthenticated = context => {
            principals.Add(context.Principal);
            return ValueTask.CompletedTask;
        });
        var held = await host.CreateAsync("user-1", Ledger, options: new AppPasswordCreateOptions {
            Holder = new AppPasswordHolder("agent-session", "8f3a"),
        });
        var without = await host.CreateAsync("user-1", Ledger);

        (await host.GetWithBearerAsync(Path, held.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetWithBearerAsync(Path, without.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);

        principals[0].FindAll("elarion:app_password_holder_kind").Should().ContainSingle()
            .Which.Value.Should().Be("agent-session");
        principals[0].FindAll("elarion:app_password_holder_id").Should().ContainSingle().Which.Value.Should().Be("8f3a");
        Others(principals[0]).Should().Equal(Others(principals[1]), "the owner, the scope and the ceiling are the same");
        principals[1].Claims.Should().NotContain(static claim => claim.Type.Contains("holder"));

        static IEnumerable<string> Others(ClaimsPrincipal principal) {
            return principal.Claims
                .Where(static claim => claim.Type != AppPasswordClaimTypes.Id && !claim.Type.Contains("holder"))
                .Select(static claim => $"{claim.Type}={claim.Value}");
        }
    }

    [Fact]
    public async Task Spec0107_FR005_TheAppPasswordScheme_AndAReplacedVerifier_NameAHolderToo() {
        AppPasswordHolder? seen = null;
        await using var host = await StartAsync(
            static options => options.Events.OnVerifyCredential = static _ => ValueTask.FromResult<AppPasswordMatch?>(
                new AppPasswordMatch {
                    Id = "x", UserId = "user-1", Scope = Ledger, Holder = new AppPasswordHolder("build-job", "42"),
                }),
            configureAppPasswords: options => options.Events.OnAuthenticated = context => {
                seen = Holder(context.Principal);
                return ValueTask.CompletedTask;
            });
        var dav = await host.CreateAsync("user-1", AppPasswordScope.Dav, options: new AppPasswordCreateOptions {
            Holder = new AppPasswordHolder("agent-session", "8f3a"),
        });

        (await host.GetAsync("/dav/whoami", "user-1", dav.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
        seen.Should().Be(new AppPasswordHolder("agent-session", "8f3a"));
        (await host.GetWithBearerAsync(Path, "anything")).StatusCode.Should().Be(HttpStatusCode.OK);

        static AppPasswordHolder Holder(ClaimsPrincipal principal) {
            return new AppPasswordHolder(principal.FindFirst(AppPasswordClaimTypes.HolderKind)!.Value,
                principal.FindFirst(AppPasswordClaimTypes.HolderId)!.Value);
        }
    }

    public static TheoryData<string, Action<ApiTokenAuthenticationOptions>> OptionsThatContradictThemselves => new() {
        { "*BasicUserName*AcceptBasic*", static options => options.BasicUserName = "token" },
        { "*TokenHeaders*Authorization*", static options => options.TokenHeaders.Add("authorization") },
        { "*TokenHeaders*Cookie*", static options => options.TokenHeaders.Add("Cookie") },
        { "*TokenHeaders*X Api Key*", static options => options.TokenHeaders.Add("X Api Key") },
        { "*accepts no scope*", static options => options.AcceptApiScope = false },
        { "*Realm*", static options => options.Realm = "a\"b" },
    };

    [Theory]
    [MemberData(nameof(OptionsThatContradictThemselves))]
    public async Task Spec0094_FR029_OptionsThatContradictThemselves_FailTheStart(string message,
        Action<ApiTokenAuthenticationOptions> configure) {
        var start = () => StartAsync(configure);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public void Spec0094_FR027_AnApplicationScope_IsNamedOnce_AndNeverElarionsOwn() {
        var options = new ApiTokenAuthenticationOptions();
        options.AcceptScope("registry", static _ => ValueTask.FromResult(AppPasswordScopeResult.Refuse));

        foreach (var name in new[] { "registry", "dav", "calendar-feed", "api", "Not A Name" }) {
            var accept = () => options.AcceptScope(name, static _ => ValueTask.FromResult(AppPasswordScopeResult.Refuse));
            accept.Should().Throw<ArgumentException>();
        }

        var empty = () => AppPasswordScopeResult.Accept("ledger.read", "");
        empty.Should().Throw<ArgumentException>("an empty name would read as a ceiling of nothing");
    }

    private static Task<AppPasswordTestHost> StartAsync(Action<ApiTokenAuthenticationOptions>? configure = null,
        Action<IServiceCollection>? services = null,
        Action<AppPasswordAuthenticationOptions>? configureAppPasswords = null) {
        return AppPasswordTestHost.StartAsync(
            s => {
                s.AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore();
                s.AddSingleton<IPermissionCatalog>(ApiTokenTests.Catalog());
                services?.Invoke(s);
            },
            configureAppPasswords,
            configureApiTokens: configure ?? (static _ => { }));
    }

    private static async Task<(ServiceAccount Account, AppPasswordIssued Issued)> CreateServiceAccountTokenAsync(
        AppPasswordTestHost host, params string[] roles) {
        await using var scope = host.Services.CreateAsyncScope();
        var account = (await scope.ServiceProvider.GetRequiredService<IServiceAccounts>()
            .CreateAsync(new ServiceAccountDetails { Name = "build-server", Roles = roles }, Ct)).Value;
        var issued = (await scope.ServiceProvider.GetRequiredService<IAppPasswords>()
            .CreateAsync(AppPasswordOwner.ServiceAccount(account.Id), "CI", Ledger, cancellationToken: Ct)).Value;
        return (account, issued);
    }

    private static Task<HttpResponseMessage> SendAsync(AppPasswordTestHost host, string? authorization = null,
        string? header = null, string? browserUser = null) {
        var request = new HttpRequestMessage(HttpMethod.Get, Path);
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (header is not null) request.Headers.Add(KeyHeader, header);
        if (browserUser is not null) request.Headers.Add(AppPasswordTestHost.BrowserUserHeader, browserUser);
        return host.Client.SendAsync(request, Ct);
    }

    private static string Encode(string value) {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    private static IReadOnlyList<string> Challenges(HttpResponseMessage response) {
        return response.Headers.NonValidated.TryGetValues("WWW-Authenticate", out var values) ? [.. values] : [];
    }
}
