using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.Devices;
using Elarion.Devices.Updates;
using Elarion.Tests.Connections.Calls;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Elarion.Tests.Devices.DeviceOpenWorkContractTests;

namespace Elarion.Tests.Devices;

/// <summary>The device protocol on its address, spoken as raw JSON (spec 0121, FR-024 to FR-039).</summary>
public sealed class DeviceProtocolTests {
    private const string Hello = """{"jsonrpc":"2.0","id":1,"method":"devices.hello","params":{"configuration":{"version":1}}}""";
    private const string Report = """{"jsonrpc":"2.0","id":2,"method":"devices.report","params":{"softwareVersion":"2"}}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Vectors => [.. DeviceVectors.Load().Select(static vector => vector.Name)];

    // FR-039: the server plays its side of every vector.
    [Theory]
    [MemberData(nameof(Vectors))]
    public async Task TheServer_AnswersEveryVector(string name) {
        var vector = DeviceVectors.Load().Single(vector => vector.Name == name);
        var release = new OneRelease();
        await using var host = await DeviceProtocolHost.StartAsync(services => services.AddSingleton<IDeviceUpdates>(release));
        var (device, bearer) = await host.PairAsync();
        await using var caller = new DeviceCaller(host.Services);
        var known = new Dictionary<string, string> { ["<token>"] = DeviceToken.Create() };
        if (vector.IsAnonymous) {
            device = await caller.CreateAsync(DeviceKindsUnderTest.Configured);
            known["<code>"] = (await caller.IssueAsync(device.Id)).Code;
        }

        known["<device>"] = device.Id;
        var socket = vector.OverALink ? await host.ConnectAsync(bearer) : null;
        JsonNode? answer = null;
        Task<string?>? call = null;
        foreach (var step in vector.Steps)
            switch (step) {
                case { When: "command" }:
                    var arguments = step.Arguments!;
                    known["<command>"] = (await caller.SendAsync(device.Id, step.Name == "blink"
                        ? new Blink() : new OpenValve { Percent = arguments["percent"]!.GetValue<int>() })).ToString();
                    break;
                case { When: "configuration" }:
                    caller.Contents.Set(device.Id, step.Text!);
                    (await caller.Configurations.ChangedAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();
                    break;
                case { When: "update" }:
                    release.Offer(new DeviceReleaseUpload {
                        Manifest = step.Arguments!["manifest"]!.GetValue<string>(), Image = new byte[1],
                        Signature = Convert.FromBase64String(step.Arguments["signature"]!.GetValue<string>())
                    });
                    known["<release>"] = release.Id.ToString();
                    break;
                case { When: "call" }:
                    call = step.Name == "valve.read"
                        ? CallAsync(new ReadValve(step.Arguments!["samples"]!.GetValue<int>()), static reading => $"{reading.Percent} %")
                        : CallAsync(new BlinkLamp(), static _ => "done");
                    break;
                case { When: "break" }:
                    socket!.Dispose();
                    socket = await host.ConnectAsync(bearer);
                    break;
                case { From: "device" } when socket is not null:
                    await socket.SendAsync(DeviceVectors.Fill(step.Message!, known));
                    break;
                case { From: "device" }:
                    answer = await host.CallAsync(DeviceVectors.Fill(step.Message!, known), vector.IsAnonymous ? null : bearer);
                    break;
                default:
                    DeviceVectors.Check(step.Message!, socket is null ? answer : await socket.ReceiveAsync(), known);
                    break;
            }

        (call is null ? null : await call).Should().Be(name switch {
            "a call is answered" => "40 %",
            "a call fails on the device" => ClientCallErrorCodes.CallFailed,
            "a call the device does not know" => ClientCallErrorCodes.CallUnsupported,
            _ => null
        });
        socket?.Dispose();

        async Task<string?> CallAsync<TResult>(IClientCall<TResult> asked, Func<TResult, string> show) {
            var result = await caller.Services.GetRequiredService<IDeviceCalls>().CallAsync(device.Id, asked, cancellationToken: Ct);
            return result.IsSuccess ? show(result.Value) : result.Error.Code;
        }
    }

    // FR-024, FR-025.
    [Fact]
    public async Task WhoeverIsNotSignedIn_IsRefusedBeforeAnyMessage() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        var wrong = $"Bearer {device.Id}.{DeviceToken.Create()}";

        foreach (var credential in new[] { null, wrong, "Bearer eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJhIn0.c2lnbmF0dXJl" }) {
            foreach (var message in new[] { Hello, "no json", "[]" })
                (await StatusAsync(message, credential)).Should().Be(HttpStatusCode.Unauthorized);
            (await UpgradeAsync(host, credential)).Should().Contain("401");
        }

        await using (var caller = new DeviceCaller(host.Services)) await caller.Devices.BlockAsync(device.Id, Ct);
        (await StatusAsync(Hello, bearer)).Should().Be(HttpStatusCode.Forbidden);
        (await UpgradeAsync(host, bearer)).Should().Contain("403");
        (await StatusAsync(Hello, wrong)).Should().Be(HttpStatusCode.Unauthorized, "only who proves to be the device learns it");

        async Task<HttpStatusCode> StatusAsync(string message, string? credential) {
            using var response = await host.PostAsync(message, credential);
            (await response.Content.ReadAsStringAsync(Ct)).Should().BeEmpty();
            (response.Headers.WwwAuthenticate.Count > 0).Should().Be(response.StatusCode == HttpStatusCode.Unauthorized);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task ALink_NeedsTheSubprotocol() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (_, bearer) = await host.PairAsync();

        (await UpgradeAsync(host, bearer, "elarion.device.v2")).Should().Contain("400");
        (await UpgradeAsync(host, bearer, null)).Should().Contain("400");
    }

    // FR-026: a device that lost its answer pairs again without a credential; over a link the method does not exist.
    [Fact]
    public async Task Pairing_IsForAPostOnly_AndWhatItAnswersSignsIn() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (_, bearer) = await host.PairAsync();
        string code;
        await using (var caller = new DeviceCaller(host.Services))
            code = (await caller.IssueAsync((await caller.CreateAsync(DeviceKindsUnderTest.Configured)).Id)).Code;
        var pair = $$$"""{"jsonrpc":"2.0","id":7,"method":"devices.pair","params":{"code":"{{{code}}}"}}""";

        using (var socket = await host.ConnectAsync(bearer))
            ErrorOf(await socket.CallAsync(pair)).Should().Be("-32601 method_not_found");
        // A token that is no longer good does not keep a device from pairing again.
        var paired = (await host.CallAsync(pair, bearer + "x"))["result"]!;

        var signedIn = $"Bearer {paired["deviceId"]}.{paired["token"]}";
        (await host.CallAsync(Hello, signedIn))["result"].Should().NotBeNull();
        var replaced = (await host.CallAsync("""{"jsonrpc":"2.0","id":1,"method":"devices.replaceToken"}""", signedIn))["result"]!;
        replaced["deviceId"]!.GetValue<string>().Should().Be(paired["deviceId"]!.GetValue<string>());
        (await host.CallAsync(Hello, $"Bearer {replaced["deviceId"]}.{replaced["token"]}"))["result"].Should().NotBeNull();
    }

    // FR-031.
    [Fact]
    public async Task AnOperationOfTheApplication_RunsAsTheDevice_WhenItIsForConnections() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);

        foreach (var call in new Func<string, Task<JsonNode>>[] { socket.CallAsync, message => host.CallAsync(message, bearer) }) {
            (await call("""{"jsonrpc":"2.0","id":"x","method":"greenhouse.whoami","params":{}}"""))["result"]!["percent"]!
                .GetValue<int>().Should().Be(device.Id.Length);
            ErrorOf(await call("""{"jsonrpc":"2.0","id":"x","method":"greenhouse.forPeople","params":{}}"""))
                .Should().Be("-32601 method_not_found");
        }
    }

    [Fact]
    public async Task ADeviceThatSaysACommandIsRunning_IsNotAnsweredItAgain_UntilItAsksWithoutSayingSo() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        await using var caller = new DeviceCaller(host.Services);
        var command = await caller.SendAsync(device.Id, new Blink());

        (await CommandOf("")).Should().Be(command.ToString());
        (await CommandOf($$"""{"id":"{{command}}","state":"running"}""")).Should().BeNull();
        (await CommandOf("")).Should().Be(command.ToString(), "a device that lost it can ask again");

        async Task<string?> CommandOf(string outcome) {
            var parameters = outcome == "" ? "{}" : $$"""{"command":{{outcome}}}""";
            var answer = await host.CallAsync(
                $$$"""{"jsonrpc":"2.0","id":1,"method":"devices.report","params":{{{parameters}}}}""", bearer);
            return answer["result"]!["command"]?["id"]!.GetValue<string>();
        }
    }

    // FR-033.
    [Fact]
    public async Task ALink_AnswersInOrder_NoNotification_AndGoesOnAfterNonsense() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);

        await socket.SendAsync("""{"jsonrpc":"2.0","method":"devices.report","params":{"softwareVersion":"told"}}""");
        for (var id = 10; id < 30; id++)
            await socket.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"devices.report","params":{}}""");
        for (var id = 10; id < 30; id++) (await socket.ReceiveAsync())!["id"]!.GetValue<int>().Should().Be(id);
        await using (var caller = new DeviceCaller(host.Services))
            (await caller.Devices.FindAsync(device.Id, Ct))!.SoftwareVersion.Should().Be("told");

        ErrorOf(await socket.CallAsync("{")).Should().Be("-32700 parse_error");
        ErrorOf(await socket.CallAsync("7")).Should().Be("-32600 invalid_request");
        ErrorOf(await socket.CallAsync("""{"jsonrpc":"1.0","id":1,"method":"devices.report"}""")).Should().Be("-32600 invalid_request");
        ErrorOf(await socket.CallAsync("""{"jsonrpc":"2.0","id":1,"method":"devices.report","params":{"uptimeSeconds":"long"}}"""))
            .Should().Be("-32602 invalid_params");
        ErrorOf(await socket.CallAsync("""{"jsonrpc":"2.0","id":1,"method":"devices.report","params":{"command":{"id":"x","state":"done"}}}"""))
            .Should().EndWith(DeviceErrorCodes.ReportInvalid);
        (await socket.CallAsync(Report))["result"].Should().NotBeNull();
        using var told = await host.PostAsync("""{"jsonrpc":"2.0","method":"devices.report","params":{}}""", bearer);
        told.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // FR-027: three reports fit into the time a device may be silent.
    [Fact]
    public async Task TheHello_TellsWhatTheHostSaid() {
        await using var host = await DeviceProtocolHost.StartAsync(configure: static options => {
            options.MaxMessageBytes = 2000;
            options.ReconnectSpread = TimeSpan.FromMinutes(2);
            options.ReportInterval = TimeSpan.FromHours(1);
        });
        var (_, bearer) = await host.PairAsync();
        await using var caller = new DeviceCaller(host.Services);
        var limited = await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id, sendToken: false);

        var hello = (await host.CallAsync(Hello, bearer))["result"]!;
        hello["reportSeconds"]!.GetValue<int>().Should().Be(3600);
        hello["reconnectSeconds"]!.GetValue<int>().Should().Be(120);
        hello["maxMessageBytes"]!.GetValue<int>().Should().Be(2000);
        hello["time"]!.GetValue<long>().Should().Be(caller.Time.GetUtcNow().ToUnixTimeMilliseconds());
        (await host.CallAsync(Hello, $"Bearer {limited.Device.Id}.{limited.Token}"))["result"]!["reportSeconds"]!
            .GetValue<int>().Should().Be(60);
    }

    // FR-036: a device has no room for more than it was told. The command follows with the next answer.
    [Fact]
    public async Task AnAnswer_IsNeverLargerThanTheDeviceWasTold() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        await using var caller = new DeviceCaller(host.Services);
        caller.Contents.Set(device.Id, new string('x', DeviceConfigurationLimits.MaxBytes - 100));
        var command = await caller.SendAsync(device.Id, new OpenValve { Note = new string('y', ClientCommandLimits.MaxBytes - 100) });

        var hello = await host.CallAsync("""{"jsonrpc":"2.0","id":1,"method":"devices.hello","params":{}}""", bearer);
        hello.ToJsonString().Length.Should().BeLessThanOrEqualTo(hello["result"]!["maxMessageBytes"]!.GetValue<int>());
        hello["result"]!["configuration"].Should().NotBeNull();
        hello["result"]!["command"].Should().BeNull();

        var report = await host.CallAsync(
            """{"jsonrpc":"2.0","id":2,"method":"devices.report","params":{"configuration":{"version":1}}}""", bearer);
        report["result"]!["command"]!["id"]!.GetValue<string>().Should().Be(command.ToString());
    }

    // FR-036: an update waits for both; it is offered with every answer.
    [Fact]
    public async Task AnOffer_IsLeftOut_WhereItDoesNotFit() {
        using var build = new DeviceBuild();
        var release = new OneRelease();
        release.Offer(build.Release(5, models: [.. Enumerable.Range(0, 60).Select(static model => $"{model:00}-{new string('m', 50)}")]));
        await using var host = await DeviceProtocolHost.StartAsync(services => services.AddSingleton<IDeviceUpdates>(release));
        var (device, bearer) = await host.PairAsync();
        await using var caller = new DeviceCaller(host.Services);
        caller.Contents.Set(device.Id, new string('x', DeviceConfigurationLimits.MaxBytes - 100));
        await caller.SendAsync(device.Id, new OpenValve { Note = new string('y', 12 * 1024) });

        var hello = await host.CallAsync("""{"jsonrpc":"2.0","id":1,"method":"devices.hello","params":{}}""", bearer);
        hello.ToJsonString().Length.Should().BeLessThanOrEqualTo(hello["result"]!["maxMessageBytes"]!.GetValue<int>());
        hello["result"]!["configuration"].Should().NotBeNull();
        hello["result"]!["command"].Should().NotBeNull();
        hello["result"]!["update"].Should().BeNull();

        var report = await host.CallAsync(
            """{"jsonrpc":"2.0","id":2,"method":"devices.report","params":{"configuration":{"version":1}}}""", bearer);
        report["result"]!["update"].Should().NotBeNull();
    }

    // FR-036.
    [Fact]
    public async Task AMessageThatIsTooLarge_IsNotRead() {
        await using var host = await DeviceProtocolHost.StartAsync(configure: static options => options.MaxMessageBytes = 2000);
        var (_, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);
        var large = Report.Replace("\"2\"", $"\"{new string('x', 2000)}\"");

        using var response = await host.PostAsync(large, bearer);
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        await socket.SendAsync(large);
        (await socket.ReceiveAsync()).Should().BeNull();
        socket.CloseStatus.Should().Be(WebSocketCloseStatus.MessageTooBig);
    }

    // FR-032.
    [Fact]
    public async Task ANewerLink_EndsTheOlderWith4001() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (device, bearer) = await host.PairAsync();
        using var older = await host.ConnectAsync(bearer);
        (await older.CallAsync(Hello))["result"].Should().NotBeNull();

        using var newer = await host.ConnectAsync(bearer);

        (await older.ReceiveAsync()).Should().BeNull();
        older.CloseStatus.Should().Be((WebSocketCloseStatus)4001);
        (await newer.CallAsync(Hello))["result"].Should().NotBeNull();
        await using var caller = new DeviceCaller(host.Services);
        var command = await caller.SendAsync(device.Id, new Blink());
        (await newer.ReceiveAsync())!["params"]!["id"]!.GetValue<string>().Should().Be(command.ToString());
    }

    // FR-037.
    [Fact]
    public async Task AServerThatStops_EndsItsLinksWith1012() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (_, bearer) = await host.PairAsync();
        using var socket = await host.ConnectAsync(bearer);

        host.BeginStop();
        (await socket.ReceiveAsync()).Should().BeNull();

        socket.CloseStatus.Should().Be((WebSocketCloseStatus)1012);
    }

    // FR-038.
    [Fact]
    public async Task WhileTheStoreOfItsTenantIsAway_ADeviceIsAskedToComeBack() {
        var store = new StoreThatIsAway();
        await using var host = await DeviceProtocolHost.StartAsync(services => {
            services.AddSingleton<IStoreLoop>(store);
            services.AddScoped<IDeviceOpenWorkStore>(provider => store.IsAway
                ? throw new InvalidOperationException("The tenant is suspended.")
                : provider.GetRequiredService<InMemoryDeviceOpenWorkStore>());
        });
        var (_, bearer) = await host.PairAsync("acme");
        store.IsAway = true;

        using (var response = await host.PostAsync(Hello, bearer)) {
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(30));
        }

        (await UpgradeAsync(host, bearer)).Should().Contain("503");
        store.IsAway = false;
        (await host.CallAsync(Hello, bearer))["result"].Should().NotBeNull();
    }

    [Fact]
    public void WithoutTheScheme_TheHostDoesNotStart() {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        var app = builder.Build();

        FluentActions.Invoking(() => app.MapElarionDeviceProtocol("/device")).Should().Throw<InvalidOperationException>()
            .WithMessage("*AddElarionDevices()*");
    }

    private static string ErrorOf(JsonNode answer) {
        return $"{answer["error"]!["code"]} {answer["error"]!["data"]!["code"]}";
    }

    private static async Task<string> UpgradeAsync(DeviceProtocolHost host, string? bearer,
        string? subprotocol = "elarion.device.v1") {
        var refused = await FluentActions.Awaiting(() => host.ConnectAsync(bearer, subprotocol)).Should()
            .ThrowAsync<InvalidOperationException>();
        return refused.Which.Message;
    }

    private sealed class StoreThatIsAway : IStoreLoop {
        public volatile bool IsAway;

        public IServiceScopeFactory OwnStore => throw new NotSupportedException();

        public IServiceScopeFactory Store(string key) => throw new NotSupportedException();

        public Task<IReadOnlyList<StoreRunResult>> ForEachStoreAsync(Func<IServiceScopeFactory, CancellationToken, Task> work,
            CancellationToken cancellationToken = default) {
            return Task.FromResult<IReadOnlyList<StoreRunResult>>([]);
        }
    }
}
