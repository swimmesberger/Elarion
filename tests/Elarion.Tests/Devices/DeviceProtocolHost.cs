using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Devices;
using Elarion.Devices.AspNetCore;
using Elarion.Tests.Connections.Calls;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>A host with the device protocol at <c>/device</c>, whose default scheme and fallback policy refuse everybody.</summary>
internal sealed class DeviceProtocolHost(WebApplication app) : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public IServiceProvider Services => app.Services;

    public TestServer Server => app.GetTestServer();

    /// <summary>Where it listens when it was started over the network.</summary>
    public Uri Address => new(app.Urls.Single());

    public HttpClient Client => field ??= app.GetTestClient();

    /// <summary>Whoever calls <c>greenhouse.whoami</c>, the application's operation on connections, is answered its id.</summary>
    public static async Task<DeviceProtocolHost> StartAsync(Action<IServiceCollection>? services = null,
        Action<ElarionDeviceProtocolOptions>? configure = null, bool overTheNetwork = false) {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        if (overTheNetwork) builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
        else builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<TimeProvider>(DeviceClock.Create());
        builder.Services.AddSingleton<ITenantResolver, NoTenantResolver>();
        builder.Services.AddElarionTenantScoping();
        builder.Services.AddElarionClaimsCurrentUser();
        DeviceKindsUnderTest.Add(builder.Services.AddElarionInMemoryDevices());
        builder.Services.AddSingleton(new OperationDispatcher()
            .MapDelegate<Blink, ValveOpened>("greenhouse.whoami", static (_, provider, _) => ValueTask.FromResult(
                provider.GetRequiredService<ICurrentUser>().IsInRole("device:" + DeviceKindsUnderTest.Configured)
                    ? (Result<ValveOpened>)new ValveOpened { Percent = provider.GetRequiredService<ICurrentUser>().GetDeviceId()!.Length }
                    : AppError.Forbidden("no")), OperationTransports.Connection)
            .MapDelegate<Blink, ValveOpened>("greenhouse.forPeople",
                static (_, _, _) => ValueTask.FromResult<Result<ValveOpened>>(new ValveOpened { Percent = 1 }), OperationTransports.Rpc)
            .Freeze());
        ClientCallTestsModuleElarionModuleServices.ConfigureDefaultServices(builder.Services);
        services?.Invoke(builder.Services);
        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireRole("operator").Build());
        builder.Services.AddAuthentication(NobodyHandler.Scheme)
            .AddScheme<AuthenticationSchemeOptions, NobodyHandler>(NobodyHandler.Scheme, null)
            .AddElarionDevices();
        var app = builder.Build();
        app.UseWebSockets();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapElarionDeviceProtocol("/device", configure);
        await app.StartAsync(Ct);
        return new DeviceProtocolHost(app);
    }

    /// <summary>A device of the kind with a configuration and commands, and its credential.</summary>
    public async Task<(Device Device, string Bearer)> PairAsync(string? tenant = null) {
        await using var caller = new DeviceCaller(Services, tenant);
        var paired = await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Configured)).Id, sendToken: false);
        return (paired.Device, $"Bearer {paired.Device.Id}.{paired.Token}");
    }

    /// <summary>The first thing a stopping host does; the test server would cut the sockets right after it.</summary>
    public void BeginStop() {
        app.Lifetime.StopApplication();
    }

    public async Task<ProtocolSocket> ConnectAsync(string? bearer, string? subprotocol = "elarion.device.v1") {
        var client = Server.CreateWebSocketClient();
        if (subprotocol is not null) client.SubProtocols.Add(subprotocol);
        client.ConfigureRequest = request => {
            if (bearer is not null) request.Headers.Authorization = bearer;
        };
        return new ProtocolSocket(await client.ConnectAsync(new Uri("ws://localhost/device"), Ct));
    }

    public Task<HttpResponseMessage> PostAsync(string message, string? bearer) {
        var request = new HttpRequestMessage(HttpMethod.Post, "/device") {
            Content = new StringContent(message, Encoding.UTF8, "application/json")
        };
        if (bearer is not null) request.Headers.TryAddWithoutValidation("Authorization", bearer);
        return Client.SendAsync(request, Ct);
    }

    /// <summary>The answer of a message that is answered <c>200</c>.</summary>
    public async Task<JsonNode> CallAsync(string message, string? bearer) {
        using var response = await PostAsync(message, bearer);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
    }

    public async ValueTask DisposeAsync() {
        await app.DisposeAsync();
    }

    private sealed class NobodyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        public new const string Scheme = "Nobody";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            return Task.FromResult(AuthenticateResult.NoResult());
        }
    }
}

/// <summary>The device's end of a link, which speaks raw JSON.</summary>
internal sealed class ProtocolSocket(WebSocket socket) : IDisposable {
    public WebSocketCloseStatus? CloseStatus => socket.CloseStatus;

    public Task SendAsync(string message) {
        return socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true,
            TestContext.Current.CancellationToken);
    }

    /// <summary>The next message, or null when the server closed.</summary>
    public async Task<JsonNode?> ReceiveAsync() {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var text = new MemoryStream();
        var buffer = new byte[4096];
        while (true) {
            var received = await socket.ReceiveAsync(buffer, deadline.Token);
            if (received.MessageType == WebSocketMessageType.Close) {
                try {
                    if (socket.State == WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, deadline.Token);
                }
                catch (Exception ex) when (ex is IOException or WebSocketException) {
                    // A server that stops does not wait for the answer; its reason has arrived.
                }

                return null;
            }

            text.Write(buffer, 0, received.Count);
            if (received.EndOfMessage) return JsonNode.Parse(text.ToArray());
        }
    }

    /// <summary>Sends a message and reads the next one.</summary>
    public async Task<JsonNode> CallAsync(string message) {
        await SendAsync(message);
        return (await ReceiveAsync())!;
    }

    public void Dispose() {
        socket.Dispose();
    }
}
