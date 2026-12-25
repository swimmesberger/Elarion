using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Coordination;
using Elarion.AspNetCore;
using Elarion.Connections;
using Elarion.Connections.AspNetCore;
using Elarion.Connections.AspNetCore.Simulation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Spec 0109: the role-holder proxy carries WebSockets. Two real Kestrel hosts: a holder that owns the sockets and
/// a node whose proxy forwards to it, with real clients connected to the node.
/// </summary>
public sealed class RoleHolderProxyWebSocketTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http2)]
    public async Task ASocketOpenedOnAnotherNode_TalksToTheHolder(HttpProtocols protocol) {
        await using var holder = await StartHolderAsync();
        await using var node = await StartNodeAsync(holder.Address, protocol);

        using var socket = await ConnectAsync(node, protocol, "/device/echo?channel=telemetry", options => {
            options.SetRequestHeader("Authorization", "Bearer token-1");
            options.AddSubProtocol("elarion.v1");
        });

        socket.SubProtocol.Should().Be("elarion.v1");
        // Sent by the holder before it hears anything, so both directions are independent.
        (await ReceiveTextAsync(socket)).Should()
            .Be("holder:proxied=True:auth=Bearer token-1:query=?channel=telemetry");
        for (var i = 0; i < 3; i++) {
            await SendTextAsync(socket, $"message {i}");
            (await ReceiveTextAsync(socket)).Should().Be($"echo:message {i}");
        }

        // Larger than any copy buffer: the bytes arrive complete and in order.
        var large = string.Concat(Enumerable.Range(0, 20_000).Select(static i => $"{i:D5}|"));
        await SendTextAsync(socket, large);
        (await ReceiveTextAsync(socket)).Should().Be("echo:" + large);
    }

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http2)]
    public async Task AClientThatCloses_ClosesTheSocketOnTheHolder(HttpProtocols protocol) {
        await using var holder = await StartHolderAsync();
        await using var node = await StartNodeAsync(holder.Address, protocol);
        using var socket = await ConnectAsync(node, protocol, "/device/echo");
        await ReceiveTextAsync(socket);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", Ct);

        socket.CloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
        (await holder.Ended.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().Be("NormalClosure:bye");
    }

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http2)]
    public async Task AHolderThatCloses_ClosesTheSocketOfTheClient(HttpProtocols protocol) {
        await using var holder = await StartHolderAsync();
        await using var node = await StartNodeAsync(holder.Address, protocol);
        using var socket = await ConnectAsync(node, protocol, "/device/echo");
        await ReceiveTextAsync(socket);

        await SendTextAsync(socket, "close");

        (await ReceiveTextAsync(socket)).Should().BeNull();
        socket.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
        socket.CloseStatusDescription.Should().Be("asked to");
    }

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http2)]
    public async Task AClientThatVanishes_EndsTheSocketOnTheHolder(HttpProtocols protocol) {
        await using var holder = await StartHolderAsync();
        await using var node = await StartNodeAsync(holder.Address, protocol);
        using var socket = await ConnectAsync(node, protocol, "/device/echo");
        await ReceiveTextAsync(socket);

        socket.Abort();

        // Without this the holder keeps a dead device registered until its own idle detection, if it has any.
        (await holder.Ended.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().Be("lost");
    }

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http2)]
    public async Task AHolderThatDropsTheConnection_EndsTheSocketOfTheClient(HttpProtocols protocol) {
        await using var holder = await StartHolderAsync();
        await using var node = await StartNodeAsync(holder.Address, protocol);
        using var socket = await ConnectAsync(node, protocol, "/device/echo");
        await ReceiveTextAsync(socket);

        await SendTextAsync(socket, "drop");

        var receive = () => ReceiveTextAsync(socket).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await receive.Should().ThrowAsync<WebSocketException>();
    }

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http2)]
    public async Task AHandshakeTheHolderRefuses_IsRefusedWithTheSameStatus(HttpProtocols protocol) {
        await using var holder = await StartHolderAsync();
        await using var node = await StartNodeAsync(holder.Address, protocol);

        using var socket = NewSocket(protocol);
        var connect = () => ConnectAsync(socket, node, protocol, "/device/refused");

        await connect.Should().ThrowAsync<WebSocketException>();
        socket.HttpStatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AnHttp2HandshakeAnsweredWithoutASocket_IsNotReportedAsOpen() {
        // Over HTTP/2 a 200 is what opens the socket, so an ordinary 200 of the holder must not pass as one.
        await using var holder = await StartHolderAsync();
        await using var node = await StartNodeAsync(holder.Address, HttpProtocols.Http2);

        using var socket = NewSocket(HttpProtocols.Http2);
        var connect = () => ConnectAsync(socket, node, HttpProtocols.Http2, "/device/page");

        await connect.Should().ThrowAsync<WebSocketException>();
        socket.HttpStatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http2)]
    public async Task AnUnreachableHolder_RefusesTheHandshakeWith503(HttpProtocols protocol) {
        await using var node = await StartNodeAsync("http://127.0.0.1:1", protocol);

        using var socket = NewSocket(protocol);
        var connect = () => ConnectAsync(socket, node, protocol, "/device/echo");

        await connect.Should().ThrowAsync<WebSocketException>();
        socket.HttpStatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task AnOpenSocket_IsNotBoundByTheResponseHeadersTimeout() {
        await using var holder = await StartHolderAsync();
        var timeout = TimeSpan.FromSeconds(1);
        await using var node = await StartNodeAsync(holder.Address, HttpProtocols.Http1, timeout);
        using var socket = await ConnectAsync(node, HttpProtocols.Http1, "/device/echo");
        await ReceiveTextAsync(socket);

        await Task.Delay(timeout + TimeSpan.FromMilliseconds(500), Ct);

        await SendTextAsync(socket, "still here");
        (await ReceiveTextAsync(socket)).Should().Be("echo:still here");
    }

    [Fact]
    public async Task ADeviceConnectedThroughAnotherNode_IsRegisteredOnTheHolder() {
        await using var holder = await WebSocketTestHost.StartAsync<DeviceHandler>("/device/ws", Ct);
        await using var node = await StartNodeAsync(holder.HttpBase, HttpProtocols.Http1);
        using var socket = await ConnectAsync(node, HttpProtocols.Http1, "/device/ws");
        await SendTextAsync(socket, "ping");
        (await ReceiveTextAsync(socket)).Should().Be("pong");

        // The point of the forwarding: the connection lives where the device's actor lives, so the holder can reach it.
        var connection = holder.Registry.GetForPrincipal("device-1").Should().ContainSingle().Subject;
        await ((WebSocketClientConnection)connection).SendTextAsync("from the holder", Ct);

        (await ReceiveTextAsync(socket)).Should().Be("from the holder");
    }

    private static ClientWebSocket NewSocket(HttpProtocols protocol) {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        if (protocol == HttpProtocols.Http2) {
            socket.Options.HttpVersion = HttpVersion.Version20;
            socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }

        return socket;
    }

    private static async Task<ClientWebSocket> ConnectAsync(
        Host node, HttpProtocols protocol, string path, Action<ClientWebSocketOptions>? configure = null) {
        var socket = NewSocket(protocol);
        configure?.Invoke(socket.Options);
        await ConnectAsync(socket, node, protocol, path);
        return socket;
    }

    private static Task ConnectAsync(ClientWebSocket socket, Host node, HttpProtocols protocol, string path) {
        var uri = new Uri(node.Address.Replace("http://", "ws://", StringComparison.Ordinal) + path);
        // An HTTP/2 socket needs an invoker of its own; the HTTP/1.1 path is the client's default.
        return protocol == HttpProtocols.Http2
            ? socket.ConnectAsync(uri, node.Invoker, Ct)
            : socket.ConnectAsync(uri, Ct);
    }

    private static Task SendTextAsync(ClientWebSocket socket, string message) {
        return WebSocketTestHost.SendTextAsync(socket, message, Ct);
    }

    private static Task<string?> ReceiveTextAsync(ClientWebSocket socket) {
        return WebSocketTestHost.ReceiveTextAsync(socket, Ct);
    }

    private static async Task<Host> StartHolderAsync() {
        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseWebSockets();
        app.Map("/device/refused", static () => Results.StatusCode(StatusCodes.Status403Forbidden));
        app.Map("/device/page", static () => "not a socket");
        app.Map("/device/echo", (RequestDelegate)(async context => {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(
                context.WebSockets.WebSocketRequestedProtocols.FirstOrDefault());
            await SendAsync(socket,
                $"holder:proxied={context.Request.Headers.ContainsKey("Elarion-Role-Proxied")}"
                + $":auth={context.Request.Headers.Authorization}:query={context.Request.QueryString}");
            try {
                while (await ReceiveAsync(socket) is { } message)
                    switch (message) {
                        case "close":
                            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "asked to", default);
                            break;
                        case "drop":
                            context.Abort();
                            return;
                        default:
                            await SendAsync(socket, "echo:" + message);
                            break;
                    }

                ended.TrySetResult($"{socket.CloseStatus}:{socket.CloseStatusDescription}");
                if (socket.State == WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(socket.CloseStatus!.Value, socket.CloseStatusDescription, default);
            }
            catch (Exception failure) when (failure is WebSocketException or OperationCanceledException) {
                ended.TrySetResult("lost");
            }
        }));
        await app.StartAsync(Ct);
        return new Host(app, ended.Task);
    }

    private static async Task<Host> StartNodeAsync(
        string holderAddress, HttpProtocols protocol, TimeSpan? responseHeadersTimeout = null) {
        var lease = new NotHeldLease(holderAddress);
        var builder = WebApplication.CreateBuilder();
        // Without TLS there is no negotiation, so an endpoint speaks exactly one version.
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = protocol));
        builder.Logging.ClearProviders();
        builder.Services.AddKeyedSingleton<IRoleLease>("actors", lease);
        var app = builder.Build();
        if (responseHeadersTimeout is { } timeout) {
            var middleware = new RoleHolderProxyMiddleware(
                lease, [new PathString("/device")], new HttpMessageInvoker(new SocketsHttpHandler()),
                NullLogger.Instance, timeout);
            app.Use(next => context => middleware.InvokeAsync(context, next));
        }
        else {
            app.UseElarionRoleHolderProxy("actors", "/device");
        }

        app.UseWebSockets();
        app.Map("/device/{name}", static () => "served by the wrong node");
        await app.StartAsync(Ct);
        return new Host(app, Task.FromResult(""));
    }

    private static Task SendAsync(WebSocket socket, string message) {
        return socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, default);
    }

    private static async Task<string?> ReceiveAsync(WebSocket socket) {
        var buffer = new byte[8192];
        using var assembled = new MemoryStream();
        while (true) {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), default);
            if (result.MessageType == WebSocketMessageType.Close) return null;

            assembled.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(assembled.ToArray());
        }
    }

    public sealed class DeviceHandler : WebSocketConnectionHandler {
        public override ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(
            HttpContext context, CancellationToken ct) {
            return ValueTask.FromResult<WebSocketConnectionAdmission>(new DeviceSession());
        }
    }

    private sealed class DeviceSession : WebSocketConnectionSession {
        public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(
            WebSocketHandshakeContext handshake, CancellationToken ct) {
            return ValueTask.FromResult<ClientConnectionTicket?>(new ClientConnectionTicket {
                Principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "device-1")], "test")),
                PrincipalId = "device-1"
            });
        }

        public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
            return new DeviceCodec(connection);
        }
    }

    private sealed class DeviceCodec(WebSocketClientConnection connection) : IClientConnectionProtocol {
        public async ValueTask OnTextAsync(string message, CancellationToken ct) {
            await connection.SendTextAsync("pong", ct);
        }
    }

    private sealed class NotHeldLease(string holderAddress) : IRoleLease {
        public string Role => "actors";
        public bool IsHeld => false;
        public string? CurrentHolder => null;
        public string? CurrentHolderAddress => holderAddress;
    }

    private sealed class Host(WebApplication app, Task<string> ended) : IAsyncDisposable {
        public string Address { get; } = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();

        /// <summary>How the holder's socket ended: the close status it received, or "lost".</summary>
        public Task<string> Ended => ended;

        public HttpMessageInvoker Invoker { get; } = new(new SocketsHttpHandler());

        public async ValueTask DisposeAsync() {
            Invoker.Dispose();
            await app.DisposeAsync();
        }
    }
}
