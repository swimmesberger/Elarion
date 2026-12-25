using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Elarion.Devices;
using Elarion.Devices.AspNetCore;
using Elarion.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>The device authentication scheme on HTTP requests and WebSocket upgrades (spec 0111, FR-020 to FR-029).</summary>
public sealed class DeviceAuthenticationTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OneToken_SignsTheDeviceIn_OnEveryKindOfEndpoint() {
        await using var host = await TestHost.StartAsync();
        var (device, bearer) = await host.PairAsync();

        (await host.TextAsync("/whoami", bearer)).Should().Be(device.Id);
        using (var upload = new HttpRequestMessage(HttpMethod.Post, "/upload") { Content = new ByteArrayContent(new byte[1000]) }) {
            upload.Headers.Add("Authorization", bearer);
            using var uploaded = await host.Client.SendAsync(upload, Ct);
            (await uploaded.Content.ReadAsStringAsync(Ct)).Should().Be(device.Id + ":1000");
        }

        var client = host.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = bearer;
        using var socket = await client.ConnectAsync(new Uri("ws://localhost/link"), Ct);
        var buffer = new byte[200];
        var received = await socket.ReceiveAsync(buffer, Ct);
        Encoding.UTF8.GetString(buffer, 0, received.Count).Should().Be(device.Id);
    }

    // FR-026 and FR-027: the same principal whichever way it signed in.
    [Fact]
    public async Task ThePrincipal_SaysWhichDeviceItIs_UnderTheHostsClaimTypes() {
        ClaimsPrincipal? principal = null;
        await using var host = await TestHost.StartAsync(
            services => services.AddSingleton(new ClaimsCurrentUserOptions { UserIdClaimType = "uid", RoleClaimType = "groups" }),
            options => options.Events.OnCreatePrincipal = context => {
                principal = context.Principal;
                ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("site", context.Device.Kind));
                return ValueTask.FromResult<ClaimsPrincipal?>(principal);
            });
        var (device, bearer) = await host.PairAsync();

        (await host.TextAsync("/whoami", bearer)).Should().Be(device.Id);

        principal!.Identity!.Name.Should().Be(device.Name);
        principal.FindFirst("uid")!.Value.Should().Be(device.Id);
        principal.FindAll("groups").Select(static claim => claim.Value).Should().Equal("device", "device:greenhouse.valve");
        principal.FindFirst("site")!.Value.Should().Be("greenhouse.valve");
        var user = new ClaimsPrincipalCurrentUser(new ClaimsCurrentUserOptions { UserIdClaimType = "uid", RoleClaimType = "groups" });
        user.Initialize(principal);
        user.UserId.Should().Be(device.Id);
        user.GetDeviceId().Should().Be(device.Id);
        user.GetDeviceKind().Should().Be("greenhouse.valve");
        var person = new ClaimsPrincipalCurrentUser(new ClaimsCurrentUserOptions());
        person.Initialize(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", device.Id)], "Cookies")));
        person.GetDeviceId().Should().BeNull();
        person.GetDeviceKind().Should().BeNull();
    }

    // FR-023: nothing in the answer tells one refusal from another.
    [Fact]
    public async Task EveryRefusedCredential_IsAnsweredAlike_AndABlockedDeviceLearnsItIsBlocked() {
        await using var host = await TestHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        var (retired, retiredBearer) = await host.PairAsync();
        await host.DoAsync(devices => devices.RetireAsync(retired.Id, Ct));
        var pending = await host.DoAsync(static devices =>
            devices.CreateAsync(new DeviceCreateOptions { Kind = "k", Name = "n" }, Ct));
        var wrong = DeviceToken.Create();

        var answers = new List<string>();
        foreach (var credential in new[] {
                     $"Bearer nobody.{wrong}", $"Bearer {device.Id}.{wrong}", $"Bearer {pending.Value.Id}.{wrong}",
                     retiredBearer, $"Bearer {device.Id}.short"
                 })
            answers.Add(await AnswerAsync(credential));

        answers.Should().OnlyContain(answer => answer == answers[0]);
        answers[0].Should().StartWith("401").And.Contain("WWW-Authenticate: Bearer error=\"invalid_token\"");

        await host.DoAsync(devices => devices.BlockAsync(device.Id, Ct));
        (await AnswerAsync(bearer)).Should().StartWith("403").And.NotContain("WWW-Authenticate");
        (await AnswerAsync($"Bearer {device.Id}.{wrong}")).Should().Be(answers[0]);
        (await host.TextAsync("/open", bearer)).Should().Be("nobody", "a blocked device is not signed in anywhere");
        await host.DoAsync(devices => devices.UnblockAsync(device.Id, Ct));
        (await AnswerAsync(bearer)).Should().StartWith("200");

        (await AnswerAsync(null)).Should().StartWith("401").And.Contain("WWW-Authenticate: Bearer\n");

        async Task<string> AnswerAsync(string? credential) {
            using var response = await host.GetAsync("/whoami", credential);
            var headers = string.Concat(response.Headers.OrderBy(static header => header.Key, StringComparer.Ordinal)
                .Select(static header => $"{header.Key}: {string.Join(',', header.Value)}\n"));
            return $"{(int)response.StatusCode}\n{headers}\n{await response.Content.ReadAsStringAsync(Ct)}";
        }
    }

    // FR-022: a JWT, an API token, other schemes and two credentials at once are not this scheme's.
    [Theory]
    [InlineData("Bearer eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJhIn0.c2lnbmF0dXJl")]
    [InlineData("Bearer elap_k3Jx9vQpL2mN8rT5wY7zB4cD6fG1hJ0sK3uV5xZ8aE2")]
    [InlineData("Bearer .c2lnbmF0dXJl")]
    [InlineData("Bearer device.")]
    [InlineData("Bearer dev%69ce.c2lnbmF0dXJl")]
    [InlineData("Basic ZGV2aWNlLmM6eA==")]
    [InlineData(null)]
    public async Task ACredentialOfAnotherForm_IsLeftToTheOtherScheme(string? authorization) {
        await using var host = await TestHost.StartAsync(
            configure: static options => options.ForwardWithoutCredentialTo = OtherHandler.Scheme);
        var (device, bearer) = await host.PairAsync();

        (await host.TextAsync("/whoami", authorization)).Should().Be("other:" + authorization);
        (await host.TextAsync("/whoami", bearer.Replace("Bearer", "bearer"))).Should().Be(device.Id);
    }

    [Fact]
    public async Task TheEvent_MayRefuseADevice() {
        await using var host = await TestHost.StartAsync(
            configure: static options => options.Events.OnCreatePrincipal = static _ => ValueTask.FromResult<ClaimsPrincipal?>(null));
        var (_, bearer) = await host.PairAsync();

        using var response = await host.GetAsync("/whoami", bearer);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer error=\"invalid_token\"");
    }

    // FR-020.
    [Fact]
    public async Task NoLogLine_HoldsAToken() {
        var logs = new CollectedLogs("");
        await using var host = await TestHost.StartAsync(services => services.AddSingleton<ILoggerProvider>(logs));
        var (device, bearer) = await host.PairAsync();
        var wrong = DeviceToken.Create();

        await host.TextAsync("/whoami", bearer);
        (await host.GetAsync("/whoami", $"Bearer {device.Id}.{wrong}")).Dispose();

        var lines = Enum.GetValues<LogLevel>().SelectMany(logs.Of).ToArray();
        lines.Should().NotBeEmpty().And.NotContain(line =>
            line.Contains(wrong) || line.Contains(bearer.Substring(bearer.LastIndexOf('.') + 1)));
    }

    // FR-029.
    [Theory]
    [InlineData("203.0.113.7", "address:203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "address:203.0.113.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "address:20010db800010002/64")]
    [InlineData("2001:db8:1:2:ffff::1", "address:20010db800010002/64")]
    [InlineData("2001:db8:1:3::1", "address:20010db800010003/64")]
    [InlineData(null, "address:none")]
    public void ThePartitionKey_IsTheDevice_OrTheNetwork(string? address, string expected) {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = address is null ? null : IPAddress.Parse(address);

        DeviceRateLimit.PartitionKey(context).Should().Be(expected);

        context.User = DevicePrincipal.Create(new DeviceIdentity { Id = "north-3", Kind = "k", Name = "n", Generation = 1 });
        DeviceRateLimit.PartitionKey(context).Should().Be("device:north-3");
    }

    // A person whose user id equals a device's id has a key of their own.
    [Fact]
    public void APersonsRequest_CountsByAddress() {
        var context = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "north-3")], "Cookies"))
        };

        DeviceRateLimit.PartitionKey(context).Should().Be("address:none");
    }

    private sealed class TestHost(WebApplication app) : IAsyncDisposable {
        public TestServer Server { get; } = app.GetTestServer();

        public HttpClient Client { get; } = app.GetTestClient();

        public static async Task<TestHost> StartAsync(Action<IServiceCollection>? services = null,
            Action<DeviceAuthenticationOptions>? configure = null) {
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseTestServer();
            builder.Services.AddRouting();
            builder.Services.AddLogging(static logging => logging.SetMinimumLevel(LogLevel.Trace));
            builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UtcNow));
            builder.Services.AddElarionInMemoryDevices();
            services?.Invoke(builder.Services);
            builder.Services.AddAuthorization();
            builder.Services.AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme)
                .AddScheme<AuthenticationSchemeOptions, OtherHandler>(OtherHandler.Scheme, null)
                .AddElarionDevices(configure);
            var app = builder.Build();
            app.UseWebSockets();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapGet("/open", static (HttpContext context) => Results.Text(IdOf(context)));
            app.MapGet("/whoami", static (HttpContext context) => Results.Text(IdOf(context))).RequireAuthorization();
            app.MapPost("/upload", static async (HttpContext context) => {
                var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body, context.RequestAborted);
                return Results.Text(IdOf(context) + ":" + body.Length);
            }).RequireAuthorization();
            app.MapGet("/link", static async (HttpContext context) => {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.SendAsync(Encoding.UTF8.GetBytes(IdOf(context)), WebSocketMessageType.Text, true,
                    context.RequestAborted);
            }).RequireAuthorization();
            await app.StartAsync(Ct);
            return new TestHost(app);
        }

        public async Task<(Device Device, string Authorization)> PairAsync() {
            await using var caller = new DeviceCaller(app.Services);
            var paired = await caller.PairAsync((await caller.CreateAsync()).Id, sendToken: false);
            return (paired.Device, $"Bearer {paired.Device.Id}.{paired.Token}");
        }

        public async Task<T> DoAsync<T>(Func<IDevices, ValueTask<T>> work) {
            await using var caller = new DeviceCaller(app.Services);
            return await work(caller.Devices);
        }

        public Task<HttpResponseMessage> GetAsync(string path, string? authorization) {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
            return Client.SendAsync(request, Ct);
        }

        public async Task<string> TextAsync(string path, string? authorization) {
            using var response = await GetAsync(path, authorization);
            return await response.Content.ReadAsStringAsync(Ct);
        }

        public async ValueTask DisposeAsync() {
            Client.Dispose();
            await app.DisposeAsync();
        }

        private static string IdOf(HttpContext context) {
            return context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "nobody";
        }
    }

    // Stands in for the scheme of people, of API tokens or of JWTs: it signs in whatever reaches it.
    private sealed class OtherHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        public new const string Scheme = "Other";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "other:" + Request.Headers.Authorization)], Scheme));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme)));
        }
    }
}
