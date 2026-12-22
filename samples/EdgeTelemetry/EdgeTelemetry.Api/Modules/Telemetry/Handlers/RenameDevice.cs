using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Renames a device: an edit a person made on a screen that showed the device at <see cref="Command.Version"/>. The
/// find compares that version, and the update compares the version it read, so a rename from a stale screen, or one
/// that races another, answers <c>409</c> with the code <c>concurrency.conflict</c>.
/// </summary>
[Operation("telemetry.rename_device")]
[HttpEndpoint("devices/rename")]
public sealed class RenameDevice(ISqlSession db) : IHandler<RenameDevice.Command, Result<DeviceRow>> {
    public sealed record Command(string DeviceId, string Name, int Version) : ICommand;

    public async ValueTask<Result<DeviceRow>> HandleAsync(Command command, CancellationToken ct) {
        var device = await db.FindAsync(DeviceRow.ByKey(command.DeviceId), command.Version, ct);
        if (!device.IsSuccess) return device;

        return await db.UpdateAsync(device.Value with { Name = command.Name }, ct);
    }
}
