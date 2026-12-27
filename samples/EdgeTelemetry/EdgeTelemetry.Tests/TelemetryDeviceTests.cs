using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using EdgeTelemetry.Api.Modules.Telemetry;
using EdgeTelemetry.Api.Modules.Telemetry.Handlers;
using Elarion.Devices.Client;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeTelemetry.Tests;

/// <summary>
/// A device from its registration to its next firmware, played by the .NET client over the protocol that
/// firmware speaks as well.
/// </summary>
[Trait("Category", "Integration")]
[Collection(nameof(TelemetryCollection))]
public sealed class TelemetryDeviceTests(TelemetryHost host) {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> StartAsync() {
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await host.ResetAsync(Ct);
        return host.CreateOperatorClient();
    }

    [Fact]
    public async Task ADevice_PairsSendsReadingsTakesItsIntervalBlinksAndAnswers_OverOneLink() {
        using var client = await StartAsync();
        var registered = await host.RegisterAsync(client,
            new RegisterDevice.Command { Name = "Roof", Place = "North", IntervalSeconds = 60 }, Ct);
        var intervals = new ConcurrentQueue<int>();
        var blinks = new ConcurrentQueue<int>();
        await using var device = new DeviceClient(host.CreateDeviceOptions()
            .OnConfiguration(TelemetryHost.Json<SensorSettings>(), (settings, _) => {
                intervals.Enqueue(settings.IntervalSeconds);
                return ValueTask.CompletedTask;
            })
            .OnCommand("identify", TelemetryHost.Json<Identify>(), (identify, _) => {
                blinks.Enqueue(identify.Seconds);
                return ValueTask.CompletedTask;
            })
            .OnCall("sensor.read", TelemetryHost.Json<ReadSensor>(), TelemetryHost.Json<SensorStatus>(),
                static (_, _) => ValueTask.FromResult(new SensorStatus(-48, 1024))));
        (await device.PairAsync(registered.Code, cancellationToken: Ct)).Value.Should().Be(registered.DeviceId);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = device.RunAsync(stop.Token);
        await Eventually(() => Task.FromResult(device.IsLinked && intervals.Contains(60)));

        var sent = await device.CallAsync("telemetry.ingest",
            new IngestReadings.Command([new ReadingInput { Metric = "signal", Value = -61 }]),
            TelemetryHost.Json<IngestReadings.Command>(), TelemetryHost.Json<IngestResult>(), Ct);
        sent.Value.Written.Should().Be(1);
        await Eventually(async () => {
            var overview = await client.GetFromJsonAsync($"/devices/{registered.DeviceId}/overview",
                TelemetryHost.Json<GetDeviceOverview.Response>(), Ct);
            return overview is { Name: "Roof", Readings: 1, Presence: Elarion.Devices.DevicePresence.Online, Status.Signal: -61 };
        });

        using var changed = await client.PostAsJsonAsync("/devices/change",
            new ChangeInstallation.Command {
                DeviceId = registered.DeviceId, Place = "North", Mount = Mount.Indoor, IntervalSeconds = 5, Version = 1
            }, TelemetryHost.Json<ChangeInstallation.Command>(), Ct);
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        await Eventually(() => Task.FromResult(intervals.Contains(5)));

        using var identify = await client.PostAsJsonAsync("/devices/identify",
            new IdentifyDevice.Command(registered.DeviceId, 3), TelemetryHost.Json<IdentifyDevice.Command>(), Ct);
        identify.StatusCode.Should().Be(HttpStatusCode.OK);
        await Eventually(() => Task.FromResult(blinks.Contains(3)));

        var now = $"/devices/{registered.DeviceId}/now";
        (await client.GetFromJsonAsync(now, TelemetryHost.Json<SensorStatus>(), Ct)).Should().Be(new SensorStatus(-48, 1024));

        await stop.CancelAsync();
        try {
            await running;
        }
        catch (OperationCanceledException) {
        }

        await Eventually(async () => {
            using var away = await client.GetAsync(now, Ct);
            return away.StatusCode == HttpStatusCode.Conflict
                   && (await away.Content.ReadAsStringAsync(Ct)).Contains("client.not_connected", StringComparison.Ordinal);
        });
    }

    // How long a device may be silent is Elarion's to watch; the sample says how long.
    [Fact]
    public async Task TheKind_IsOfflineAfterAQuarterOfAnHour_AndKnowsIdentify() {
        using var client = await StartAsync();

        var kinds = await JsonOf(await RpcAsync(client, "devices.kinds", new JsonObject()));

        var kind = kinds["kinds"]!.AsArray().Should().ContainSingle().Subject!;
        kind["name"]!.GetValue<string>().Should().Be(EdgeSensor.Name);
        kind["offlineAfter"]!.GetValue<string>().Should().Be("00:15:00");
        kind["isConfigured"]!.GetValue<bool>().Should().BeTrue();
        kind["commands"]!.AsArray().Select(name => name!.GetValue<string>()).Should().Equal("identify");
    }

    // The device is created first, and the row of the application fails after it: neither may stay.
    [Fact]
    public async Task ARegistrationThatFailsHalfway_LeavesNoDevice() {
        using var client = await StartAsync();
        await InsertInstallationAsync("edge-orphan");

        using var response = await client.PostAsJsonAsync("/devices",
            new RegisterDevice.Command { DeviceId = "edge-orphan", Name = "Second", Place = "Roof" },
            TelemetryHost.Json<RegisterDevice.Command>(), Ct);

        response.IsSuccessStatusCode.Should().BeFalse();
        using var device = await RpcAsync(client, "devices.get", new JsonObject { ["id"] = "edge-orphan" });
        device.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // The row of the application is written first, and telling the device fails after it: the row keeps what it had.
    [Fact]
    public async Task AnIntervalThatNoDeviceCanBeTold_IsNotStored() {
        using var client = await StartAsync();
        var before = await InsertInstallationAsync("edge-orphan");

        using var response = await client.PostAsJsonAsync("/devices/change",
            new ChangeInstallation.Command {
                DeviceId = before.DeviceId, Place = "Roof", Mount = Mount.Outdoor, IntervalSeconds = 5, Version = 1
            }, TelemetryHost.Json<ChangeInstallation.Command>(), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetFromJsonAsync("/devices/edge-orphan", TelemetryHost.Json<InstallationRow>(), Ct)).Should().Be(before);
    }

    // An installation whose device does not exist, which no operation leaves behind.
    private async Task<InstallationRow> InsertInstallationAsync(string deviceId) {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>().InsertAsync(new InstallationRow {
            DeviceId = deviceId, Place = "Cellar", Mount = Mount.Indoor, IntervalSeconds = 60, Version = 1
        }, Ct);
    }

    [Fact]
    public async Task ADevice_MaySendReadingsAndNothingElse() {
        using var client = await StartAsync();
        using var device = await host.CreateDeviceClientAsync(client, "edge-1", Ct);

        (await device.GetAsync("/devices", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        foreach (var operation in new[] {
                     "devices.list", "deviceUpdates.releases.list", "telemetry.register_device", "telemetry.latest"
                 })
            (await RpcAsync(device, operation, new JsonObject())).StatusCode
                .Should().Be(HttpStatusCode.Forbidden, operation);
    }

    // Readings belong to who sends them, so somebody who is no device has none to send.
    [Fact]
    public async Task AnOperator_SendsNoReadings() {
        using var client = await StartAsync();

        using var response = await client.PostAsJsonAsync("/readings",
            new ReadingInput[] { new() { Metric = "signal", Value = 1 } }, TelemetryHost.Json<ReadingInput[]>(), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ADevice_InstallsWhatTheBuildSigned() {
        using var client = await StartAsync();
        var image = RandomNumberGenerator.GetBytes(150_000);
        var release = await JsonOf(await AddReleaseAsync(client, host.BuildKey, image));
        var registered = await host.RegisterAsync(client, new RegisterDevice.Command { Name = "Roof", Place = "North" }, Ct);
        var memory = new DeviceMemory();
        var installed = new TaskCompletionSource<DeviceClientUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var before = new DeviceClient(host.CreateDeviceOptions(memory)
                         .OnUpdate(new DeviceClientSoftware {
                             Kind = EdgeSensor.Name, Number = 1, PublicKeys = [host.BuildKey.ExportSubjectPublicKeyInfoPem()]
                         }, (update, _) => {
                             installed.TrySetResult(update);
                             return ValueTask.CompletedTask;
                         }))) {
            (await before.PairAsync(registered.Code, cancellationToken: Ct)).IsSuccess.Should().BeTrue();
            using var rollout = await RpcAsync(client, "deviceUpdates.rollouts.start",
                new JsonObject { ["releaseId"] = release["id"]!.GetValue<string>() });
            rollout.StatusCode.Should().Be(HttpStatusCode.OK);

            await Eventually(async () => {
                (await before.PollAsync(Ct)).IsSuccess.Should().BeTrue();
                return installed.Task.IsCompleted;
            });
        }

        var update = await installed.Task;
        (update.Version, update.Image.Span.SequenceEqual(image)).Should().Be(("1.1.0", true));
        // It restarted with what it installed, and says so.
        await using var after = new DeviceClient(host.CreateDeviceOptions(memory, "1.1.0"));
        (await after.PollAsync(Ct)).IsSuccess.Should().BeTrue();
        await Eventually(async () => {
            var rollouts = await JsonOf(await RpcAsync(client, "deviceUpdates.rollouts.list", new JsonObject()));
            return rollouts["items"]![0]!["progress"]!["updated"]!.GetValue<int>() == 1;
        });
    }

    [Fact]
    public async Task ARelease_AnotherBuildSigned_IsRefused() {
        using var client = await StartAsync();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        using var refused = await AddReleaseAsync(client, other, [1, 2, 3]);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // What a build does: describe the image, sign the description, hand both over with the image.
    private static Task<HttpResponseMessage> AddReleaseAsync(HttpClient client, ECDsa key, byte[] image) {
        var manifest = new JsonObject {
            ["format"] = "elarion.device.release.v1", ["kind"] = EdgeSensor.Name, ["version"] = "1.1.0", ["number"] = 2,
            ["size"] = image.Length, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(image))
        }.ToJsonString();
        return RpcAsync(client, "deviceUpdates.releases.add", new JsonObject {
            ["manifest"] = manifest,
            ["signature"] = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(manifest), HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence)),
            ["image"] = new JsonObject {
                ["data"] = Convert.ToBase64String(image), ["contentType"] = "application/octet-stream"
            }
        });
    }

    private static Task<HttpResponseMessage> RpcAsync(HttpClient client, string operation, JsonObject request) {
        return client.PostAsync("/rpc/" + operation,
            new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"), Ct);
    }

    private static async Task<JsonNode> JsonOf(HttpResponseMessage response) {
        using (response) {
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, text);
            return JsonNode.Parse(text)!;
        }
    }

    private static async Task Eventually(Func<Task<bool>> condition) {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition()) {
            DateTime.UtcNow.Should().BeBefore(deadline, "it happens within seconds");
            await Task.Delay(100, Ct);
        }
    }
}
