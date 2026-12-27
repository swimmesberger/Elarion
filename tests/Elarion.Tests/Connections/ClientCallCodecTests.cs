using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Serialization;
using Elarion.Connections;
using Elarion.Connections.AspNetCore;
using Elarion.Connections.AspNetCore.Simulation;
using Elarion.Connections.Simulation;
using Elarion.Connections.Tcp;
using Elarion.Tests.Connections.Calls;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>
/// One codec with <c>InvokeAsync</c> that knows nothing of client calls, over a WebSocket and over TCP (spec 0133, FR-010
/// and FR-016).
/// </summary>
public sealed class ClientCallCodecTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OverAWebSocket_ItCarriesCalls() {
        await using var host = await WebSocketTestHost.StartAsync<SocketHandler>("/ws", Ct,
            static services => ClientCallTestsModuleElarionModuleServices.ConfigureDefaultServices(services));
        using var socket = await host.ConnectAsync(Ct);

        await CheckAsync(host.Services, async () => (await WebSocketTestHost.ReceiveTextAsync(socket, Ct))!,
            answer => WebSocketTestHost.SendTextAsync(socket, answer, Ct),
            () => {
                socket.Abort();
                return Task.CompletedTask;
            });
    }

    [Fact]
    public async Task OverTcp_ItCarriesCalls() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionConnections();
        ClientCallTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        await using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredService<IElarionJsonSerialization>();
        await using var link = InMemoryTcpLink.Start(new TcpHandler(json),
            provider.GetRequiredService<IClientConnectionRegistry>(),
            static options => options.Framer = new DelimitedTcpFramer((byte)'\n'));

        await CheckAsync(provider, async () => (await link.Client.ReceiveTextAsync(Ct))!,
            async answer => await link.Client.SendTextAsync(answer, Ct),
            async () => await link.Client.DisposeAsync());
    }

    private static async Task CheckAsync(IServiceProvider services, Func<Task<string>> receive, Func<string, Task> answer,
        Func<Task> cut) {
        var registry = services.GetRequiredService<IClientConnectionRegistry>();
        while (registry.Connections.Count == 0) await Task.Delay(10, Ct);

        await using var scope = services.CreateAsyncScope();
        var calls = scope.ServiceProvider.GetRequiredService<IClientCalls>();
        var gateway = ClientCallTarget.Principal("gateway-1");

        var first = calls.CallAsync(gateway, new ScanForMowers(3), cancellationToken: Ct);
        (await receive()).Should().Be("""1 mower.scan {"seconds":3}""");
        await answer("""1 {"names":["A","B"]}""");
        (await first).Value.Names.Should().Equal("A", "B");

        var refused = calls.CallAsync(gateway, new ReadBattery(), cancellationToken: Ct);
        (await receive()).Should().StartWith("2 battery.level ");
        await answer("2 !no battery");
        var error = (await refused).Error;
        error.Code.Should().Be(ClientCallErrorCodes.CallFailed);
        error.Message.Should().Be("no battery");

        var wrong = calls.CallAsync(gateway, new ReadBattery(), cancellationToken: Ct);
        await receive();
        await answer("""3 {"level":3}""");
        ClientCallTests.Code(await wrong).Should().Be(ClientCallErrorCodes.NoAnswer);

        // The connection breaks: a minute would be left.
        var broken = calls.CallAsync(gateway, new ReadBattery(),
            new ClientCallOptions { Timeout = TimeSpan.FromSeconds(60) }, Ct).AsTask();
        await receive();
        await cut();
        ClientCallTests.Code(await broken.WaitAsync(TimeSpan.FromSeconds(20), Ct)).Should().Be(ClientCallErrorCodes.NoAnswer);
    }

    private static ClientConnectionTicket Ticket() {
        return new ClientConnectionTicket {
            Principal = new ClaimsPrincipal(new ClaimsIdentity("device")), PrincipalId = "gateway-1"
        };
    }

    /// <summary>A request is <c>number name arguments</c>, its answer <c>number result</c> or <c>number !error</c>.</summary>
    private sealed class NumberedLines(Func<string, CancellationToken, ValueTask> send, IElarionJsonSerialization json)
        : IClientConnectionProtocol {
        private readonly ConnectionPendingRequests<int, string> _asked = new();
        private int _last;

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(string name, TRequest request,
            ClientInvokeOptions? options, CancellationToken ct) where TRequest : class {
            var number = Interlocked.Increment(ref _last);
            var arguments = JsonSerializer.Serialize(request, json.GetTypeInfo<TRequest>());
            var answer = await _asked.SendAndWaitAsync(number, token => send($"{number} {name} {arguments}", token),
                options?.Timeout, ct);
            if (answer.StartsWith('!')) throw new ClientCallException(ClientCallFailureReason.Failed, answer[1..]);
            return JsonSerializer.Deserialize(answer, json.GetTypeInfo<TResponse>())!;
        }

        public ValueTask OnTextAsync(string message, CancellationToken ct) {
            var space = message.IndexOf(' ', StringComparison.Ordinal);
            _asked.TryComplete(int.Parse(message[..space], System.Globalization.CultureInfo.InvariantCulture), message[(space + 1)..]);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
            return OnTextAsync(Encoding.UTF8.GetString(message.Span), ct);
        }

        public ValueTask OnClosedAsync(ClientConnection connection, ClientConnectionEnd end, CancellationToken ct) {
            _asked.FailAll(new ClientConnectionClosedException(connection.ConnectionId));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SocketHandler(IElarionJsonSerialization json) : WebSocketConnectionHandler {
        public override ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(
            Microsoft.AspNetCore.Http.HttpContext context, CancellationToken ct) {
            return ValueTask.FromResult<WebSocketConnectionAdmission>(new Session(json));
        }

        private sealed class Session(IElarionJsonSerialization json) : WebSocketConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(WebSocketHandshakeContext handshake,
                CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(Ticket());
            }

            public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
                return new NumberedLines(connection.SendTextAsync, json);
            }
        }
    }

    private sealed class TcpHandler(IElarionJsonSerialization json) : TcpConnectionHandler {
        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new Session(json));
        }

        private sealed class Session(IElarionJsonSerialization json) : TcpConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(TcpHandshakeContext handshake,
                CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(Ticket());
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return new NumberedLines(connection.SendTextAsync, json);
            }
        }
    }
}
