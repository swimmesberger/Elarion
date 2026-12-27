using System.Collections.Concurrent;
using System.Diagnostics;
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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>An endpoint that keeps one connection per principal (spec 0110, FR-010 to FR-014).</summary>
public sealed class SingleConnectionPerPrincipalTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADeviceThatComesBack_ReplacesItsOldConnection_AndNobodySeesItGoOfflineAfterwards() {
        await using var host = await Host.StartAsync(options => options.SingleConnectionPerPrincipal = true);
        using var first = await host.ConnectAsync("/a?id=dev-1");
        using var other = await host.ConnectAsync("/a?id=dev-2");
        using var second = await host.ConnectAsync("/a?id=dev-1");

        (await WebSocketTestHost.ReceiveTextAsync(first, Ct)).Should().BeNull();
        ((int)first.CloseStatus!).Should().Be(4001);
        first.CloseStatusDescription.Should().Be("replaced");
        await Echo(second);
        await Echo(other);
        host.Registry.GetForPrincipal("dev-1").Should().ContainSingle();
        host.Observer.EdgesOf("dev-1").Should().Equal("+", "-Replaced", "+");
    }

    [Fact]
    public async Task TheSameDeviceOnTwoEndpoints_KeepsBoth() {
        await using var host = await Host.StartAsync(options => options.SingleConnectionPerPrincipal = true);
        using var a = await host.ConnectAsync("/a?id=dev-1");
        using var b = await host.ConnectAsync("/b?id=dev-1");

        await Echo(a);
        await Echo(b);
        host.Registry.GetForPrincipal("dev-1").Should().HaveCount(2);
    }

    [Fact]
    public async Task WithoutTheOption_TwoTabsStay() {
        await using var host = await Host.StartAsync(_ => { });
        using var a = await host.ConnectAsync("/a?id=ada");
        using var b = await host.ConnectAsync("/a?id=ada");

        await Echo(a);
        await Echo(b);
        host.Registry.GetForPrincipal("ada").Should().HaveCount(2);
    }

    [Fact]
    public async Task AnonymousConnections_NeitherReplaceNorAreReplaced() {
        await using var host = await Host.StartAsync(options => options.SingleConnectionPerPrincipal = true);
        using var a = await host.ConnectAsync("/a");
        using var b = await host.ConnectAsync("/a");
        using var known = await host.ConnectAsync("/a?id=dev-1");

        await Echo(a);
        await Echo(b);
        await Echo(known);
        host.Registry.Connections.Should().HaveCount(3);
    }

    [Fact]
    public async Task APromotion_ReplacesAsANewConnectionDoes() {
        await using var host = await Host.StartAsync(options => options.SingleConnectionPerPrincipal = true);
        using var first = await host.ConnectAsync("/a?id=dev-1");
        using var anonymous = await host.ConnectAsync("/a");

        await WebSocketTestHost.SendTextAsync(anonymous, "promote:dev-1", Ct);

        (await WebSocketTestHost.ReceiveTextAsync(anonymous, Ct)).Should().Be("Promoted");
        (await WebSocketTestHost.ReceiveTextAsync(first, Ct)).Should().BeNull();
        ((int)first.CloseStatus!).Should().Be(4001);
        host.Registry.GetForPrincipal("dev-1").Should().ContainSingle();
        host.Observer.EdgesOf("dev-1").Should().Equal("+", "-Replaced", "promoted");

        // The promoted one now has the place, and gives it up like any other.
        using var third = await host.ConnectAsync("/a?id=dev-1");
        (await WebSocketTestHost.ReceiveTextAsync(anonymous, Ct)).Should().BeNull();
        ((int)anonymous.CloseStatus!).Should().Be(4001);
        await Echo(third);
    }

    [Fact]
    public async Task APromotionThatCannotHappen_EndsNobodysConnection() {
        await using var host = await Host.StartAsync(options => options.SingleConnectionPerPrincipal = true);
        using var first = await host.ConnectAsync("/a?id=dev-1");
        using var second = await host.ConnectAsync("/a?id=dev-2");

        await WebSocketTestHost.SendTextAsync(second, "promote:dev-1", Ct);

        (await WebSocketTestHost.ReceiveTextAsync(second, Ct)).Should().Be("AlreadyAuthenticated");
        await Echo(first);
    }

    [Fact]
    public async Task OfManyConnectionsAtOnce_ExactlyOneRemains() {
        for (var round = 0; round < 5; round++) {
            await using var host = await Host.StartAsync(options => options.SingleConnectionPerPrincipal = true);
            var clients = await Task.WhenAll(
                Enumerable.Range(0, 50).Select(_ => host.ConnectAsync("/a?id=dev-1", false)));

            // Every client but one hears that it was replaced.
            var ends = clients.Select(client => WebSocketTestHost.ReceiveTextAsync(client, Ct)).ToList();
            for (var ended = 0; ended < 49; ended++) {
                var end = await Task.WhenAny(ends).WaitAsync(TimeSpan.FromSeconds(30), Ct);
                (await end).Should().BeNull();
                ends.Remove(end);
            }

            clients.Count(client => (int?)client.CloseStatus == 4001).Should().Be(49);
            await host.Observer.Connected(50).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            host.Registry.GetForPrincipal("dev-1").Should().ContainSingle();
            var edges = host.Observer.EdgesOf("dev-1");
            edges.Should().HaveCount(99);
            edges.Where((edge, index) => edge == (index % 2 == 0 ? "+" : "-Replaced")).Should().HaveCount(99);
            foreach (var client in clients) client.Abort();
        }
    }

    [Fact]
    public async Task ACodecThatIgnoresItsToken_HoldsTheNewConnectionNoLongerThanTheCloseTimeout() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Host.StartAsync(options => {
            options.SingleConnectionPerPrincipal = true;
            options.CloseTimeout = TimeSpan.FromMilliseconds(500);
        }, release.Task);
        using var first = await host.ConnectAsync("/a?id=dev-1");
        await WebSocketTestHost.SendTextAsync(first, "block", Ct);
        (await WebSocketTestHost.ReceiveTextAsync(first, Ct)).Should().Be("blocking");

        var waiting = Stopwatch.StartNew();
        using var second = await host.ConnectAsync("/a?id=dev-1");

        waiting.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(400))
            .And.BeLessThan(TimeSpan.FromSeconds(10));
        await Echo(second);
        host.Observer.EdgesOf("dev-1").Should().Equal("+", "-Replaced", "+");
        release.SetResult();
        await Echo(second);
        host.Registry.GetForPrincipal("dev-1").Should().ContainSingle();
    }

    [Fact]
    public async Task ASinkThatCannotClose_DoesNotLockItsPrincipalOut() {
        await using var provider = new ServiceCollection().AddElarionConnections().BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var registration = new ClientConnectionRegistration {
            SinglePerPrincipalScope = "endpoint", CloseTimeout = TimeSpan.FromMilliseconds(50)
        };
        await registry.RegisterAsync(new UnclosableSink("dev-1"), registration, Ct);
        var next = new SimulatedClientConnection("dev-1");

        await registry.RegisterAsync(next, registration, Ct);

        registry.GetForPrincipal("dev-1").Should().Equal(next);
    }

    [Fact]
    public async Task OnTcp_ADeviceThatComesBackReplacesItsOldConnection() {
        var bound = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new EdgeObserver();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddElarionConnections();
        builder.Services.AddSingleton<IClientConnectionObserver>(observer);
        builder.Services.AddSingleton<TcpDeviceHandler>();
        builder.Services.AddElarionTcpConnectionListener<TcpDeviceHandler>(options => {
            options.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
            options.Framer = new DelimitedTcpFramer((byte)'\n');
            options.OnListening = endPoint => bound.TrySetResult(endPoint);
            options.SingleConnectionPerPrincipal = true;
        });
        using var app = builder.Build();
        await app.StartAsync(Ct);
        var endPoint = await bound.Task.WaitAsync(Ct);

        using var first = new TcpClient();
        await first.ConnectAsync(endPoint, Ct);
        await observer.Connected(1).WaitAsync(Ct);
        using var second = new TcpClient();
        await second.ConnectAsync(endPoint, Ct);

        (await first.GetStream().ReadAsync(new byte[1], Ct)).Should().Be(0, "the server closed the older one");
        await observer.Connected(2).WaitAsync(Ct);
        observer.EdgesOf("dev-1").Should().Equal("+", "-Replaced", "+");
        app.Services.GetRequiredService<IClientConnectionRegistry>().GetForPrincipal("dev-1")
            .Should().ContainSingle();
        await app.StopAsync(Ct);
    }

    private static async Task Echo(ClientWebSocket client) {
        await WebSocketTestHost.SendTextAsync(client, "ping", Ct);
        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().Be("ping");
    }

    private sealed class Host(WebApplication app, EdgeObserver observer) : IAsyncDisposable {
        public EdgeObserver Observer => observer;

        public IClientConnectionRegistry Registry => app.Services.GetRequiredService<IClientConnectionRegistry>();

        public static async Task<Host> StartAsync(
            Action<ElarionConnectionSocketOptions> configure, Task? block = null) {
            var observer = new EdgeObserver();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddElarionConnections();
            builder.Services.AddSingleton<IClientConnectionObserver>(observer);
            builder.Services.AddSingleton(sp => new DeviceHandler(
                sp.GetRequiredService<IClientConnectionRegistry>(), block ?? Task.CompletedTask));
            var app = builder.Build();
            app.UseWebSockets();
            app.MapElarionConnectionSocket<DeviceHandler>("/a", configure);
            app.MapElarionConnectionSocket<DeviceHandler>("/b", configure);
            await app.StartAsync(Ct);
            return new Host(app, observer);
        }

        public async Task<ClientWebSocket> ConnectAsync(string pathAndQuery, bool untilRegistered = true) {
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.First();
            var before = observer.ConnectedCount;
            var client = new ClientWebSocket();
            await client.ConnectAsync(new Uri(address.Replace("http://", "ws://") + pathAndQuery), Ct);
            if (untilRegistered)
                await observer.Connected(before + 1).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            return client;
        }

        public ValueTask DisposeAsync() {
            return app.DisposeAsync();
        }
    }

    private sealed class EdgeObserver : IClientConnectionObserver {
        private readonly Lock _gate = new();
        private readonly List<(string? Principal, string Edge)> _edges = [];
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _connected = new();

        public int ConnectedCount {
            get {
                lock (_gate) {
                    return _edges.Count(edge => edge.Edge == "+");
                }
            }
        }

        public string[] EdgesOf(string principal) {
            lock (_gate) {
                return [.. _edges.Where(edge => edge.Principal == principal).Select(edge => edge.Edge)];
            }
        }

        public Task Connected(int count) {
            var signal = _connected.GetOrAdd(count,
                static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (ConnectedCount >= count) signal.TrySetResult();
            return signal.Task;
        }

        public ValueTask OnConnectedAsync(IClientConnectionSink connection, CancellationToken ct = default) {
            Add(connection.Connection.PrincipalId, "+");
            var count = ConnectedCount;
            foreach (var (wanted, signal) in _connected)
                if (wanted <= count)
                    signal.TrySetResult();

            return ValueTask.CompletedTask;
        }

        public ValueTask OnDisconnectedAsync(
            ClientConnection connection, ClientConnectionEnd end, CancellationToken ct = default) {
            Add(connection.PrincipalId, "-" + end.CloseReason);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnIdentityPromotedAsync(
            ClientConnection previous, ClientConnection current, CancellationToken ct = default) {
            Add(current.PrincipalId, "promoted");
            return ValueTask.CompletedTask;
        }

        private void Add(string? principal, string edge) {
            lock (_gate) {
                _edges.Add((principal, edge));
            }
        }
    }

    private static ClientConnectionTicket Ticket(string? id) {
        return string.IsNullOrEmpty(id)
            ? new ClientConnectionTicket { Principal = new ClaimsPrincipal(new ClaimsIdentity()) }
            : new ClientConnectionTicket {
                Principal = new ClaimsPrincipal(new ClaimsIdentity("device")), PrincipalId = id
            };
    }

    private sealed class DeviceHandler(IClientConnectionRegistry registry, Task block) : WebSocketConnectionHandler {
        public override ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(
            HttpContext context, CancellationToken ct) {
            return ValueTask.FromResult<WebSocketConnectionAdmission>(new Session(registry, block));
        }

        private sealed class Session(IClientConnectionRegistry registry, Task block) : WebSocketConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(
                WebSocketHandshakeContext handshake, CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(
                    Ticket(handshake.HttpContext.Request.Query["id"]));
            }

            public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
                return new Protocol(registry, block, connection);
            }
        }

        private sealed class Protocol(
            IClientConnectionRegistry registry, Task block, WebSocketClientConnection connection)
            : IClientConnectionProtocol {
            public async ValueTask OnTextAsync(string message, CancellationToken ct) {
                if (message.StartsWith("promote:", StringComparison.Ordinal)) {
                    var ticket = Ticket(message["promote:".Length..]);
                    var status = await registry.PromoteAsync(connection.Connection.ConnectionId,
                        new ClientConnectionIdentity {
                            Principal = ticket.Principal, PrincipalId = ticket.PrincipalId!
                        }, ct);
                    await connection.SendTextAsync(status.ToString(), ct);
                    return;
                }

                if (message == "block") {
                    await connection.SendTextAsync("blocking", ct);
                    await block;
                    return;
                }

                await connection.SendTextAsync(message, ct);
            }
        }
    }

    private sealed class TcpDeviceHandler : TcpConnectionHandler {
        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new Session());
        }

        private sealed class Session : TcpConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(
                TcpHandshakeContext handshake, CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(Ticket("dev-1"));
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return new Protocol();
            }
        }

        private sealed class Protocol : IClientConnectionProtocol;
    }

    private sealed class UnclosableSink(string principalId) : IClientConnectionSink {
        private readonly SimulatedClientConnection _inner = new(principalId);

        public ClientConnectionState ConnectionState => _inner.ConnectionState;

        public DateTimeOffset LastHeardAt => _inner.LastHeardAt;

        public ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default)
            where TPayload : class {
            return _inner.SendAsync(name, payload, ct);
        }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            string name, TRequest request, ClientInvokeOptions? options = null, CancellationToken ct = default)
            where TRequest : class {
            return _inner.InvokeAsync<TRequest, TResponse>(name, request, options, ct);
        }

        public ValueTask CloseAsync(
            ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested,
            CancellationToken ct = default) {
            throw new NotSupportedException();
        }
    }
}
