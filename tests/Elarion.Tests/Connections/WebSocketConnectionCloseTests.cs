using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Connections;
using Elarion.Connections.AspNetCore;
using Elarion.Connections.AspNetCore.Simulation;
using Elarion.Connections.Simulation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>
/// The end of a WebSocket connection the server decides (spec 0110, FR-001 to FR-008, FR-015 and FR-016), over a real
/// Kestrel host and a real client. The timeouts are low because the deadline itself is under test.
/// </summary>
public sealed class WebSocketConnectionCloseTests {
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ClientConnectionCloseReason.Requested, 1000, "closing")]
    [InlineData(ClientConnectionCloseReason.Replaced, 4001, "replaced")]
    [InlineData(ClientConnectionCloseReason.Revoked, 1008, "revoked")]
    [InlineData(ClientConnectionCloseReason.ServerStopping, 1012, "server-stopping")]
    public async Task Close_TellsTheClientTheCodecAndTheObservers(
        ClientConnectionCloseReason reason, int status, string text) {
        await using var host = await StartAsync();
        using var client = await host.ConnectAsync(Ct);
        var sink = await Connected(host);

        await sink.CloseAsync(reason, Ct);

        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().BeNull();
        ((int)client.CloseStatus!).Should().Be(status);
        client.CloseStatusDescription.Should().Be(text);
        (await Codec(host).Closed.Task.WaitAsync(Ct)).Should().Be(ClientConnectionEnd.ByServer(reason));
        (await Disconnected(host)).End.Should().Be(ClientConnectionEnd.ByServer(reason));
        host.Registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Close_OfAClientThatIgnoresItAndGoesOnSending_HandlesNoMoreAndCutsItOff() {
        await using var host = await StartAsync(options => options.CloseTimeout = Short);
        using var client = await host.ConnectAsync(Ct);
        var sink = await Connected(host);
        await WebSocketTestHost.SendTextAsync(client, "before", Ct);
        await Codec(host).Handled("before").WaitAsync(Ct);

        await sink.CloseAsync(ClientConnectionCloseReason.Revoked, Ct);
        var handled = Codec(host).Messages.Count;
        var closing = Stopwatch.StartNew();
        // The client never receives, so it never answers the close frame, and sends until the socket is gone.
        var sending = async () => {
            while (true) {
                await WebSocketTestHost.SendTextAsync(client, "late", Ct);
                await Task.Delay(10, Ct);
            }
        };

        await sending.Should().ThrowAsync<WebSocketException>();
        closing.Elapsed.Should().BeGreaterThan(Short / 2).And.BeLessThan(TimeSpan.FromSeconds(5));
        Codec(host).Messages.Should().HaveCount(handled);
        host.Registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Close_DoesNotWaitForTheClientBeforeTheApplicationHearsOfIt() {
        // A device that lost its network never answers; its successor must not wait for that.
        await using var host = await StartAsync(options => options.CloseTimeout = TimeSpan.FromMinutes(1));
        using var client = await host.ConnectAsync(Ct);
        var sink = await Connected(host);

        await sink.CloseAsync(ClientConnectionCloseReason.Replaced, Ct);

        (await Disconnected(host)).End.CloseReason.Should().Be(ClientConnectionCloseReason.Replaced);
        host.Registry.Connections.Should().BeEmpty();
        client.Abort();
    }

    [Fact]
    public async Task Close_LetsTheMessageBeingHandledFinish() {
        await using var host = await StartAsync(options => options.CloseTimeout = TimeSpan.FromMinutes(1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Handler(host).OnText = async (_, _, ct) => {
            entered.SetResult(ct);
            await release.Task;
        };
        using var client = await host.ConnectAsync(Ct);
        var sink = await Connected(host);
        await WebSocketTestHost.SendTextAsync(client, "work", Ct);
        var token = await entered.Task.WaitAsync(Ct);

        await sink.CloseAsync(ClientConnectionCloseReason.Revoked, Ct);
        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().BeNull("the close frame does not wait for it");

        token.IsCancellationRequested.Should().BeFalse();
        Codec(host).Closed.Task.IsCompleted.Should().BeFalse("the codec is told after its last message");
        release.SetResult();
        (await Codec(host).Closed.Task.WaitAsync(Ct)).CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
    }

    [Fact]
    public async Task Close_CancelsAMessageThatOutlastsTheCloseTimeout_AndKeepsTheReason() {
        await using var host = await StartAsync(options => options.CloseTimeout = Short);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Handler(host).OnText = async (_, _, ct) => {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        using var client = await host.ConnectAsync(Ct);
        var sink = await Connected(host);
        await WebSocketTestHost.SendTextAsync(client, "stuck", Ct);
        await entered.Task.WaitAsync(Ct);

        await sink.CloseAsync(ClientConnectionCloseReason.Revoked, Ct);

        (await Disconnected(host)).End.Should().Be(
            ClientConnectionEnd.ByServer(ClientConnectionCloseReason.Revoked));
    }

    [Fact]
    public async Task Close_FromInsideTheCodec_ReturnsAndEndsTheConnection() {
        await using var host = await StartAsync();
        Handler(host).OnText = async (connection, _, ct) => {
            await connection.CloseAsync(ClientConnectionCloseReason.Requested, ct);
            Codec(host).Record("returned");
        };
        using var client = await host.ConnectAsync(Ct);
        await Connected(host);

        await WebSocketTestHost.SendTextAsync(client, "bye", Ct);

        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().BeNull();
        await Disconnected(host);
        Codec(host).Messages.Should().Contain("returned");
    }

    [Fact]
    public async Task Close_FromAnObserverThatRefusesTheArrival_EndsTheConnection() {
        await using var host = await StartAsync(services: services =>
            services.AddSingleton<IClientConnectionObserver, RefusingObserver>());
        using var client = await host.ConnectAsync(Ct);

        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().BeNull();
        client.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
        (await Disconnected(host)).End.CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
    }

    [Fact]
    public async Task Close_SendsWhatWasAdmittedBefore_AndRefusesWhatComesAfter() {
        await using var host = await StartAsync();
        using var client = await host.ConnectAsync(Ct);
        var connection = (WebSocketClientConnection)await Connected(host);

        var sends = Enumerable.Range(0, 10).Select(i => connection.SendTextAsync($"m{i}", Ct).AsTask()).ToArray();
        await connection.CloseAsync(ct: Ct);
        var late = async () => await connection.SendTextAsync("late", Ct);

        await late.Should().ThrowAsync<ClientConnectionClosedException>();
        await Task.WhenAll(sends);
        for (var i = 0; i < 10; i++)
            (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().Be($"m{i}");
        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Close_Twice_KeepsTheFirstReason() {
        await using var host = await StartAsync();
        using var client = await host.ConnectAsync(Ct);
        var sink = await Connected(host);

        await sink.CloseAsync(ClientConnectionCloseReason.Replaced, Ct);
        await sink.CloseAsync(ClientConnectionCloseReason.Revoked, new CancellationToken(true));

        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().BeNull();
        ((int)client.CloseStatus!).Should().Be(4001);
        (await Disconnected(host)).End.CloseReason.Should().Be(ClientConnectionCloseReason.Replaced);
    }

    [Fact]
    public async Task AFailingCodec_AndAClientThatLeaves_AreToldApart() {
        await using var host = await StartAsync();
        Handler(host).OnText = (_, _, _) => throw new InvalidOperationException("cannot parse");
        using (var failing = await host.ConnectAsync(Ct)) {
            await Connected(host);
            await WebSocketTestHost.SendTextAsync(failing, "garbage", Ct);
            (await WebSocketTestHost.ReceiveTextAsync(failing, Ct)).Should().BeNull();
            failing.CloseStatus.Should().Be(WebSocketCloseStatus.InternalServerError);
            var failed = (await Disconnected(host)).End;
            failed.Failure.Should().BeOfType<InvalidOperationException>();
            failed.CloseReason.Should().BeNull();
        }

        Observer(host).Reset();
        using var leaving = await host.ConnectAsync(Ct);
        await Connected(host);
        await leaving.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", Ct);
        (await Disconnected(host)).End.Should().Be(ClientConnectionEnd.ByClient);
    }

    [Fact]
    public async Task AClientWhoseLinkBreaks_EndsWithAFailure_AndCancelsTheMessageBeingHandled() {
        await using var host = await StartAsync(options => options.CloseTimeout = TimeSpan.FromMinutes(1));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Handler(host).OnText = async (_, _, ct) => {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        using var client = await host.ConnectAsync(Ct);
        await Connected(host);
        await WebSocketTestHost.SendTextAsync(client, "work", Ct);
        await entered.Task.WaitAsync(Ct);

        client.Abort();

        (await Disconnected(host)).End.Failure.Should().NotBeNull();
    }

    [Fact]
    public async Task ACodecThatCallsAnIdleClientDead_EndsTheConnectionWithItsFailure() {
        await using var host = await StartAsync(options => {
            options.IdleTimeout = TimeSpan.FromMilliseconds(50);
            options.CloseTimeout = Short;
        });
        Handler(host).OnIdle = () => throw new TimeoutException("no heartbeat");
        using var client = await host.ConnectAsync(Ct);
        await Connected(host);

        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().BeNull();

        client.CloseStatus.Should().Be(WebSocketCloseStatus.InternalServerError);
        (await Disconnected(host)).End.Failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task HostStop_ClosesEveryClientAtOnce_AndWaitsNoLongerThanTheCloseTimeout() {
        await using var host = await StartAsync(options => options.CloseTimeout = TimeSpan.FromSeconds(1));
        using var answering = await host.ConnectAsync(Ct);
        await Connected(host);
        Observer(host).Reset();
        using var silent = await host.ConnectAsync(Ct);
        await Connected(host);

        var stopping = Stopwatch.StartNew();
        var stop = host.Services.GetRequiredService<IHost>().StopAsync(Ct);
        (await WebSocketTestHost.ReceiveTextAsync(answering, Ct)).Should().BeNull();
        var told = stopping.Elapsed;
        await stop;

        ((int)answering.CloseStatus!).Should().Be(1012);
        told.Should().BeLessThan(TimeSpan.FromSeconds(1));
        stopping.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        host.Registry.Connections.Should().BeEmpty();
        // The silent one had the same frame waiting all along.
        (await WebSocketTestHost.ReceiveTextAsync(silent, Ct)).Should().BeNull();
        ((int)silent.CloseStatus!).Should().Be(1012);
    }

    [Fact]
    public async Task AStoppingHost_EndsAHandshakeInProgress_AndRefusesNewSockets() {
        await using var host = await StartAsync();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Handler(host).OnHandshake = async (handshake, ct) => {
            asked.SetResult();
            await handshake.ReceiveTextAsync(ct);
        };
        using var pending = await host.ConnectAsync(Ct);
        await asked.Task.WaitAsync(Ct);

        // Only the signal: the server itself still listens, as it does for a moment in every real shutdown.
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        (await WebSocketTestHost.ReceiveTextAsync(pending, Ct)).Should().BeNull();
        ((int)pending.CloseStatus!).Should().Be(1012);
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, host.HttpBase + host.Route) {
            Headers = {
                { "Connection", "Upgrade" }, { "Upgrade", "websocket" }, { "Sec-WebSocket-Version", "13" },
                { "Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==" }
            }
        };
        using var response = await http.SendAsync(request, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter!.Delta.Should().BePositive();
        host.Registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task CloseTimeout_CanBeSetPerConnection_AndMustBeAPositiveTime() {
        await using var host = await StartAsync(options => options.CloseTimeout = TimeSpan.FromMinutes(1));
        Handler(host).Settings = new WebSocketConnectionSettings { CloseTimeout = Short };
        using var client = await host.ConnectAsync(Ct);
        var sink = await Connected(host);

        await sink.CloseAsync(ct: Ct);

        var sending = async () => {
            while (true) {
                await WebSocketTestHost.SendTextAsync(client, "late", Ct);
                await Task.Delay(10, Ct);
            }
        };
        await sending.Should().ThrowAsync<WebSocketException>().WaitAsync(TimeSpan.FromSeconds(20), Ct);

        foreach (var refused in new[] { TimeSpan.Zero, Timeout.InfiniteTimeSpan }) {
            var start = async () => await StartAsync(options => options.CloseTimeout = refused);
            await start.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }
    }

    private static Task<WebSocketTestHost> StartAsync(
        Action<ElarionConnectionSocketOptions>? configure = null, Action<IServiceCollection>? services = null) {
        return WebSocketTestHost.StartAsync<ScriptedHandler>("/ws", Ct, collection => {
            collection.AddSingleton<AwaitableConnectionObserver>();
            collection.AddSingleton<IClientConnectionObserver>(sp =>
                sp.GetRequiredService<AwaitableConnectionObserver>());
            services?.Invoke(collection);
        }, configure);
    }

    private static ScriptedHandler Handler(WebSocketTestHost host) {
        return host.Services.GetRequiredService<ScriptedHandler>();
    }

    private static ScriptedProtocol Codec(WebSocketTestHost host) {
        return Handler(host).Protocol!;
    }

    private static AwaitableConnectionObserver Observer(WebSocketTestHost host) {
        return host.Services.GetRequiredService<AwaitableConnectionObserver>();
    }

    private static Task<IClientConnectionSink> Connected(WebSocketTestHost host) {
        return Observer(host).Connected.Task.WaitAsync(Ct);
    }

    private static Task<ClientConnectionDisconnect> Disconnected(WebSocketTestHost host) {
        return Observer(host).Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }

    private sealed class RefusingObserver : IClientConnectionObserver {
        public ValueTask OnConnectedAsync(IClientConnectionSink connection, CancellationToken ct = default) {
            return connection.CloseAsync(ClientConnectionCloseReason.Revoked, ct);
        }

        public ValueTask OnDisconnectedAsync(
            ClientConnection connection, ClientConnectionEnd end, CancellationToken ct = default) {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnIdentityPromotedAsync(
            ClientConnection previous, ClientConnection current, CancellationToken ct = default) {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedHandler : WebSocketConnectionHandler {
        public Func<WebSocketClientConnection, string, CancellationToken, Task>? OnText { get; set; }
        public Func<ValueTask>? OnIdle { get; set; }
        public Func<WebSocketHandshakeContext, CancellationToken, Task>? OnHandshake { get; set; }
        public WebSocketConnectionSettings? Settings { get; set; }
        public ScriptedProtocol? Protocol { get; set; }

        public override ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(
            HttpContext context, CancellationToken ct) {
            return ValueTask.FromResult<WebSocketConnectionAdmission>(new ScriptedSession(this));
        }
    }

    private sealed class ScriptedSession(ScriptedHandler handler) : WebSocketConnectionSession {
        public override WebSocketConnectionSettings? Settings => handler.Settings;

        public override async ValueTask<ClientConnectionTicket?> AuthenticateAsync(
            WebSocketHandshakeContext handshake, CancellationToken ct) {
            if (handler.OnHandshake is { } script) await script(handshake, ct);
            return new ClientConnectionTicket {
                Principal = new ClaimsPrincipal(new ClaimsIdentity("device")), PrincipalId = "dev-1"
            };
        }

        public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
            return handler.Protocol = new ScriptedProtocol(handler, connection);
        }
    }

    private sealed class ScriptedProtocol(ScriptedHandler handler, WebSocketClientConnection connection)
        : IClientConnectionProtocol {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _handled = new();

        public ConcurrentQueue<string> Messages { get; } = new();

        public TaskCompletionSource<ClientConnectionEnd> Closed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Handled(string message) {
            return Signal(message).Task;
        }

        public void Record(string message) {
            Messages.Enqueue(message);
            Signal(message).TrySetResult();
        }

        public async ValueTask OnTextAsync(string message, CancellationToken ct) {
            Record(message);
            if (handler.OnText is { } script) await script(connection, message, ct);
        }

        public ValueTask OnIdleAsync(CancellationToken ct) {
            return handler.OnIdle?.Invoke() ?? ValueTask.CompletedTask;
        }

        public ValueTask OnClosedAsync(ClientConnection closed, ClientConnectionEnd end, CancellationToken ct) {
            Closed.TrySetResult(end);
            return ValueTask.CompletedTask;
        }

        private TaskCompletionSource Signal(string message) {
            return _handled.GetOrAdd(message,
                static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
    }
}
