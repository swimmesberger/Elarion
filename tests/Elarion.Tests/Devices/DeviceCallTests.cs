using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Connections.PostgreSql;
using Elarion.Connections.Simulation;
using Elarion.Devices;
using Elarion.Tests.Connections.Calls;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Elarion.Tests.Devices.DeviceOpenWorkContractTests;

namespace Elarion.Tests.Devices;

/// <summary>Client calls to devices over the device link, spoken as raw JSON (spec 0133, FR-020 to FR-026).</summary>
public sealed class DeviceCallTests {
    private const string Hello = """{"jsonrpc":"2.0","id":1,"method":"devices.hello","params":{"configuration":{"version":1}}}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // FR-020.
    [Fact]
    public async Task ADeviceTheCallerDoesNotSee_OrThatIsNotActive_IsNotAsked() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync("acme");
        using var socket = await host.ConnectAsync(bearer);
        await socket.CallAsync(Hello);

        (await ReadAsync(host, "nobody", "acme")).Should().Be(DeviceErrorCodes.NotFound);
        (await ReadAsync(host, device.Id, "other")).Should().Be(DeviceErrorCodes.NotFound);
        await using var caller = new DeviceCaller(host.Services, "acme");
        (await caller.Devices.BlockAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();
        (await ReadAsync(host, device.Id, "acme")).Should().Be(DeviceErrorCodes.State);
    }

    // FR-022.
    [Fact]
    public async Task ADevice_IsAskedOnlyAfterItsHello() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);

        (await ReadAsync(host, device.Id)).Should().Be(ClientCallErrorCodes.NotConnected);

        (await socket.CallAsync(Hello))["result"].Should().NotBeNull();
        var call = ReadAsync(host, device.Id);
        (await socket.ReceiveAsync())!.ToJsonString().Should()
            .Be("""{"jsonrpc":"2.0","id":1,"method":"valve.read","params":{"samples":1}}""");
        await AnswerAsync(socket, 1, 40);
        (await call).Should().Be("40 %");
    }

    // FR-022: a device has its answer before the server knows that it was sent, and whoever hears of it may ask at once.
    [Fact]
    public async Task ACall_ThatComesWhileTheHelloIsBeingAnswered_WaitsForTheAnswer() {
        var sent = new TaskCompletionSource();
        await using var host = await DeviceProtocolHost.StartAsync(services =>
            services.AddSingleton<IStartupFilter>(new HeldSockets(sent.Task)));
        var (device, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);
        (await socket.CallAsync(Hello))["result"].Should().NotBeNull();

        var call = ReadAsync(host, device.Id);
        await Task.WhenAny(call, Task.Delay(TimeSpan.FromMilliseconds(200), Ct));
        call.IsCompleted.Should().BeFalse("the device is connected and said hello");
        sent.SetResult();

        (await socket.ReceiveAsync())!["method"]!.GetValue<string>().Should().Be("valve.read");
        await AnswerAsync(socket, 1, 40);
        (await call).Should().Be("40 %");
        // A device may say hello again on the same link, and its calls go on one after the other.
        (await socket.CallAsync(Hello))["result"].Should().NotBeNull();
        call = ReadAsync(host, device.Id);
        await socket.ReceiveAsync();
        await AnswerAsync(socket, 2, 50);
        (await call).Should().Be("50 %");
    }

    // FR-024.
    [Fact]
    public async Task Calls_GoOneAfterTheOther_InTheirOrder_AndOnlyTenWait() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);
        await socket.CallAsync(Hello);
        var link = host.Services.GetRequiredService<IClientConnectionRegistry>().GetForPrincipal(device.Id).Single();

        // The sink itself, so that each has reached the link before the next one.
        var calls = Enumerable.Range(1, 11).Select(samples => link.InvokeAsync<ReadValve, ValveReading>("valve.read",
            new ReadValve(samples), new ClientInvokeOptions { Timeout = TimeSpan.FromSeconds(30) }, Ct).AsTask()).ToArray();
        (await ReadAsync(host, device.Id)).Should().Be(ClientCallErrorCodes.Busy);

        for (var samples = 1; samples <= calls.Length; samples++) {
            var asked = (await socket.ReceiveAsync())!;
            asked["params"]!["samples"]!.GetValue<int>().Should().Be(samples);
            // Nothing else is out: the answer to the report is the next thing the device hears.
            await socket.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"devices.report","params":{}}""");
            (await socket.ReceiveAsync())!["method"].Should().BeNull();
            await AnswerAsync(socket, asked["id"]!.GetValue<long>(), samples);
            (await calls[samples - 1]).Percent.Should().Be(samples);
        }
    }

    // FR-023, FR-024.
    [Fact]
    public async Task AnAnswerThatComesTooLate_IsIgnored_AndTheNextCallGoesOn() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);
        await socket.CallAsync(Hello);

        (await ReadAsync(host, device.Id, timeout: 1)).Should().Be(ClientCallErrorCodes.NoAnswer);
        var next = ReadAsync(host, device.Id);
        (await socket.ReceiveAsync())!["id"]!.GetValue<int>().Should().Be(1);
        (await socket.ReceiveAsync())!["id"]!.GetValue<int>().Should().Be(2);
        await AnswerAsync(socket, 1, 11);
        await AnswerAsync(socket, 2, 22);

        (await next).Should().Be("22 %");
    }

    // FR-013, FR-024: a caller who has gone does not make the device answer two at once.
    [Fact]
    public async Task WhenACallerLeaves_TheNextCallWaitsForTheDevice() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);
        await socket.CallAsync(Hello);
        using var leaves = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var left = ReadAsync(host, device.Id, timeout: 30, cancellationToken: leaves.Token);
        (await socket.ReceiveAsync())!["id"]!.GetValue<int>().Should().Be(1);
        await leaves.CancelAsync();
        await FluentActions.Awaiting(() => left).Should().ThrowAsync<OperationCanceledException>();

        (await ReadAsync(host, device.Id, timeout: 1)).Should().Be(ClientCallErrorCodes.Busy);
        await AnswerAsync(socket, 1, 11);
        var next = ReadAsync(host, device.Id);
        // The call that was busy was never sent.
        (await socket.ReceiveAsync())!["id"]!.GetValue<int>().Should().Be(2);
        await AnswerAsync(socket, 2, 22);
        (await next).Should().Be("22 %");
    }

    // FR-024.
    [Fact]
    public async Task ACall_AndACommand_DoNotWaitForEachOther() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        await using var caller = new DeviceCaller(host.Services);
        using var socket = await host.ConnectAsync(bearer);
        await socket.CallAsync(Hello);
        await caller.SendAsync(device.Id, new Blink());
        (await socket.ReceiveAsync())!["method"]!.GetValue<string>().Should().Be("device.command");

        var call = ReadAsync(host, device.Id);
        (await socket.ReceiveAsync())!["method"]!.GetValue<string>().Should().Be("valve.read");
        caller.Contents.Set(device.Id, "next");
        (await caller.Configurations.ChangedAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();
        (await socket.ReceiveAsync())!["method"]!.GetValue<string>().Should().Be("device.configure");
        await AnswerAsync(socket, 1, 40);

        (await call).Should().Be("40 %");
    }

    // FR-011, FR-023.
    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":{"percent":"many"}}""", ClientCallErrorCodes.NoAnswer)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":null}""", ClientCallErrorCodes.NoAnswer)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-32601,"message":"no"}}""", ClientCallErrorCodes.CallUnsupported)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":"x","message":7}}""", ClientCallErrorCodes.CallFailed)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":"stuck"}""", ClientCallErrorCodes.CallFailed)]
    public async Task WhateverADeviceAnswers_TheLinkGoesOn(string answer, string code) {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);
        await socket.CallAsync(Hello);
        var call = ReadAsync(host, device.Id);
        await socket.ReceiveAsync();

        await socket.SendAsync(answer);

        (await call).Should().Be(code);
        (await socket.CallAsync("""{"jsonrpc":"2.0","id":2,"method":"devices.report","params":{}}"""))["result"].Should().NotBeNull();
    }

    // FR-026: the presence of a device follows the last time its connection was heard.
    [Fact]
    public async Task AnAnswer_IsAContact() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        await using var caller = new DeviceCaller(host.Services);
        using var socket = await host.ConnectAsync(bearer);
        await socket.CallAsync(Hello);
        var link = host.Services.GetRequiredService<IClientConnectionRegistry>().GetForPrincipal(device.Id).Single();
        var call = ReadAsync(host, device.Id);
        await socket.ReceiveAsync();
        caller.Time.Advance(TimeSpan.FromSeconds(1)); // less than the call has
        link.LastHeardAt.Should().BeBefore(caller.Time.GetUtcNow());

        await AnswerAsync(socket, 1, 40);

        (await call).Should().Be("40 %");
        link.LastHeardAt.Should().Be(caller.Time.GetUtcNow());
    }

    // FR-010, FR-026.
    [Fact]
    public async Task WhenTheLinkEnds_TheCallEnds_AndTheHistoryKnowsNothingOfCalls() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        await using var caller = new DeviceCaller(host.Services);
        var socket = await host.ConnectAsync(bearer);
        await socket.CallAsync(Hello);
        var before = await HistoryAsync();
        var started = Stopwatch.GetTimestamp();
        var call = ReadAsync(host, device.Id, timeout: 60);
        await socket.ReceiveAsync();

        socket.Dispose();

        (await call).Should().Be(ClientCallErrorCodes.NoAnswer);
        Stopwatch.GetElapsedTime(started).Should().BeLessThan(TimeSpan.FromSeconds(30));
        (await HistoryAsync()).Should().Equal(before);

        async Task<IEnumerable<string>> HistoryAsync() {
            return (await caller.Devices.ListHistoryAsync(device.Id, cancellationToken: Ct)).Items.Select(static entry => entry.Kind);
        }
    }

    private static Task AnswerAsync(ProtocolSocket socket, long id, int percent) {
        return socket.SendAsync(new JsonObject {
            ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["percent"] = percent }
        }.ToJsonString());
    }

    // What the device measures, or the code of the error.
    private static async Task<string?> ReadAsync(DeviceProtocolHost host, string deviceId, string? tenant = null, int? timeout = null,
        CancellationToken? cancellationToken = null) {
        await using var caller = new DeviceCaller(host.Services, tenant);
        var result = await caller.Services.GetRequiredService<IDeviceCalls>().CallAsync(deviceId, new ReadValve(1),
            new ClientCallOptions { Timeout = timeout is { } seconds ? TimeSpan.FromSeconds(seconds) : null }, cancellationToken ?? Ct);
        return result.IsSuccess ? $"{result.Value.Percent} %" : result.Error.Code;
    }

    /// <summary>Lets the server's sends reach the device at once and end only with <paramref name="end"/>.</summary>
    private sealed class HeldSockets(Task end) : IStartupFilter {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) {
            return app => {
                app.Use((HttpContext context, RequestDelegate inner) => {
                    if (context.Features.Get<IHttpWebSocketFeature>() is { } sockets)
                        context.Features.Set<IHttpWebSocketFeature>(new Feature(sockets, end));
                    return inner(context);
                });
                next(app);
            };
        }

        private sealed class Feature(IHttpWebSocketFeature inner, Task end) : IHttpWebSocketFeature {
            public bool IsWebSocketRequest => inner.IsWebSocketRequest;

            public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) {
                return new Socket(await inner.AcceptAsync(context), end);
            }
        }

        private sealed class Socket(WebSocket inner, Task end) : WebSocket {
            public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
            public override string? CloseStatusDescription => inner.CloseStatusDescription;
            public override WebSocketState State => inner.State;
            public override string? SubProtocol => inner.SubProtocol;

            public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
                CancellationToken cancellationToken) {
                await inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
                await end.WaitAsync(cancellationToken);
            }

            public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) {
                return inner.ReceiveAsync(buffer, cancellationToken);
            }

            public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) {
                return inner.CloseAsync(closeStatus, statusDescription, cancellationToken);
            }

            public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
                CancellationToken cancellationToken) {
                return inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
            }

            public override void Abort() {
                inner.Abort();
            }

            public override void Dispose() {
                inner.Dispose();
            }
        }
    }
}

/// <summary>A call to a device that is connected to another node (spec 0133, FR-008, FR-020).</summary>
[Trait("Category", "Integration")]
public sealed class DeviceCallNodesTests(PostgreSqlDevicesFixture fixture) : IClassFixture<PostgreSqlDevicesFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task ADeviceOfAnotherNode_IsAsked(StoreHost kind) {
        var shared = await fixture.GetHostAsync(kind);
        await using var here = await StartAsync(shared);
        await using var there = await StartAsync(shared);
        await using var caller = new DeviceCaller(here.Services);
        var device = (await caller.PairAsync((await caller.CreateAsync()).Id)).Device;
        var connection = new SimulatedClientConnection(device.Id) {
            InvokeResponder = static (_, request) => ValueTask.FromResult<object>(new ValveReading(((ReadValve)request).Samples * 10))
        };
        var calls = caller.Services.GetRequiredService<IDeviceCalls>();

        (await calls.CallAsync(device.Id, new ReadValve(4), cancellationToken: Ct)).Error.Code.Should()
            .Be(ClientCallErrorCodes.NotConnected);
        await there.Services.GetRequiredService<IClientConnectionRegistry>().RegisterAsync(connection, Ct);

        (await calls.CallAsync(device.Id, new ReadValve(4), cancellationToken: Ct)).Value.Percent.Should().Be(40);
        await RelayOf(here).StopAsync(Ct);
        await RelayOf(there).StopAsync(Ct);
    }

    // With the one connection of the pool held during the call, the device's own request would wait for it and fail.
    [Fact]
    public async Task ACallThatWaits_HoldsNoDatabaseConnection() {
        var shared = await fixture.GetHostAsync(StoreHost.Sql);
        await using var node = fixture.CreatePeer(shared, Configure, poolSize: 1);
        string id;
        await using (var pairing = new DeviceCaller(node.Services))
            id = (await pairing.PairAsync((await pairing.CreateAsync()).Id)).Device.Id;
        await node.Services.GetRequiredService<IClientConnectionRegistry>().RegisterAsync(new SimulatedClientConnection(id) {
            InvokeResponder = async (_, _) => {
                await using var device = new DeviceCaller(node.Services);
                return new ValveReading((await device.Devices.FindAsync(id, Ct))!.Id.Length);
            }
        }, Ct);
        await using var caller = new DeviceCaller(node.Services);

        var answer = await caller.Services.GetRequiredService<IDeviceCalls>().CallAsync(id, new ReadValve(1), cancellationToken: Ct);

        answer.Value.Percent.Should().Be(id.Length);
    }

    private async Task<StoreTestHost> StartAsync(StoreTestHost shared) {
        var node = fixture.CreatePeer(shared, Configure);
        await RelayOf(node).StartAsync(Ct);
        await Eventually(() => Task.FromResult(RelayOf(node).Listens > 0));
        return node;
    }

    private static void Configure(IServiceCollection services) {
        // The clock of the fixture stands still, and with it the time of a call.
        services.AddSingleton(TimeProvider.System);
        ClientCallTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
    }

    private static PostgreSqlClientCallRelay RelayOf(StoreTestHost node) {
        return node.Services.GetRequiredService<PostgreSqlClientCallRelay>();
    }
}
