using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.AotHost.Accounts;
using Elarion.Devices.Client;

namespace Elarion.AotHost;

/// <summary>
/// A valve that holds a link to the host: it pairs, prints what it is set to, waters when it is told and prints why its link
/// ended for good. With a public key in <c>VALVE_KEY</c> it installs a release: it writes the image beside its memory and stops, and
/// is started again with the version in <c>VALVE_VERSION</c>.
/// </summary>
internal static class SimulatedValve {
    public static async Task<int> RunAsync(Uri address, string code, string memory) {
        using var restart = new CancellationTokenSource();
        var options = new DeviceClientOptions {
                Address = address, Memory = new DeviceClientFile(memory), SoftwareVersion = Environment.GetEnvironmentVariable("VALVE_VERSION") ?? "3.0.0",
                OnProblem = static problem => Console.WriteLine(problem.Message)
            }
            .WithStatus(ValveJson.Default.ValveStatus, static () => new ValveStatus(false, 0.9))
            .OnConfiguration(ValveJson.Default.ValveSettings, static (settings, _) => {
                Console.WriteLine($"waters {settings.WateringSeconds} seconds");
                return ValueTask.CompletedTask;
            })
            .OnCommand("water", ValveJson.Default.Water, ValveJson.Default.Watered,
                static (water, _) => ValueTask.FromResult(new Watered(water.Seconds / 10.0)))
            .OnCall("valve.level", ValveJson.Default.ReadLevel, ValveJson.Default.WaterLevel,
                static (read, _) => ValueTask.FromResult(new WaterLevel(12.5, read.Unit)));
        if (Environment.GetEnvironmentVariable("VALVE_KEY") is { } key)
            options.OnUpdate(new DeviceClientSoftware { Kind = "greenhouse.valve", Number = 30, PublicKeys = [key] }, async (update, ct) => {
                await File.WriteAllBytesAsync($"{memory}.image", update.Image, ct);
                Console.WriteLine($"installs {update.Version}");
                await restart.CancelAsync();
            });
        await using var client = new DeviceClient(options);
        if (!await client.IsPairedAsync() && await client.PairAsync(code) is { IsSuccess: false } refused) {
            Console.WriteLine(refused.Error.Message);
            return 1;
        }

        try {
            Console.WriteLine(await client.RunAsync(restart.Token));
        }
        catch (OperationCanceledException) when (restart.IsCancellationRequested) {
            // It restarts with the new software.
        }

        return 0;
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ValveStatus))]
[JsonSerializable(typeof(ValveSettings))]
[JsonSerializable(typeof(Water))]
[JsonSerializable(typeof(Watered))]
[JsonSerializable(typeof(ReadLevel))]
[JsonSerializable(typeof(WaterLevel))]
internal sealed partial class ValveJson : JsonSerializerContext;
