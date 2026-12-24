using EdgeTelemetry.Api.Modules.Telemetry.Events;
using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Registers a device at version 1; the insert returns the row as stored. It announces the registration with an
/// integration event, in the same transaction: the event is delivered only if the device row commits.
/// </summary>
/// <remarks>
/// The handler checks that the device is new and then inserts it. Two registrations of one device at the same time would
/// both pass the check, and the second insert would fail on the key. <c>[Exclusive]</c> makes registrations of the same
/// device run one after another, so the second sees the first's row and answers the conflict; registrations of other
/// devices do not wait.
/// </remarks>
[Operation("telemetry.register_device")]
[HttpEndpoint("devices")]
[Exclusive("telemetry.device", nameof(Command.DeviceId))]
public sealed class RegisterDevice(ISqlSession db, IIntegrationEventBus events)
    : IHandler<RegisterDevice.Command, Result<DeviceRow>> {
    public sealed record Command(string DeviceId, string Name, DeviceKind Kind = DeviceKind.Sensor) : ICommand;

    public async ValueTask<Result<DeviceRow>> HandleAsync(Command command, CancellationToken ct) {
        if (await db.FindAsync(DeviceRow.ByKey(command.DeviceId), ct) is not null)
            return AppError.Conflict($"Device '{command.DeviceId}' is already registered.");

        var device = await db.InsertAsync(new DeviceRow {
            DeviceId = command.DeviceId, Name = command.Name, Kind = command.Kind, Version = 1
        }, ct);
        await events.PublishAsync(new DeviceRegistered(device.DeviceId, device.Name), ct);
        return device;
    }
}
