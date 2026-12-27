using System.ComponentModel.DataAnnotations;
using EdgeTelemetry.Api.Modules.Telemetry.Events;
using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Devices;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Registers a device and answers the code it pairs with. The device and its code are rows of Elarion.Devices, the
/// installation is this application's, and <see cref="DeviceRegistered"/> goes to the journal of the events: one unit of work, so they
/// commit together or not at all.
/// </summary>
[Operation("telemetry.register_device")]
[HttpEndpoint("devices")]
public sealed class RegisterDevice(IDevices devices, ISqlSession db, IIntegrationEventBus events)
    : IHandler<RegisterDevice.Command, Result<RegisterDevice.Response>> {
    public sealed record Command : ICommand {
        /// <summary>An id of your own, or none: then the device gets one.</summary>
        public string? DeviceId { get; init; }

        public required string Name { get; init; }

        [Required, StringLength(200)] public required string Place { get; init; }

        public Mount Mount { get; init; } = Mount.Indoor;

        [Range(1, 86400)] public int IntervalSeconds { get; init; } = 60;
    }

    /// <summary>The code is for a person to type into the device, once and within minutes.</summary>
    public sealed record Response(string DeviceId, string Code, DateTimeOffset ExpiresAt);

    public async ValueTask<Result<Response>> HandleAsync(Command command, CancellationToken ct) {
        var created = await devices.CreateAsync(
            new DeviceCreateOptions { Id = command.DeviceId, Kind = EdgeSensor.Name, Name = command.Name }, ct);
        if (!created.IsSuccess) return created.Error;

        var device = created.Value;
        await db.InsertAsync(new InstallationRow {
            DeviceId = device.Id, Place = command.Place, Mount = command.Mount, IntervalSeconds = command.IntervalSeconds,
            Version = 1
        }, ct);
        await events.PublishAsync(new DeviceRegistered(device.Id, command.Name), ct);

        var code = await devices.IssueCodeAsync(device.Id, cancellationToken: ct);
        return code.IsSuccess ? new Response(device.Id, code.Value.Code, code.Value.ExpiresAt) : code.Error;
    }
}
