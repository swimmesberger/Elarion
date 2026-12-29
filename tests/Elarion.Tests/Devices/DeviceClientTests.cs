using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Devices;
using Elarion.Devices.Client;
using Elarion.Tests.Connections.Calls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Elarion.Tests.Devices.DeviceOpenWorkContractTests;

namespace Elarion.Tests.Devices;

/// <summary>The .NET client against the device protocol of a host (spec 0121, FR-043 to FR-046).</summary>
public sealed partial class DeviceClientTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADevice_Pairs_HoldsALink_AppliesItsConfiguration_AndRunsItsCommands() {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var created = await caller.CreateAsync(DeviceKindsUnderTest.Configured);
        var valve = new Valve();
        await using var client = new DeviceClient(valve.On(host));

        (await client.IsPairedAsync(Ct)).Should().BeFalse();
        (await client.PairAsync("0000-0000", cancellationToken: Ct)).Error.Code.Should().Be(DeviceErrorCodes.CodeInvalid);
        (await client.PairAsync((await caller.IssueAsync(created.Id)).Code, cancellationToken: Ct)).Value.Should().Be(created.Id);
        await using var run = Running.Start(client);

        await Eventually(async () => (await caller.Configurations.FindAsync(created.Id, Ct))!.Applied == 1);
        valve.Settings.Should().Equal("on");
        var opened = await caller.SendAsync(created.Id, new OpenValve { Percent = 40 });
        var stuck = await caller.SendAsync(created.Id, new OpenValve { Percent = 100 });
        await Eventually(async () => await caller.StateAsync(stuck) == ClientCommandState.Failed);
        (await caller.Commands.GetResultAsync<ValveOpened>(opened, Ct)).Value.Percent.Should().Be(39);
        (await caller.Commands.FindAsync(stuck, Ct))!.Error.Should().Be("stuck");
        caller.Contents.Set(created.Id, "broken");
        await caller.Configurations.ChangedAsync(created.Id, Ct);
        await Eventually(async () => (await caller.Configurations.FindAsync(created.Id, Ct))!.Error == "no such pin");

        client.IsLinked.Should().BeTrue();
        (await client.CallAsync("greenhouse.whoami", new Blink(), DeviceTestJsonContext.Default.Blink,
            DeviceTestJsonContext.Default.ValveOpened, Ct)).Value.Percent.Should().Be(created.Id.Length);
        (await client.CallAsync("greenhouse.forPeople", new Blink(), DeviceTestJsonContext.Default.Blink,
            DeviceTestJsonContext.Default.ValveOpened, Ct)).Error.Kind.Should().Be(ErrorKind.NotFound);
        (await client.ReportAsync(new DeviceClientReport {
            Entries = [new DeviceClientEntry { Kind = "valve.cleaned", Message = "by hand", Key = "1" }]
        }, Ct)).IsSuccess.Should().BeTrue();
        (await caller.Devices.ListHistoryAsync(created.Id, cancellationToken: Ct)).Items.Should()
            .Contain(static entry => entry.Kind == "valve.cleaned" && entry.Message == "by hand");
        var device = (await caller.Devices.FindAsync(created.Id, Ct))!;
        device.SoftwareVersion.Should().Be("1.4.2");
    }

    [Fact]
    public async Task ADeviceThatSleeps_DoesAllThatIsOpen_InOnePoll() {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var valve = new Valve();
        await using var client = new DeviceClient(valve.On(host));
        var id = await PairAsync(caller, client);
        Guid[] commands = [await caller.SendAsync(id, new OpenValve { Percent = 1 }), await caller.SendAsync(id, new OpenValve { Percent = 100 })];

        (await client.PollAsync(Ct)).IsSuccess.Should().BeTrue();

        (await caller.Configurations.FindAsync(id, Ct))!.Applied.Should().Be(1);
        (await caller.StateAsync(commands[0])).Should().Be(ClientCommandState.Succeeded);
        (await caller.StateAsync(commands[1])).Should().Be(ClientCommandState.Failed);
        valve.Opened.Should().Equal(1, 100);
        client.ReportInterval.Should().Be(TimeSpan.FromMinutes(5));
        await client.PollAsync(Ct);
        valve.Settings.Should().Equal("on");
    }

    // FR-045: whether the outcome is known decides, not whether the command came before.
    [Theory]
    [InlineData(true, ClientCommandState.Succeeded)]
    [InlineData(null, ClientCommandState.Failed)]
    public async Task ACommandThatWasRunBefore_IsAnsweredFromMemory(bool? succeeded, ClientCommandState state) {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var valve = new Valve();
        string id;
        await using (var before = new DeviceClient(valve.On(host))) id = await PairAsync(caller, before);
        var command = await caller.SendAsync(id, new OpenValve { Percent = 5 });
        valve.Memory.State = valve.Memory.State with {
            LastCommand = new DeviceClientCommand {
                Id = command.ToString(), Succeeded = succeeded,
                Result = succeeded == true ? JsonElement.Parse("""{"percent":4}""") : null
            }
        };

        await using var restarted = new DeviceClient(valve.On(host));
        await restarted.PollAsync(Ct);

        valve.Opened.Should().BeEmpty();
        (await caller.StateAsync(command)).Should().Be(state);
        if (succeeded == true)
            (await caller.Commands.GetResultAsync<ValveOpened>(command, Ct)).Value.Percent.Should().Be(4);
    }

    [Fact]
    public async Task ACommandThatTakesLong_IsReportedAsRunning_AndStoppedAtItsLimit() {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var time = new FakeTimeProvider();
        var valve = new Valve { Open = static (_, ct) => new ValueTask<ValveOpened>(Task.Run(async () => {
            await Task.Delay(Timeout.Infinite, ct);
            return new ValveOpened { Percent = 0 };
        }, ct)) };
        await using var client = new DeviceClient(valve.On(host, time));
        var id = await PairAsync(caller, client);
        var command = await caller.SendAsync(id, new OpenValve());

        var poll = client.PollAsync(Ct);
        await Eventually(async () => {
            time.Advance(TimeSpan.FromMilliseconds(100));
            return await caller.StateAsync(command) == ClientCommandState.Running;
        });
        poll.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromMinutes(10));
        await poll;

        (await caller.Commands.FindAsync(command, Ct))!.Error.Should().Be("It took longer than 600 seconds.");
    }

    // FR-044.
    [Fact]
    public async Task ALostLink_IsOpenedAgain_AndAReplacedOneIsNot() {
        await using var host = await DeviceProtocolHost.StartAsync(configure: static options =>
            options.ReconnectSpread = TimeSpan.FromSeconds(1));
        await using var caller = new DeviceCaller(host.Services);
        var valve = new Valve();
        await using var client = new DeviceClient(valve.On(host));
        var id = await PairAsync(caller, client);
        await using var run = Running.Start(client);
        await Eventually(() => client.IsLinked);

        valve.Sockets.Single().Abort();
        await Eventually(() => valve.Sockets.Count == 2 && client.IsLinked);
        var command = await caller.SendAsync(id, new OpenValve { Percent = 3 });
        await Eventually(async () => await caller.StateAsync(command) == ClientCommandState.Succeeded);

        await using var twin = new DeviceClient(valve.On(host));
        await using var other = Running.Start(twin);
        (await run.End.WaitAsync(TimeSpan.FromSeconds(20), Ct)).Should().Be(DeviceClientEnd.Replaced);
        await Eventually(() => twin.IsLinked);
        await caller.Devices.BlockAsync(id, Ct);
        valve.Sockets.Last().Abort(); // the in-memory store ends no link; the Native AOT host blocks a linked device
        (await other.End.WaitAsync(TimeSpan.FromSeconds(20), Ct)).Should().Be(DeviceClientEnd.Blocked);
    }

    // The network that says nothing any more: no close and no reset, only pings without an answer.
    [Fact]
    public async Task ALinkThatDiesSilently_IsOpenedAgain() {
        await using var host = await DeviceProtocolHost.StartAsync(overTheNetwork: true, configure: static options =>
            options.ReconnectSpread = TimeSpan.FromSeconds(1));
        await using var caller = new DeviceCaller(host.Services);
        await using var network = new SilentNetwork(host.Address);
        var valve = new Valve();
        await using var client = new DeviceClient(valve.On(network.Address, async (address, authorization, ct) => {
            var socket = new ClientWebSocket();
            socket.Options.AddSubProtocol("elarion.device.v1");
            socket.Options.SetRequestHeader("Authorization", authorization);
            socket.Options.KeepAliveInterval = TimeSpan.FromMilliseconds(100);
            socket.Options.KeepAliveTimeout = TimeSpan.FromMilliseconds(300);
            await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws" }.Uri, ct);
            valve.Sockets.Enqueue(socket);
            return socket;
        }));
        var id = await PairAsync(caller, client);
        await using var run = Running.Start(client);
        await Eventually(() => client.IsLinked);

        network.GoSilent();
        await Eventually(() => valve.Sockets.Count >= 2 && client.IsLinked);

        run.End.IsCompleted.Should().BeFalse();
        var command = await caller.SendAsync(id, new OpenValve { Percent = 3 });
        await Eventually(async () => await caller.StateAsync(command) == ClientCommandState.Succeeded);
    }

    [Fact]
    public void TheWait_GrowsAfterEachFailure_AndIsNeverTheSameForAFleet() {
        var spread = TimeSpan.FromSeconds(30);
        var first = Enumerable.Range(0, 200).Select(_ => DeviceClient.DelayOf(0, spread, null)).ToArray();
        first.Should().OnlyContain(delay => delay >= TimeSpan.Zero && delay <= spread);
        first.Distinct().Count().Should().BeGreaterThan(100);
        foreach (var (failures, longest) in new[] { (1, 5), (2, 10), (3, 20), (6, 160), (7, 300), (1000, 300) })
            Enumerable.Range(0, 50).Select(_ => DeviceClient.DelayOf(failures, spread, null)).Should().OnlyContain(delay =>
                delay >= TimeSpan.FromSeconds(longest / 2.0) && delay <= TimeSpan.FromSeconds(longest));
        DeviceClient.DelayOf(1, spread, TimeSpan.FromSeconds(60)).Should().BeGreaterThan(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task WhenTheAnswerOfAPairingIsLost_TheSameCodeWorksAgain() {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var created = await caller.CreateAsync(DeviceKindsUnderTest.Configured);
        var code = (await caller.IssueAsync(created.Id)).Code;
        var valve = new Valve();
        var http = new LosesAnswers(host.Server.CreateHandler()) { Lose = 1 };
        await using var client = new DeviceClient(valve.On(host, http: http));

        await FluentActions.Awaiting(() => client.PairAsync(code, cancellationToken: Ct)).Should().ThrowAsync<DeviceClientException>();
        await using var restarted = new DeviceClient(valve.On(host, http: http));

        (await restarted.PairAsync(code, cancellationToken: Ct)).Value.Should().Be(created.Id);
        (await restarted.PollAsync(Ct)).IsSuccess.Should().BeTrue();
    }

    // The request that names the new token can be lost as well as its answer.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenTheReplacementOfTheTokenIsLost_TheDeviceStillSignsIn(bool requestArrives) {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var valve = new Valve();
        var http = new LosesAnswers(host.Server.CreateHandler());
        await using var client = new DeviceClient(valve.On(host, http: http));
        await PairAsync(caller, client);
        var paired = valve.Memory.State.Token;

        (http.Lose, http.LoseRequests) = (1, !requestArrives);
        await FluentActions.Awaiting(() => client.ReplaceTokenAsync(Ct)).Should().ThrowAsync<DeviceClientException>();
        valve.Memory.State.PreviousToken.Should().Be(paired);
        (await client.PollAsync(Ct)).IsSuccess.Should().BeTrue();

        valve.Memory.State.PreviousToken.Should().BeNull();
        (valve.Memory.State.Token == paired).Should().Be(!requestArrives);
        (await client.ReplaceTokenAsync(Ct)).IsSuccess.Should().BeTrue();
        (await client.PollAsync(Ct)).IsSuccess.Should().BeTrue();
        valve.Memory.State.Token.Should().NotBe(paired);
    }

    // As often as it takes, and without anything in between that would find out which token is good.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacingTheTokenAgain_AfterItWasLost_LocksNobodyOut(bool requestArrives) {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var valve = new Valve();
        var http = new LosesAnswers(host.Server.CreateHandler());
        await using var client = new DeviceClient(valve.On(host, http: http));
        await PairAsync(caller, client);
        var paired = valve.Memory.State.Token;

        for (var attempt = 0; attempt < 3; attempt++) {
            (http.Lose, http.LoseRequests) = (1, !requestArrives);
            await FluentActions.Awaiting(() => client.ReplaceTokenAsync(Ct)).Should().ThrowAsync<DeviceClientException>();
            valve.Memory.State.PreviousToken.Should().Be(paired, "it is the only one the server surely knows");
        }

        (await client.ReplaceTokenAsync(Ct)).IsSuccess.Should().BeTrue();
        (await client.PollAsync(Ct)).IsSuccess.Should().BeTrue();
        valve.Memory.State.Token.Should().NotBe(paired);
        valve.Memory.State.PreviousToken.Should().BeNull();
    }

    // The new token signed in, and the device lost its power before it noted that.
    [Fact]
    public async Task ReplacingTheTokenAgain_AfterTheNewOneSignedIn_RenewsThatOne() {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var valve = new Valve();
        await using (var client = new DeviceClient(valve.On(host))) {
            await PairAsync(caller, client);
            await client.ReplaceTokenAsync(Ct);
            var replaced = valve.Memory.State;
            await client.PollAsync(Ct);
            valve.Memory.State = replaced;
        }

        await using var restarted = new DeviceClient(valve.On(host));
        (await restarted.ReplaceTokenAsync(Ct)).IsSuccess.Should().BeTrue();
        (await restarted.PollAsync(Ct)).IsSuccess.Should().BeTrue();
    }

    // The database of the server is away for a moment, and the link holds.
    [Fact]
    public async Task WhatTheServerCouldNotStore_IsSaidAgainOnTheSameLink() {
        var isAway = false;
        var problems = 0;
        var time = new FakeTimeProvider();
        var valve = new Valve {
            Problem = _ => Interlocked.Increment(ref problems), Applying = text => isAway = text == "two",
            Open = (command, _) => {
                isAway = true;
                return ValueTask.FromResult(new ValveOpened { Percent = command.Percent });
            }
        };
        await using var host = await DeviceProtocolHost.StartAsync(services =>
            services.AddScoped<IDeviceOpenWorkStore>(provider => Volatile.Read(ref isAway)
                ? throw new TimeoutException("The database does not answer.")
                : provider.GetRequiredService<InMemoryDeviceOpenWorkStore>()));
        await using var caller = new DeviceCaller(host.Services);
        await using var client = new DeviceClient(valve.On(host, time));
        var id = await PairAsync(caller, client);
        await using var run = Running.Start(client);
        await Eventually(async () => (await caller.Configurations.FindAsync(id, Ct))!.Applied == 1);

        caller.Contents.Set(id, "two");
        await caller.Configurations.ChangedAsync(id, Ct);
        await ReturnsAfterTwoProblemsAsync();
        await Eventually(async () => (await caller.Configurations.FindAsync(id, Ct))!.Applied == 2);
        var command = await caller.SendAsync(id, new OpenValve { Percent = 3 });
        await ReturnsAfterTwoProblemsAsync();
        await Eventually(async () => await caller.StateAsync(command) == ClientCommandState.Succeeded);

        valve.Sockets.Should().ContainSingle();

        async Task ReturnsAfterTwoProblemsAsync() {
            var before = Volatile.Read(ref problems);
            await Eventually(() => {
                time.Advance(TimeSpan.FromSeconds(1));
                return Volatile.Read(ref problems) >= before + 2;
            });
            Volatile.Write(ref isAway, false);
            for (var second = 0; second < 25; second++) {
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(5, Ct);
            }
        }
    }

    // Larger than a message may be: it cannot even be sent.
    [Fact]
    public async Task AResultThatIsTooLargeToSend_EndsTheCommand() {
        await using var host = await DeviceProtocolHost.StartAsync(configure: static options => options.MaxMessageBytes = 2000);
        await using var caller = new DeviceCaller(host.Services);
        var valve = new Valve { Open = static (_, _) => ValueTask.FromResult(new ValveOpened { Percent = 1, Log = new string('x', 3000) }) };
        await using var client = new DeviceClient(valve.On(host));
        var id = await PairAsync(caller, client);
        await using var run = Running.Start(client);

        var command = await caller.SendAsync(id, new OpenValve());

        await Eventually(async () => await caller.StateAsync(command) == ClientCommandState.Failed);
        (await caller.Commands.FindAsync(command, Ct))!.Error.Should().Contain("The server refused the result");
    }

    // The client's own sockets and requests, over a real server.
    [Fact]
    public async Task WithoutATestServer_ItWorksOverTheNetwork() {
        await using var host = await DeviceProtocolHost.StartAsync(overTheNetwork: true);
        await using var caller = new DeviceCaller(host.Services);
        var valve = new Valve();
        await using var client = new DeviceClient(valve.On(new Uri(host.Address, "/device")));
        var id = await PairAsync(caller, client);
        await using var run = Running.Start(client);
        await Eventually(async () => (await caller.Configurations.FindAsync(id, Ct))!.Applied == 1);
        var command = await caller.SendAsync(id, new OpenValve { Percent = 3 });
        await Eventually(async () => await caller.StateAsync(command) == ClientCommandState.Succeeded);
        await run.DisposeAsync();

        await caller.Devices.BlockAsync(id, Ct);
        (await client.RunAsync(Ct)).Should().Be(DeviceClientEnd.Blocked);
        (await FluentActions.Awaiting(() => client.PollAsync(Ct)).Should().ThrowAsync<DeviceClientException>()).Which.Status.Should().Be(403);
        valve.Memory.State = valve.Memory.State with { Token = DeviceToken.Create() };
        await using var stranger = new DeviceClient(valve.On(new Uri(host.Address, "/device")));
        (await stranger.RunAsync(Ct)).Should().Be(DeviceClientEnd.Unknown);
    }

    // Spec 0133, FR-027.
    [Fact]
    public async Task ACall_IsAnswered_AlsoWhileACommandRuns_AndAPollIsNoConnection() {
        await using var host = await DeviceProtocolHost.StartAsync();
        await using var caller = new DeviceCaller(host.Services);
        var finish = new TaskCompletionSource();
        var valve = new Valve { Open = async (_, ct) => {
            await finish.Task.WaitAsync(ct);
            return new ValveOpened { Percent = 1 };
        } };
        await using var client = new DeviceClient(valve.On(host));
        var id = await PairAsync(caller, client);
        await client.PollAsync(Ct);
        (await CallAsync(new ReadValve(1))).Error.Code.Should().Be(ClientCallErrorCodes.NotConnected);

        await using var run = Running.Start(client);
        await Eventually(() => client.IsLinked);
        var command = await caller.SendAsync(id, new OpenValve());
        await Eventually(async () => await caller.StateAsync(command) == ClientCommandState.Running);

        (await CallAsync(new ReadValve(3))).Value.Percent.Should().Be(40);
        var broken = await CallAsync(new ReadValve(100));
        broken.Error.Code.Should().Be(ClientCallErrorCodes.CallFailed);
        broken.Error.Message.Should().Be("The sensor is broken.");
        (await CallAsync(new BlinkLamp())).Error.Code.Should().Be(ClientCallErrorCodes.CallUnsupported);
        finish.SetResult();
        await Eventually(async () => await caller.StateAsync(command) == ClientCommandState.Succeeded);

        async Task<Result<TResult>> CallAsync<TResult>(IClientCall<TResult> call) {
            return await caller.Services.GetRequiredService<IDeviceCalls>().CallAsync(id, call, cancellationToken: Ct);
        }
    }

    // FR-039: the client plays the device's side of the vectors it can say.
    [Fact]
    public async Task TheClient_SaysWhatTheVectorsSay() {
        var played = 0;
        foreach (var vector in DeviceVectors.Load()) {
            // It says neither.
            if (vector.Name.Contains("batch") || vector.Name.Contains("nobody waits")) continue;
            var server = new VectorServer(vector);
            var valve = new Valve();
            await using var client = new DeviceClient(valve.On(server));
            if (vector.IsAnonymous) {
                valve.Memory.State = new DeviceClientState { PairingToken = VectorServer.Token };
                (await client.PairAsync(server.TextOf("code")!, server.TextOf("hardwareId"), Ct)).IsSuccess
                    .Should().Be(!vector.Name.Contains("wrong"), vector.Name);
            }
            else {
                valve.Memory.State = new DeviceClientState {
                    DeviceId = VectorServer.Device, Token = DeviceToken.Create(),
                    ConfigurationVersion = server.First("devices.hello")?["configuration"]?["version"]?.GetValue<long>() ?? 0
                };
                await using var run = vector.OverALink ? Running.Start(client) : null;
                if (vector.OverALink) await Eventually(() => client.IsLinked);
                if (vector.Name.Contains("sleeps") || vector.Name.Contains("a release")) await client.PollAsync(Ct);
                if (vector.Name.Contains("replace the token")) await client.ReplaceTokenAsync(Ct);
                if (vector.Name.Contains("does not exist"))
                    (await client.CallAsync("greenhouse.unknown", new Blink(), DeviceTestJsonContext.Default.Blink,
                        DeviceTestJsonContext.Default.ValveOpened, Ct)).Error.Kind.Should().Be(ErrorKind.NotFound);
                if (server.First("devices.hello") is null)
                    foreach (var report in server.All("devices.report"))
                        await client.ReportAsync(new DeviceClientReport {
                            Status = report["status"] is { } status ? JsonElement.Parse(status.ToJsonString()) : null,
                            Entries = [
                                .. (report["entries"]?.AsArray() ?? []).Select(static entry => new DeviceClientEntry {
                                    Kind = entry!["kind"]!.GetValue<string>(), Message = entry["message"]!.GetValue<string>(),
                                    Data = JsonElement.Parse(entry["data"]!.ToJsonString()), Key = entry["key"]!.GetValue<string>(),
                                    At = DateTimeOffset.FromUnixTimeMilliseconds(entry["at"]!.GetValue<long>())
                                })
                            ]
                        }, Ct);
                await Eventually(() => server.IsDone || server.Problem is not null);
            }

            server.Problem.Should().BeNull(vector.Name);
            server.IsDone.Should().BeTrue(vector.Name);
            played++;
        }

        played.Should().BeGreaterThan(10);
    }

    [Fact]
    public async Task TheStateInAFile_SurvivesTheProcess() {
        var path = Path.Combine(Path.GetTempPath(), $"elarion-device-{Guid.CreateVersion7():N}.json");
        var state = new DeviceClientState {
            DeviceId = "north-3", Token = "t", ConfigurationVersion = 7, LastCommand = new DeviceClientCommand { Id = "c", Succeeded = false, Error = "stuck" }
        };
        try {
            (await new DeviceClientFile(path).LoadAsync(Ct)).Should().Be(new DeviceClientState());
            await new DeviceClientFile(path).SaveAsync(new DeviceClientState(), Ct);
            await new DeviceClientFile(path).SaveAsync(state, Ct);

            (await new DeviceClientFile(path).LoadAsync(Ct)).Should().Be(state);
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally {
            File.Delete(path);
        }
    }

    private static async Task<string> PairAsync(DeviceCaller caller, DeviceClient client) {
        var created = await caller.CreateAsync(DeviceKindsUnderTest.Configured);
        (await client.PairAsync((await caller.IssueAsync(created.Id)).Code, cancellationToken: Ct)).IsSuccess.Should().BeTrue();
        return created.Id;
    }

    /// <summary>What a device is made of: a valve that opens one percent less than told and is stuck at 100.</summary>
    private sealed partial class Valve {
        public StateInMemory Memory { get; } = new();

        public ConcurrentQueue<string> Settings { get; } = new();

        public ConcurrentQueue<int> Opened { get; } = new();

        public ConcurrentQueue<WebSocket> Sockets { get; } = new();

        public Func<OpenValve, CancellationToken, ValueTask<ValveOpened>>? Open { get; init; }

        public Func<ReadValve, CancellationToken, ValueTask<ValveReading>>? ReadNow { get; init; }

        public Action<Exception>? Problem { get; init; }

        public Action<string>? Applying { get; init; }

        public DeviceClientOptions On(DeviceProtocolHost host, TimeProvider? time = null, HttpMessageHandler? http = null) {
            return With(new DeviceClientOptions {
                Address = new Uri("http://localhost/device"), Memory = Memory, SoftwareVersion = "1.4.2",
                Http = new HttpMessageInvoker(http ?? host.Server.CreateHandler()), Time = time ?? TimeProvider.System,
                OnProblem = Problem,
                Connect = async (address, authorization, ct) => {
                    var sockets = host.Server.CreateWebSocketClient();
                    sockets.SubProtocols.Add("elarion.device.v1");
                    sockets.ConfigureRequest = request => request.Headers.Authorization = authorization;
                    try {
                        var socket = await sockets.ConnectAsync(address, ct);
                        Sockets.Enqueue(socket);
                        return socket;
                    }
                    catch (InvalidOperationException ex) {
                        throw new DeviceClientException(ex.Message, int.Parse(Status().Match(ex.Message).Value));
                    }
                }
            });
        }

        public DeviceClientOptions On(Uri address, Func<Uri, string, CancellationToken, ValueTask<WebSocket>>? connect = null) {
            return With(new DeviceClientOptions { Address = address, Memory = Memory, Connect = connect });
        }

        public DeviceClientOptions On(VectorServer server) {
            return With(new DeviceClientOptions {
                Address = new Uri("https://localhost/device"), Memory = Memory, SoftwareVersion = server.TextOf("softwareVersion"),
                HardwareModel = server.TextOf("hardwareModel"), RestartReason = server.TextOf("restartReason"),
                Http = new HttpMessageInvoker(server), Connect = (_, _, _) => ValueTask.FromResult(server.Open())
            }.WithStatus(DeviceTestJsonContext.Default.OtherState, static () => new OtherState { Level = 81 })
                .OnUpdate(new DeviceClientSoftware {
                    Kind = "greenhouse.valve", Number = 14, PublicKeys = [ReleaseVectors.Load().PublicKey]
                }, static (_, _) => ValueTask.CompletedTask));
        }

        private DeviceClientOptions With(DeviceClientOptions options) {
            return options.OnConfiguration(DeviceTestJsonContext.Default.ValveSettings, (settings, _) => {
                    Settings.Enqueue(settings.Text);
                    Applying?.Invoke(settings.Text);
                    return settings.Text switch {
                        "broken" => throw new InvalidOperationException("no such pin"),
                        "off" => throw new InvalidOperationException("pin 9 is in use"),
                        _ => ValueTask.CompletedTask
                    };
                })
                .OnCommand("blink", DeviceTestJsonContext.Default.Blink, static (_, _) => ValueTask.CompletedTask)
                .OnCommand("open", DeviceTestJsonContext.Default.OpenValve, DeviceTestJsonContext.Default.ValveOpened, Open ??
                    (async (command, _) => {
                        Opened.Enqueue(command.Percent);
                        // The vector of a command that takes a while.
                        if (command.Percent == 40 && options.Address.Scheme == "https") await Task.Delay(1500, CancellationToken.None);
                        return command.Percent == 100
                            ? throw new InvalidOperationException("stuck")
                            : new ValveOpened { Percent = command.Percent - 1 };
                    }))
                .OnCall("valve.read", DeviceTestJsonContext.Default.ReadValve, DeviceTestJsonContext.Default.ValveReading,
                    ReadNow ?? (static (call, _) => call.Samples == 100
                        ? throw new InvalidOperationException("The sensor is broken.")
                        : ValueTask.FromResult(new ValveReading(40))));
        }

        [GeneratedRegex(@"\d{3}")]
        private static partial Regex Status();
    }

    private sealed class StateInMemory : IDeviceClientMemory {
        public DeviceClientState State { get; set; } = new();

        public ValueTask<DeviceClientState> LoadAsync(CancellationToken cancellationToken) {
            return ValueTask.FromResult(State);
        }

        public ValueTask SaveAsync(DeviceClientState state, CancellationToken cancellationToken) {
            State = state;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A client that runs until the test is done with it.</summary>
    private sealed class Running : IAsyncDisposable {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        public required Task<DeviceClientEnd> End { get; init; }

        public static Running Start(DeviceClient client) {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            return new Running(stop) { End = client.RunAsync(stop.Token) };
        }

        private Running(CancellationTokenSource stop) {
            _stop = stop;
        }

        public async ValueTask DisposeAsync() {
            await _stop.CancelAsync();
            await ((Task)End).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// A way to the server that stops to forward what goes over the connections of that moment, and says nothing about it.
    /// </summary>
    private sealed class SilentNetwork : IAsyncDisposable {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private readonly Uri _server;
        private volatile int _silentUntil;
        private int _connections;

        public SilentNetwork(Uri server) {
            _server = server;
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public Uri Address => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/device");

        public void GoSilent() {
            _silentUntil = Volatile.Read(ref _connections);
        }

        private async Task AcceptAsync() {
            var forwarding = new List<Task>();
            try {
                while (true) forwarding.Add(ForwardAsync(await _listener.AcceptTcpClientAsync(_stop.Token), ++_connections));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) {
                await Task.WhenAll(forwarding);
            }
        }

        private async Task ForwardAsync(TcpClient device, int number) {
            using var both = device;
            using var server = new TcpClient();
            await server.ConnectAsync(_server.Host, _server.Port, _stop.Token);
            await Task.WhenAll(CopyAsync(device.GetStream(), server), CopyAsync(server.GetStream(), device));

            async Task CopyAsync(NetworkStream from, TcpClient to) {
                var buffer = new byte[4096];
                try {
                    while (await from.ReadAsync(buffer, _stop.Token) is var read and > 0)
                        if (number > _silentUntil) await to.GetStream().WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                    if (number > _silentUntil) to.Client.Shutdown(SocketShutdown.Send);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException) {
                    // One of the two is gone.
                }
            }
        }

        public async ValueTask DisposeAsync() {
            await _stop.CancelAsync();
            _listener.Dispose();
            await _accepting;
            _stop.Dispose();
        }
    }

    /// <summary>A network that loses the next answers, or the requests themselves.</summary>
    private sealed class LosesAnswers(HttpMessageHandler inner) : DelegatingHandler(inner) {
        public int Lose { get; set; }

        public bool LoseRequests { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            if (Lose == 0) return await base.SendAsync(request, cancellationToken);
            Lose--;
            if (!LoseRequests) (await base.SendAsync(request, cancellationToken)).Dispose();
            throw new HttpRequestException(HttpRequestError.ConnectionError, "lost", statusCode: (HttpStatusCode?)null);
        }
    }
}
