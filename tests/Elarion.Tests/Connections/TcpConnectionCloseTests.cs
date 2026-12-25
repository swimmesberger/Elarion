using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Connections;
using Elarion.Connections.Diagnostics;
using Elarion.Connections.Simulation;
using Elarion.Connections.Tcp;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>
/// The end of a TCP connection the server decides (spec 0110, FR-001 to FR-006, FR-008, FR-009 and FR-015): the same
/// contract as the WebSocket adapter's, on a wire that cannot carry the reason.
/// </summary>
public sealed class TcpConnectionCloseTests {
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ClientConnectionCloseReason.Requested)]
    [InlineData(ClientConnectionCloseReason.Replaced)]
    [InlineData(ClientConnectionCloseReason.Revoked)]
    [InlineData(ClientConnectionCloseReason.ServerStopping)]
    public async Task Close_TellsTheCodecAndTheObservers(ClientConnectionCloseReason reason) {
        await using var fixture = new Fixture();
        await using var link = fixture.Start(TimeSpan.FromSeconds(5));
        var sink = await link.ServerConnection.WaitAsync(Ct);

        await sink.CloseAsync(reason, Ct);
        await link.ServerCompletion.WaitAsync(Ct);

        fixture.Handler.Ended.Should().Be(ClientConnectionEnd.ByServer(reason));
        (await fixture.Observer.Disconnected.Task.WaitAsync(Ct)).End
            .Should().Be(ClientConnectionEnd.ByServer(reason));
        fixture.Registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Close_LetsTheMessageBeingHandledFinish_AndDropsTheNextOne() {
        await using var fixture = new Fixture();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handler.OnMessage = async (_, ct) => {
            entered.TrySetResult(ct);
            await release.Task;
        };
        // Both messages in one write, so the second already waits in the server's buffer when the connection closes.
        await using var link = fixture.Start(TimeSpan.FromMinutes(1), new DelimitedTcpFramer(0));
        var sink = await link.ServerConnection.WaitAsync(Ct);
        await link.Client.SendTextAsync("first\nsecond\n", Ct);
        var token = await entered.Task.WaitAsync(Ct);

        await sink.CloseAsync(ClientConnectionCloseReason.Revoked, Ct);

        token.IsCancellationRequested.Should().BeFalse();
        link.ServerCompletion.IsCompleted.Should().BeFalse();
        release.SetResult();
        await link.ServerCompletion.WaitAsync(Ct);
        fixture.Handler.Messages.Should().Equal("first");
        fixture.Handler.Ended.Should().Be(ClientConnectionEnd.ByServer(ClientConnectionCloseReason.Revoked));
    }

    [Fact]
    public async Task Close_CancelsAMessageThatOutlastsTheGracePeriod_AndKeepsTheReason() {
        await using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handler.OnMessage = async (_, ct) => {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        await using var link = fixture.Start(Short);
        var sink = await link.ServerConnection.WaitAsync(Ct);
        await link.Client.SendTextAsync("stuck", Ct);
        await entered.Task.WaitAsync(Ct);

        await sink.CloseAsync(ClientConnectionCloseReason.Revoked, Ct);

        await link.ServerCompletion.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        fixture.Handler.Ended.Should().Be(ClientConnectionEnd.ByServer(ClientConnectionCloseReason.Revoked));
        fixture.Registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Close_FromInsideTheCodec_ReturnsAndEndsTheConnection() {
        await using var fixture = new Fixture();
        fixture.Handler.OnMessage = async (connection, ct) => {
            await connection.CloseAsync(ClientConnectionCloseReason.Requested, ct);
            fixture.Handler.Messages.Enqueue("returned");
        };
        await using var link = fixture.Start(TimeSpan.FromSeconds(5));
        await link.ServerConnection.WaitAsync(Ct);

        await link.Client.SendTextAsync("bye", Ct);

        await link.ServerCompletion.WaitAsync(Ct);
        fixture.Handler.Messages.Should().Equal("bye", "returned");
    }

    [Fact]
    public async Task ACodecThatGivesUpWithACancellation_FailedAndWasNotClosedByTheServer() {
        await using var fixture = new Fixture();
        fixture.Handler.OnMessage = (_, _) => throw new OperationCanceledException("own timeout");
        await using var link = fixture.Start(TimeSpan.FromSeconds(5));
        await link.ServerConnection.WaitAsync(Ct);

        await link.Client.SendTextAsync("anything", Ct);

        await link.ServerCompletion.WaitAsync(Ct);
        fixture.Handler.Ended!.CloseReason.Should().BeNull();
        fixture.Handler.Ended.Failure.Should().BeOfType<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostStop_ClosesWhenTheHostBeginsToStop_NotWhenTheServiceGetsItsTurn(bool managed) {
        var bound = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Configure(ElarionTcpListenerOptions options) {
            options.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
            options.Framer = new DelimitedTcpFramer((byte)'\n');
            options.OnListening = bound.SetResult;
        }

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddElarionConnections();
        builder.Services.AddSingleton<ScriptedHandler>();
        builder.Services.AddSingleton<AwaitableConnectionObserver>();
        builder.Services.AddSingleton<IClientConnectionObserver>(sp =>
            sp.GetRequiredService<AwaitableConnectionObserver>());
        if (managed) builder.Services.AddElarionTcpConnectionEndpoints();
        else builder.Services.AddElarionTcpConnectionListener<ScriptedHandler>(Configure);
        // Registered last, so it stops first and holds up everything registered before it.
        builder.Services.AddSingleton<IHostedService>(new SlowToStop(gate.Task));
        using var host = builder.Build();
        await host.StartAsync(Ct);
        if (managed)
            await host.Services.GetRequiredService<TcpConnectionEndpoints>()
                .ApplyListenerAsync<ScriptedHandler>("devices", Configure, Ct);
        using var client = new TcpClient();
        await client.ConnectAsync(await bound.Task.WaitAsync(Ct), Ct);
        var observer = host.Services.GetRequiredService<AwaitableConnectionObserver>();
        await observer.Connected.Task.WaitAsync(Ct);

        var stop = host.StopAsync(Ct);

        (await observer.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct)).End
            .Should().Be(ClientConnectionEnd.ByServer(ClientConnectionCloseReason.ServerStopping));
        stop.IsCompleted.Should().BeFalse();
        gate.SetResult();
        await stop;
    }

    [Fact]
    public async Task TheClosedMetric_SaysHowTheConnectionEnded() {
        using var collector = new MeterCollector(ConnectionTelemetry.MeterName);
        await using var provider = new ServiceCollection().AddElarionConnections().BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        const string transport = "closed-metric-test";
        ClientConnectionEnd[] ends = [
            .. Enum.GetValues<ClientConnectionCloseReason>().Select(ClientConnectionEnd.ByServer),
            ClientConnectionEnd.ByClient, ClientConnectionEnd.Failed(new IOException("gone"))
        ];

        foreach (var end in ends) {
            var connection = new SimulatedClientConnection("dev-1", transport);
            await registry.RegisterAsync(connection, Ct);
            await registry.UnregisterAsync(connection.Connection.ConnectionId, end, Ct);
        }

        var mine = collector.Measurements.Where(m => m.HasTag("elarion.connection.transport", transport)).ToArray();
        mine.Where(m => m.InstrumentName == "connection.closed").Select(m => m.Tags["elarion.connection.end"])
            .Should().Equal("requested", "replaced", "revoked", "server_stopping", "client", "failure");
        mine.Where(m => m.InstrumentName == "connection.active")
            .Should().OnlyContain(m => !m.Tags.ContainsKey("elarion.connection.end"));
    }

    private sealed class SlowToStop(Task gate) : IHostedService {
        public Task StartAsync(CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) {
            return gate;
        }
    }

    private sealed class Fixture : IAsyncDisposable {
        private readonly ServiceProvider _provider;

        public Fixture() {
            var services = new ServiceCollection();
            services.AddElarionConnections();
            services.AddSingleton<IClientConnectionObserver>(Observer);
            _provider = services.BuildServiceProvider();
        }

        public AwaitableConnectionObserver Observer { get; } = new();

        public ScriptedHandler Handler { get; } = new();

        public IClientConnectionRegistry Registry => _provider.GetRequiredService<IClientConnectionRegistry>();

        public InMemoryTcpLinkSession Start(TimeSpan gracePeriod, TcpMessageFramer? clientFramer = null) {
            return InMemoryTcpLink.Start(Handler, Registry, options => {
                options.Framer = new DelimitedTcpFramer((byte)'\n');
                options.ShutdownGracePeriod = gracePeriod;
            }, clientFramer);
        }

        public ValueTask DisposeAsync() {
            return _provider.DisposeAsync();
        }
    }

    private sealed class ScriptedHandler : TcpConnectionHandler {
        public Func<TcpClientConnection, CancellationToken, Task>? OnMessage { get; set; }

        public ConcurrentQueue<string> Messages { get; } = new();

        public ClientConnectionEnd? Ended { get; private set; }

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new Session(this));
        }

        private sealed class Session(ScriptedHandler handler) : TcpConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(
                TcpHandshakeContext handshake, CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(new ClientConnectionTicket {
                    Principal = new ClaimsPrincipal(new ClaimsIdentity("device")), PrincipalId = "dev-1"
                });
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return new Protocol(handler, connection);
            }
        }

        private sealed class Protocol(ScriptedHandler handler, TcpClientConnection connection)
            : IClientConnectionProtocol {
            public async ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
                handler.Messages.Enqueue(Encoding.UTF8.GetString(message.Span));
                if (handler.OnMessage is { } script) await script(connection, ct);
            }

            public ValueTask OnClosedAsync(ClientConnection closed, ClientConnectionEnd end, CancellationToken ct) {
                handler.Ended = end;
                return ValueTask.CompletedTask;
            }
        }
    }
}
