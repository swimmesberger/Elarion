using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Connections;
using Elarion.Connections.AspNetCore;
using Elarion.Connections.AspNetCore.Simulation;
using Elarion.Connections.Simulation;
using Elarion.Connections.Tcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>What a client that does not read, or is not there any more, may cost (spec 0110, FR-023 to FR-026). The
/// sends are larger than what the sockets of both sides buffer, so that they wait for the client.</summary>
public sealed class ConnectionBoundsTests {
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(400);
    private static readonly byte[] Large = new byte[16 * 1024 * 1024];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebSocket_AClientThatDoesNotRead_CostsABoundedNumberOfSends(bool perConnection) {
        await using var host = await StartAsync(
            options => options.MaxPendingSends = perConnection ? 100 : 3,
            perConnection ? new WebSocketConnectionSettings { MaxPendingSends = 3 } : null);
        using var client = await host.ConnectAsync(Ct);
        var connection = (WebSocketClientConnection)await Connected(host.Services);

        var admitted = Enumerable.Range(0, 3).Select(_ => connection.SendBinaryAsync(Large, Ct).AsTask()).ToArray();
        var excess = async () => await connection.SendTextAsync("one too many", Ct);

        (await excess.Should().ThrowAsync<ClientConnectionSendQueueFullException>()).Which.Capacity.Should().Be(3);
        admitted.Should().OnlyContain(send => !send.IsCompleted);

        // Once the client reads, everything admitted arrives, nothing of the refused one, and there is room again.
        await ReceiveBytesAsync(client, 3 * Large.Length);
        await Task.WhenAll(admitted).WaitAsync(Ct);
        await connection.SendTextAsync("room again", Ct);
        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().Be("room again");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebSocket_ASendNobodyTakes_EndsTheConnection(bool perConnection) {
        await using var host = await StartAsync(options => {
            options.SendTimeout = perConnection ? Timeout.InfiniteTimeSpan : Short;
            // The end must come from the send, not from the deadline of a close.
            options.CloseTimeout = TimeSpan.FromMinutes(5);
        }, perConnection ? new WebSocketConnectionSettings { SendTimeout = Short } : null);
        using var client = await host.ConnectAsync(Ct);
        var connection = (WebSocketClientConnection)await Connected(host.Services);

        var stuck = async () => await connection.SendBinaryAsync(Large, Ct);
        var queued = async () => await connection.SendTextAsync("behind it", Ct);
        var both = Task.WhenAll(
            stuck.Should().ThrowAsync<ClientConnectionClosedException>().WithInnerException(typeof(TimeoutException)),
            queued.Should().ThrowAsync<ClientConnectionClosedException>());

        (await Disconnected(host.Services)).End.Failure.Should().BeOfType<TimeoutException>();
        await both.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        host.Registry.Connections.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebSocket_AClientThatAnswersNoPing_IsGoneAfterTheKeepAliveTimeout(bool perConnection) {
        await using var host = await StartAsync(options => {
            options.KeepAliveInterval = TimeSpan.FromMilliseconds(200);
            if (!perConnection) options.KeepAliveTimeout = Short;
        }, perConnection ? new WebSocketConnectionSettings { KeepAliveTimeout = Short } : null);
        // A real client answers pings by itself as long as it reads; a bare socket never does.
        using var alive = await host.ConnectAsync(Ct);
        var reading = WebSocketTestHost.ReceiveTextAsync(alive, Ct);
        await Connected(host.Services);
        Observer(host.Services).Reset();
        using var dead = new TcpClient();
        var address = new Uri(host.HttpBase);
        await dead.ConnectAsync(address.Host, address.Port, Ct);
        await dead.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            $"GET {host.Route} HTTP/1.1\r\nHost: {address.Authority}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n"
            + "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"), Ct);
        var gone = await Connected(host.Services);

        var disconnect = await Disconnected(host.Services);

        disconnect.Connection.ConnectionId.Should().Be(gone.Connection.ConnectionId);
        disconnect.End.Failure.Should().NotBeNull();
        host.Registry.Connections.Should().ContainSingle();
        reading.IsCompleted.Should().BeFalse();
        alive.Abort();
    }

    // Spec 0120, FR-007: what an open connection knows about a client that says nothing.
    [Theory]
    [InlineData(20, 10, 30)]
    [InlineData(20, null, null)]
    [InlineData(0, 10, null)]
    public async Task WebSocket_LastHeardAt_IsTheLastMessage_OrWhatThePingsProve(int interval, int? timeout, int? silence) {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddYears(50));
        await using var host = await WebSocketTestHost.StartAsync<SocketHandler>("/ws", Ct, services => {
            AddKernel(services);
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton(new SocketHandler());
        }, options => {
            options.KeepAliveInterval = TimeSpan.FromSeconds(interval);
            options.KeepAliveTimeout = timeout is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        });
        using var client = await host.ConnectAsync(Ct);
        var connection = await Connected(host.Services);
        var opened = time.GetUtcNow();
        connection.LastHeardAt.Should().Be(opened);

        time.Advance(TimeSpan.FromMinutes(10));
        connection.LastHeardAt.Should().Be(silence is { } known ? time.GetUtcNow().AddSeconds(-known) : opened);

        await client.SendAsync(Encoding.UTF8.GetBytes("here"), WebSocketMessageType.Text, true, Ct);
        await HeardAsync(connection, time.GetUtcNow());
        client.Abort();
    }

    [Fact]
    public async Task Tcp_LastHeardAt_IsTheLastMessage() {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddYears(50));
        await using var provider = AddKernel(new ServiceCollection()).AddSingleton<TimeProvider>(time).BuildServiceProvider();
        await using var link = InMemoryTcpLink.Start(new TcpHandler(null),
            provider.GetRequiredService<IClientConnectionRegistry>(),
            options => options.Framer = new LengthPrefixedTcpFramer(), timeProvider: time);
        var connection = await link.ServerConnection.WaitAsync(Ct);
        var opened = time.GetUtcNow();
        time.Advance(TimeSpan.FromMinutes(10));
        connection.LastHeardAt.Should().Be(opened, "an open connection says nothing about its client");

        await link.Client.SendTextAsync("here", Ct);

        await HeardAsync(connection, time.GetUtcNow());
    }

    private static async Task HeardAsync(IClientConnectionSink connection, DateTimeOffset at) {
        for (var wait = 0; connection.LastHeardAt != at && wait < 400; wait++) await Task.Delay(25, Ct);
        connection.LastHeardAt.Should().Be(at);
    }

    [Fact]
    public async Task WebSocket_BoundsThatMeanNothing_FailAtTheMapping() {
        Action<ElarionConnectionSocketOptions>[] wrong = [
            options => options.MaxPendingSends = 0,
            options => options.SendTimeout = TimeSpan.Zero,
            options => options.KeepAliveTimeout = TimeSpan.Zero
        ];
        foreach (var configure in wrong) {
            var start = async () => await StartAsync(configure);
            await start.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tcp_ASendNobodyTakes_EndsTheConnection(bool perConnection) {
        var bound = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        AddKernel(builder.Services);
        builder.Services.AddSingleton(new TcpHandler(
            perConnection ? new TcpConnectionSettings { SendTimeout = Short } : null));
        builder.Services.AddElarionTcpConnectionListener<TcpHandler>(options => {
            options.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
            options.Framer = new LengthPrefixedTcpFramer();
            options.MaxOutboundFrameBytes = 2 * Large.Length;
            options.OnListening = endPoint => bound.TrySetResult(endPoint);
            options.SendTimeout = perConnection ? Timeout.InfiniteTimeSpan : Short;
        });
        using var app = builder.Build();
        await app.StartAsync(Ct);
        using var client = new TcpClient();
        await client.ConnectAsync(await bound.Task.WaitAsync(Ct), Ct);
        var connection = (TcpClientConnection)await Connected(app.Services);

        var stuck = async () => await connection.SendBinaryAsync(Large, Ct);
        var queued = async () => await connection.SendBinaryAsync(new byte[] { 1 }, Ct);
        var both = Task.WhenAll(
            stuck.Should().ThrowAsync<ClientConnectionClosedException>().WithInnerException(typeof(TimeoutException)),
            queued.Should().ThrowAsync<ClientConnectionClosedException>());

        (await Disconnected(app.Services)).End.Failure.Should().BeOfType<TimeoutException>();
        await both.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task TheSendTimeout_CountsOneSend_NotTheTimeSinceTheFirst() {
        var time = new FakeTimeProvider();
        await using var stream = new TcpConnectionLifecycleTests.GatedWriteStream();
        var (connection, lifetime) = TcpConnectionAdapterTests.CreateStandaloneConnection(
            stream, new DelimitedTcpFramer((byte)'\n'), 16, 64, 8, TimeSpan.FromSeconds(30), time);

        var first = connection.SendTextAsync("a", Ct).AsTask();
        await stream.WaitForEnteredWritesAsync(1, Ct);
        time.Advance(TimeSpan.FromSeconds(20));
        stream.ReleaseOne();
        await first.WaitAsync(Ct);
        var second = connection.SendTextAsync("b", Ct).AsTask();
        await stream.WaitForEnteredWritesAsync(2, Ct);

        time.Advance(TimeSpan.FromSeconds(29));
        lifetime.CloseRequested.Should().BeFalse("the second send has been going for 29 seconds");

        time.Advance(TimeSpan.FromSeconds(1));
        lifetime.End!.Failure.Should().BeOfType<TimeoutException>();
        stream.ReleaseAll();
        await second.ContinueWith(_ => { }, Ct);
    }

    [Fact]
    public async Task Tcp_TheGracePeriodCanBeSetPerConnection() {
        await using var provider = AddKernel(new ServiceCollection()).BuildServiceProvider();
        var handler = new TcpHandler(new TcpConnectionSettings { ShutdownGracePeriod = Short }) {
            OnMessage = ct => Task.Delay(Timeout.Infinite, ct)
        };
        await using var link = InMemoryTcpLink.Start(
            handler, provider.GetRequiredService<IClientConnectionRegistry>(), options => {
                options.Framer = new LengthPrefixedTcpFramer();
                options.ShutdownGracePeriod = TimeSpan.FromMinutes(5);
            });
        var connection = await link.ServerConnection.WaitAsync(Ct);
        await link.Client.SendTextAsync("stuck", Ct);
        await handler.Entered.Task.WaitAsync(Ct);

        await connection.CloseAsync(ClientConnectionCloseReason.Revoked, Ct);

        (await Disconnected(provider)).End.CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
    }

    private static async Task ReceiveBytesAsync(ClientWebSocket client, long expected) {
        var buffer = new byte[256 * 1024];
        while (expected > 0) expected -= (await client.ReceiveAsync(buffer.AsMemory(), Ct)).Count;
    }

    private static Task<WebSocketTestHost> StartAsync(
        Action<ElarionConnectionSocketOptions> configure, WebSocketConnectionSettings? settings = null) {
        return WebSocketTestHost.StartAsync<SocketHandler>("/ws", Ct, services => {
            AddKernel(services);
            services.AddSingleton(new SocketHandler { Settings = settings });
        }, configure);
    }

    private static IServiceCollection AddKernel(IServiceCollection services) {
        services.AddElarionConnections();
        services.AddSingleton<AwaitableConnectionObserver>();
        services.AddSingleton<IClientConnectionObserver>(sp => sp.GetRequiredService<AwaitableConnectionObserver>());
        return services;
    }

    private static AwaitableConnectionObserver Observer(IServiceProvider services) {
        return services.GetRequiredService<AwaitableConnectionObserver>();
    }

    private static Task<IClientConnectionSink> Connected(IServiceProvider services) {
        return Observer(services).Connected.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }

    private static Task<ClientConnectionDisconnect> Disconnected(IServiceProvider services) {
        return Observer(services).Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }

    private static ClientConnectionTicket Ticket() {
        return new ClientConnectionTicket {
            Principal = new ClaimsPrincipal(new ClaimsIdentity("device")), PrincipalId = "dev-1"
        };
    }

    private sealed class SocketHandler : WebSocketConnectionHandler {
        public WebSocketConnectionSettings? Settings { get; init; }

        public override ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(
            HttpContext context, CancellationToken ct) {
            return ValueTask.FromResult<WebSocketConnectionAdmission>(new Session(Settings));
        }

        private sealed class Session(WebSocketConnectionSettings? settings) : WebSocketConnectionSession {
            public override WebSocketConnectionSettings? Settings => settings;

            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(
                WebSocketHandshakeContext handshake, CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(Ticket());
            }

            public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
                return new SilentProtocol();
            }
        }
    }

    private sealed class SilentProtocol : IClientConnectionProtocol;

    private sealed class TcpHandler(TcpConnectionSettings? settings) : TcpConnectionHandler {
        public Func<CancellationToken, Task>? OnMessage { get; init; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new Session(this, settings));
        }

        private sealed class Session(TcpHandler handler, TcpConnectionSettings? settings) : TcpConnectionSession {
            public override TcpConnectionSettings? Settings => settings;

            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(
                TcpHandshakeContext handshake, CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(Ticket());
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return new Protocol(handler);
            }
        }

        private sealed class Protocol(TcpHandler handler) : IClientConnectionProtocol {
            public async ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
                handler.Entered.TrySetResult();
                if (handler.OnMessage is { } script) await script(ct);
            }
        }
    }
}
