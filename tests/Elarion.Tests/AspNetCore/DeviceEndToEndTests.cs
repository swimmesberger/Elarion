using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Devices;
using Elarion.Devices.AspNetCore;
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
/// A device against the operations of a compiled application, from the pairing it calls without a credential to an
/// operation its kind holds the permission for (spec 0111, the P1 scenarios).
/// </summary>
public sealed class DeviceEndToEndTests {
    private const string Browser = "Browser";

    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Identity;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.MultiTenancy;
        using Elarion.Devices;

        namespace Sample.Greenhouse {
            [AppModule("Greenhouse")]
            public static partial class GreenhouseModule;

            [Operation(Transports = OperationTransports.None)]
            [AllowAnonymous]
            [HttpEndpoint("pair")]
            public sealed class PairDevice(IDevices devices) : IHandler<PairDevice.Command, Result<PairDevice.Response>> {
                public sealed record Command(string Code, string? Token) : ICommand;
                public sealed record Response(string DeviceId, string? Token);
                public async ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) {
                    var paired = await devices.PairAsync(
                        new DevicePairingRequest { Code = request.Code, Token = request.Token }, ct);
                    if (!paired.IsSuccess) return paired.Error;
                    return new Response(paired.Value.Device.Id, paired.Value.Token);
                }
            }

            [Operation(Transports = OperationTransports.None)]
            [RequirePermission("watering", "read")]
            [HttpEndpoint("plan")]
            public sealed class GetPlan(ICurrentUser user, ITenantContext tenant)
                : IHandler<GetPlan.Query, Result<GetPlan.Response>> {
                public sealed record Query : IQuery;
                public sealed record Response(string? Device, string? Kind, string? Tenant);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(
                        new Response(user.GetDeviceId(), user.GetDeviceKind(), tenant.TenantId));
            }
        }
        """;

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Host =
        new(static () => CompiledWebApplication.Compile("DeviceEndToEnd", Source, pipeline:
            """
            app.UseAuthentication(); app.UseElarion(); app.UseAuthorization();
            app.MapGroup("/api").MapElarion().RequireAuthorization();
            """, composition: "elarion.UseInMemory().UseMcp(static mcp => mcp.Module(\"Devices\"))",
            preamble: "[assembly: Elarion.Abstractions.Modules.OptInModules(\"Devices\")]"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADevicePairs_AndCallsWhatItsKindMay_InItsTenant() {
        await using var app = Host.Value(static builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddElarionInMemoryDevices();
            builder.Services.AddElarionTenantScoping();
            builder.Services.AddElarionAuthorization(static grants =>
                grants.Grant("device:greenhouse.valve", "watering.read", "devices.list"));
            builder.Services.AddAuthorization();
            builder.Services.AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme)
                .AddScheme<AuthenticationSchemeOptions, NobodyHandler>(Browser, null)
                .AddElarionDevices(static options => options.ForwardWithoutCredentialTo = Browser);
        });
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();
        var valve = await PairAsync("greenhouse.valve");
        var scale = await PairAsync("scale");

        var plan = await GetPlanAsync(valve.Bearer);
        plan.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await plan.Content.ReadAsStringAsync(Ct))!;
        body["device"]!.GetValue<string>().Should().Be(valve.Id);
        body["kind"]!.GetValue<string>().Should().Be("greenhouse.valve");
        body["tenant"]!.GetValue<string>().Should().Be("acme");
        (await GetPlanAsync(scale.Bearer)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await GetPlanAsync(null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // Spec 0120, FR-035: the module is composed, and holding its permission does not let a device in.
        using var list = new HttpRequestMessage(HttpMethod.Post, "/api/rpc/devices.list");
        list.Headers.Add("Authorization", valve.Bearer);
        list.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        (await client.SendAsync(list, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        async Task<(string Id, string Bearer)> PairAsync(string kind) {
            string code;
            await using (var scope = app.Services.CreateAsyncScope()) {
                using var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope("acme");
                var devices = scope.ServiceProvider.GetRequiredService<IDevices>();
                var created = await devices.CreateAsync(new DeviceCreateOptions { Kind = kind, Name = "North 3" }, Ct);
                code = (await devices.IssueCodeAsync(created.Value.Id, cancellationToken: Ct)).Value.Code;
            }

            var token = DeviceToken.Create();
            var paired = await client.PostAsync("/api/pair",
                new StringContent(new JsonObject { ["code"] = code, ["token"] = token }.ToJsonString(),
                    Encoding.UTF8, "application/json"), Ct);
            paired.StatusCode.Should().Be(HttpStatusCode.OK);
            var id = JsonNode.Parse(await paired.Content.ReadAsStringAsync(Ct))!["deviceId"]!.GetValue<string>();
            return (id, $"Bearer {id}.{token}");
        }

        Task<HttpResponseMessage> GetPlanAsync(string? bearer) {
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/plan");
            if (bearer is not null) request.Headers.Add("Authorization", bearer);
            return client.SendAsync(request, Ct);
        }
    }

    private sealed class NobodyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            return Task.FromResult(AuthenticateResult.NoResult());
        }
    }
}
