using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// API tokens against the operations of a compiled application (spec 0081, the P1 scenarios): a token runs the
/// operations a permission in it admits, as its user, holding no more than both, and the browser keeps its own scheme
/// on the same routes (FR-008). A module requires no role (ELAUTH015), so the role, claim and policy cases of FR-011
/// are covered by <c>PermissionCeilingTests</c>.
/// </summary>
public sealed class ApiTokenEndToEndTests {
    private const string Browser = "Browser";
    private const string BrowserUserHeader = "X-Browser-User";

    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Identity;
        using Elarion.Abstractions.Modules;

        namespace Sample.Ledger {
            [AppModule("Ledger")]
            [PermissionSet("keep", "Keep the books", Permissions = ["ledger.read", "ledger.book"])]
            [PermissionSet("audit", "Audit the books", Permissions = ["ledger.audit"])]
            public static partial class LedgerModule;

            [Operation(Transports = OperationTransports.None)]
            [RequirePermission("ledger", "read")]
            [HttpEndpoint("ledger/entries")]
            public sealed class ListEntries : IHandler<ListEntries.Query, Result<ListEntries.Response>> {
                public sealed record Query : IQuery;
                public sealed record Response(int Count, [property: VisibleWith("ledger", "audit")] string? Auditor);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(3, "the auditor"));
            }

            [Operation(Transports = OperationTransports.None)]
            [RequirePermission("ledger", "book")]
            [HttpEndpoint("ledger/balance")]
            public sealed class GetBalance : IHandler<GetBalance.Query, Result<GetBalance.Response>> {
                public sealed record Query : IQuery;
                public sealed record Response(decimal Amount);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(1m));
            }

            [Operation(Transports = OperationTransports.None)]
            [RequirePermission("ledger", "audit")]
            [HttpEndpoint("ledger/audit")]
            public sealed class GetAudit : IHandler<GetAudit.Query, Result<GetAudit.Response>> {
                public sealed record Query : IQuery;
                public sealed record Response(int Findings);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(0));
            }

            [Operation(Transports = OperationTransports.None)]
            [RequireAuthenticated]
            [HttpEndpoint("me")]
            public sealed class GetMe(ICurrentUser user) : IHandler<GetMe.Query, Result<GetMe.Response>> {
                public sealed record Query : IQuery;
                public sealed record Response(string Id);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(user.UserId));
            }

            [Operation(Transports = OperationTransports.None)]
            [AllowAnonymous]
            [HttpEndpoint("ping")]
            public sealed class Ping : IHandler<Ping.Query, Result<Ping.Response>> {
                public sealed record Query : IQuery;
                public sealed record Response(bool Pong);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(true));
            }
        }
        """;

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Host =
        new(static () => CompiledWebApplication.Compile("ApiTokenEndToEnd", Source));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0081_AToken_RunsWhatItNames_AsItsUser() {
        await using var host = await StartAsync();
        var token = await host.CreateTokenAsync("keeper", "ledger:keep");

        var balance = await host.GetAsync("/api/ledger/balance", token);
        var entries = await host.GetAsync("/api/ledger/entries", token);

        balance.StatusCode.Should().Be(HttpStatusCode.OK, "the set in the token contains ledger.book");
        entries.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Spec0081_TheTokenHoldsNoMoreThanItNames() {
        await using var host = await StartAsync();
        var token = await host.CreateTokenAsync("keeper", "ledger.read");

        var entries = await host.GetAsync("/api/ledger/entries", token);
        var audit = await host.GetAsync("/api/ledger/audit", token);
        var asBrowser = await host.GetAsync("/api/ledger/entries", browserUser: "keeper");

        entries.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(entries))["auditor"].Should().BeNull("the user may audit, the token does not name it");
        audit.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Json(asBrowser))["auditor"]!.GetValue<string>().Should()
            .Be("the auditor", "the same user without a token sees the member");
    }

    [Fact]
    public async Task Spec0081_TheTokenHoldsNoMoreThanItsUser_AndFollowsItsUsersGrants() {
        await using var host = await StartAsync();
        host.Roles["newcomer"] = [];
        var token = await host.CreateTokenAsync("newcomer", "ledger.read");

        var before = await host.GetAsync("/api/ledger/entries", token);
        host.Roles["newcomer"] = ["staff"];
        var after = await host.GetAsync("/api/ledger/entries", token);

        before.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        after.StatusCode.Should().Be(HttpStatusCode.OK, "the overlap is computed on every request");
    }

    [Fact]
    public async Task Spec0081_FR011_OperationsNoPermissionGuards_RefuseAToken_AnonymousOnesDoNot() {
        await using var host = await StartAsync();
        var token = await host.CreateTokenAsync("keeper", "ledger.read");

        (await host.GetAsync("/api/me", token)).StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an operation that only requires a signed-in caller cannot be cut to the token");
        (await host.GetAsync("/api/ping", token)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Spec0081_FR008_TheBrowser_KeepsItsSchemeOnTheSameRoutes() {
        await using var host = await StartAsync();

        (await host.GetAsync("/api/me", browserUser: "keeper")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetAsync("/api/ledger/audit", browserUser: "keeper")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0081_ARefusedToken_SignsNobodyIn() {
        await using var host = await StartAsync();

        (await host.GetAsync("/api/ledger/entries", "elap_unknown")).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) {
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
    }

    private static async Task<TestApplication> StartAsync() {
        var roles = new ConcurrentDictionary<string, string[]>(StringComparer.Ordinal) {
            ["keeper"] = ["staff", "admin"]
        };
        var app = Host.Value(builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddElarionAuthorization(grants => grants
                .Grant("staff", "ledger:keep", "ledger:audit")
                .GrantAll("admin"));
            builder.Services.AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore();
            builder.Services.AddSingleton(roles);
            builder.Services.AddAuthentication(ApiTokenAuthenticationDefaults.AuthenticationScheme)
                .AddScheme<AuthenticationSchemeOptions, BrowserHandler>(Browser, null)
                .AddElarionApiTokenAuthentication(options => {
                    options.ForwardWithoutCredentialTo = Browser;
                    options.Events.OnCreatePrincipal = static context => ValueTask.FromResult<ClaimsPrincipal?>(
                        Principal(context.Match.UserId,
                            context.Services.GetRequiredService<ConcurrentDictionary<string, string[]>>(),
                            "Test"));
                });
        });
        await app.StartAsync(Ct);
        return new TestApplication(app, roles);
    }

    private static ClaimsPrincipal Principal(string userId, ConcurrentDictionary<string, string[]> roles,
        string authenticationType) {
        var identity = new ClaimsIdentity(authenticationType);
        identity.AddClaim(new Claim("sub", userId));
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId));
        foreach (var role in roles.GetValueOrDefault(userId, []))
            identity.AddClaim(new Claim(ClaimTypes.Role, role));
        return new ClaimsPrincipal(identity);
    }

    private sealed class TestApplication(WebApplication app, ConcurrentDictionary<string, string[]> roles)
        : IAsyncDisposable {
        private readonly HttpClient _client = app.GetTestClient();

        public ConcurrentDictionary<string, string[]> Roles { get; } = roles;

        public async Task<string> CreateTokenAsync(string userId, params string[] permissions) {
            await using var scope = app.Services.CreateAsyncScope();
            var issued = await scope.ServiceProvider.GetRequiredService<IAppPasswords>()
                .CreateAsync(userId, "Script", AppPasswordScope.Api(permissions), Ct);
            return issued.Value.Secret;
        }

        public Task<HttpResponseMessage> GetAsync(string path, string? token = null, string? browserUser = null) {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (browserUser is not null) request.Headers.Add(BrowserUserHeader, browserUser);
            return _client.SendAsync(request, Ct);
        }

        public async ValueTask DisposeAsync() {
            _client.Dispose();
            await app.StopAsync(Ct);
            await app.DisposeAsync();
        }
    }

    /// <summary>Stands in for the application's browser credential (a cookie or a proxy token).</summary>
    private sealed class BrowserHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (!Request.Headers.TryGetValue(BrowserUserHeader, out var user))
                return Task.FromResult(AuthenticateResult.NoResult());
            var principal = Principal(user.ToString(),
                Context.RequestServices.GetRequiredService<ConcurrentDictionary<string, string[]>>(), Browser);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Browser)));
        }
    }
}
