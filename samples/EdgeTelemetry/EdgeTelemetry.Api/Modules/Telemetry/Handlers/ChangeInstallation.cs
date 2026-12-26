using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Devices;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Changes where a device hangs and how often it measures: an edit a person made on a screen that showed the installation at
/// <see cref="Command.Version"/>. The find compares that version, and the update compares the version it read, so an edit from
/// a stale screen, or one that races another, answers <c>409</c> with the code <c>concurrency.conflict</c>.
/// </summary>
/// <remarks>
/// A new interval is a new configuration of the device. <c>ChangedAsync</c> says so in the same unit of work: once it commits, a
/// connected device gets the content of <see cref="SensorSettingsSource"/> at once, any other when it returns.
/// </remarks>
[Operation("telemetry.change_installation")]
[HttpEndpoint("devices/change")]
public sealed class ChangeInstallation(ISqlSession db, IDeviceConfigurations configurations)
    : IHandler<ChangeInstallation.Command, Result<InstallationRow>> {
    public sealed record Command : ICommand {
        public required string DeviceId { get; init; }

        [Required, StringLength(200)] public required string Place { get; init; }

        public required Mount Mount { get; init; }

        [Range(1, 86400)] public required int IntervalSeconds { get; init; }

        public required int Version { get; init; }
    }

    public async ValueTask<Result<InstallationRow>> HandleAsync(Command command, CancellationToken ct) {
        var found = await db.FindAsync(InstallationRow.ByKey(command.DeviceId), command.Version, ct);
        if (!found.IsSuccess) return found;

        var before = found.Value;
        var saved = await db.UpdateAsync(before with {
            Place = command.Place, Mount = command.Mount, IntervalSeconds = command.IntervalSeconds
        }, ct);
        if (!saved.IsSuccess || before.IntervalSeconds == command.IntervalSeconds) return saved;

        var told = await configurations.ChangedAsync(command.DeviceId, ct);
        return told.IsSuccess ? saved : told.Error;
    }
}
