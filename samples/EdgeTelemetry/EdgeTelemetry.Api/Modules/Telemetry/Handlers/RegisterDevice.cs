using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>Registers a device at version 1; the insert returns the row as stored.</summary>
[Handler("telemetry.register_device")]
[HttpEndpoint("devices")]
public sealed class RegisterDevice(ISqlSession db) : IHandler<RegisterDevice.Command, Result<DeviceRow>> {
    public sealed record Command(string DeviceId, string Name) : ICommand;

    public async ValueTask<Result<DeviceRow>> HandleAsync(Command command, CancellationToken ct) {
        if (await db.FindAsync(DeviceRow.ByKey(command.DeviceId), ct) is not null)
            return AppError.Conflict($"Device '{command.DeviceId}' is already registered.");

        return await db.InsertAsync(new DeviceRow { DeviceId = command.DeviceId, Name = command.Name, Version = 1 }, ct);
    }
}
