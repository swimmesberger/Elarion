using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.AotHost.Accounts;
using Elarion.Devices.Client;

namespace Elarion.AotHost;

/// <summary>
/// A valve that holds a link to the host: it pairs, prints what it is set to, waters when it is told and prints why its link
/// ended for good.
/// </summary>
internal static class SimulatedValve {
    public static async Task<int> RunAsync(Uri address, string code, string memory) {
        await using var client = new DeviceClient(new DeviceClientOptions {
                Address = address, Memory = new DeviceClientFile(memory), SoftwareVersion = "3.0.0",
                OnProblem = static problem => Console.WriteLine(problem.Message)
            }
            .WithStatus(ValveJson.Default.ValveStatus, static () => new ValveStatus(false, 0.9))
            .OnConfiguration(ValveJson.Default.ValveSettings, static (settings, _) => {
                Console.WriteLine($"waters {settings.WateringSeconds} seconds");
                return ValueTask.CompletedTask;
            })
            .OnCommand("water", ValveJson.Default.Water, ValveJson.Default.Watered,
                static (water, _) => ValueTask.FromResult(new Watered(water.Seconds / 10.0))));
        var paired = await client.PairAsync(code);
        if (!paired.IsSuccess) {
            Console.WriteLine(paired.Error.Message);
            return 1;
        }

        Console.WriteLine(await client.RunAsync(CancellationToken.None));
        return 0;
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ValveStatus))]
[JsonSerializable(typeof(ValveSettings))]
[JsonSerializable(typeof(Water))]
[JsonSerializable(typeof(Watered))]
internal sealed partial class ValveJson : JsonSerializerContext;
