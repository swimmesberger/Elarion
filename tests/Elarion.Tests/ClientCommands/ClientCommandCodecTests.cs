using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Connections;
using Elarion.Connections.AspNetCore;
using Elarion.Connections.AspNetCore.Simulation;
using Elarion.Connections.Simulation;
using Elarion.Connections.Tcp;
using Elarion.Tests.Connections.Commands;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.ClientCommands;

/// <summary>
/// One codec that gives its client the commands it is sent and takes its reports, over a WebSocket and over TCP (spec 0144,
/// FR-016 and FR-019): the transports know nothing of commands.
/// </summary>
public sealed class ClientCommandCodecTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FR016_FR019_OverAWebSocket_ItCarriesCommands() {
        await using var host = await WebSocketTestHost.StartAsync<SocketHandler>("/ws", Ct, AddCommands);

        await CheckAsync(host.Services, async () => {
            var socket = await host.ConnectAsync(Ct);
            return new Client(async () => (await WebSocketTestHost.ReceiveTextAsync(socket, Ct))!,
                text => WebSocketTestHost.SendTextAsync(socket, text, Ct),
                () => {
                    socket.Abort();
                    socket.Dispose();
                    return Task.CompletedTask;
                });
        });
    }

    [Fact]
    public async Task FR016_FR019_OverTcp_ItCarriesCommands() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionConnections();
        AddCommands(services);
        await using var provider = services.BuildServiceProvider();

        await CheckAsync(provider, () => {
            var link = InMemoryTcpLink.Start(new TcpHandler(provider.GetRequiredService<IServiceScopeFactory>()),
                provider.GetRequiredService<IClientConnectionRegistry>(),
                static options => options.Framer = new DelimitedTcpFramer((byte)'\n'));
            return Task.FromResult(new Client(async () => (await link.Client.ReceiveTextAsync(Ct))!,
                async text => await link.Client.SendTextAsync(text, Ct),
                async () => {
                    await link.Client.DisposeAsync();
                    await link.DisposeAsync();
                }));
        });
    }

    private static void AddCommands(IServiceCollection services) {
        services.AddElarionInMemoryClientCommands();
        ClientCommandTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
    }

    private static async Task CheckAsync(IServiceProvider services, Func<Task<Client>> connect) {
        await using var caller = new CommandCaller(services, null, "kiosk-1");
        var first = await caller.SendAsync(new UpdateKiosk("4.2"));

        var client = await connect();
        (await client.Receive()).Should().Be($$"""{{first}} kiosk.update {"version":"4.2"}""");
        await client.Send($"{first} Running");
        // The connection breaks before the client could say how it ended.
        await client.Cut();
        client = await connect();
        (await client.Receive()).Should().StartWith($"{first} kiosk.update ", "it has not ended");

        var second = await caller.SendAsync(new ShowMessage("Closed today"));
        await client.Send($$"""{{first}} Succeeded {"from":"4.1","to":"4.2"}""");
        (await client.Receive()).Should().Be($$"""{{second}} kiosk.message {"text":"Closed today"}""");

        (await caller.Commands.GetResultAsync<KioskUpdated>(first, Ct)).Value.Should().Be(new KioskUpdated("4.1", "4.2"));
        (await caller.StateAsync(second)).Should().Be(ClientCommandState.Sent);
        await client.Cut();
    }

    private sealed record Client(Func<Task<string>> Receive, Func<string, Task> Send, Func<Task> Cut);

    private static ClientConnectionTicket Ticket() {
        return new ClientConnectionTicket {
            Principal = new ClaimsPrincipal(new ClaimsIdentity("kiosk")), PrincipalId = "kiosk-1"
        };
    }

    /// <summary>A command is <c>id name arguments</c>, a report <c>id state result</c>.</summary>
    private sealed class CommandLines(Func<string, CancellationToken, ValueTask> send, IServiceScopeFactory scopes)
        : IClientConnectionProtocol {
        private readonly CancellationTokenSource _closed = new();
        private Task _commands = Task.CompletedTask;
        private string _principal = "";

        public ValueTask OnOpenedAsync(ClientConnection connection, CancellationToken ct) {
            _principal = connection.PrincipalId!;
            _commands = SendCommandsAsync(connection, _closed.Token);
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnTextAsync(string message, CancellationToken ct) {
            var parts = message.Split(' ', 3);
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IClientCommandInbox>().ReportAsync(_principal, new ClientCommandReport {
                Id = Guid.Parse(parts[0]), State = Enum.Parse<ClientCommandState>(parts[1]),
                Result = parts.Length > 2 ? JsonElement.Parse(parts[2]) : null
            }, ct);
        }

        public ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
            return OnTextAsync(Encoding.UTF8.GetString(message.Span), ct);
        }

        public async ValueTask OnClosedAsync(ClientConnection connection, ClientConnectionEnd end, CancellationToken ct) {
            await _closed.CancelAsync();
            await _commands.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _closed.Dispose();
        }

        private async Task SendCommandsAsync(ClientConnection connection, CancellationToken ct) {
            var context = new DispatchScopeContext();
            context.Set(connection.Principal);
            context.Set(connection);
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.SeedScope(context);
            await foreach (var command in scope.ServiceProvider.GetRequiredService<IClientCommandInbox>().WatchAsync(_principal, ct))
                await send($"{command.Id} {command.Name} {command.Arguments.GetRawText()}", ct);
        }
    }

    private sealed class SocketHandler(IServiceScopeFactory scopes) : WebSocketConnectionHandler {
        public override ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(
            Microsoft.AspNetCore.Http.HttpContext context, CancellationToken ct) {
            return ValueTask.FromResult<WebSocketConnectionAdmission>(new Session(scopes));
        }

        private sealed class Session(IServiceScopeFactory scopes) : WebSocketConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(WebSocketHandshakeContext handshake,
                CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(Ticket());
            }

            public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
                return new CommandLines(connection.SendTextAsync, scopes);
            }
        }
    }

    private sealed class TcpHandler(IServiceScopeFactory scopes) : TcpConnectionHandler {
        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new Session(scopes));
        }

        private sealed class Session(IServiceScopeFactory scopes) : TcpConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(TcpHandshakeContext handshake,
                CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(Ticket());
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return new CommandLines(connection.SendTextAsync, scopes);
            }
        }
    }
}
