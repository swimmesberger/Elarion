using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Devices;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Makes a device blink. The answer is the id of the command and comes at once; <c>devices.commands.list</c> of the Devices
/// module says what became of it.
/// </summary>
[Operation("telemetry.identify_device")]
[HttpEndpoint("devices/identify")]
public sealed class IdentifyDevice(IDeviceCommands commands) : IHandler<IdentifyDevice.Command, Result<Guid>> {
    public sealed record Command(string DeviceId, [property: Range(1, 300)] int Seconds = 10) : ICommand;

    public ValueTask<Result<Guid>> HandleAsync(Command command, CancellationToken ct) {
        return commands.SendAsync(command.DeviceId, new Identify(command.Seconds), cancellationToken: ct);
    }
}
