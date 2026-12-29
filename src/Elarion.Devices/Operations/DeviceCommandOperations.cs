using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Connections;

namespace Elarion.Devices.Operations;

/// <summary>Lists the commands sent to one device.</summary>
public sealed record ListDeviceCommands : IQuery {
    /// <summary>The most commands one page can have; a larger <see cref="Limit"/> is clamped to it.</summary>
    public const int MaxLimit = 100;

    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }

    /// <summary>The <see cref="DeviceCommandPage.Next"/> of the page before; leave it out for the newest commands.</summary>
    [Description("The next of the page before, to read older commands.")]
    public long? Before { get; init; }

    /// <summary>How many commands a page has: 20 unless set, at most <see cref="MaxLimit"/>.</summary>
    [Description("How many commands a page has: 20 unless set, at most 100.")]
    public int Limit { get; init; } = 20;
}

/// <summary>Lists the commands of a device, the newest first (<see cref="IDeviceCommands.ListAsync"/>).</summary>
[Operation(DevicesModule.ListCommands, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.CommandsResource, "list")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Description("Lists the commands sent to one device, newest first, with their arguments and what became of each.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
internal sealed class ListDeviceCommandsHandler(IDevices devices, IDeviceCommands commands)
    : IHandler<ListDeviceCommands, Result<DeviceCommandPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceCommandPage>> HandleAsync(ListDeviceCommands query, CancellationToken ct) {
        if (await RequestedDevice.FindAsync(devices, query.Id, ct).ConfigureAwait(false) is not { } device)
            return DeviceErrors.NotFound;

        return await commands.ListAsync(device.Id, new ClientCommandQuery {
            Before = query.Before, Limit = Math.Clamp(query.Limit, 1, ListDeviceCommands.MaxLimit)
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>Cancels a command that was not sent to its device yet.</summary>
public sealed record CancelDeviceCommand : ICommand {
    /// <summary>The command's id.</summary>
    [Description("The id of the command, as devices.commands.list answers it.")]
    public required Guid CommandId { get; init; }
}

/// <summary>Cancels a waiting command (<see cref="IDeviceCommands.CancelAsync"/>).</summary>
[Operation(DevicesModule.CancelCommand, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.CommandsResource, "cancel")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Cancels a command that its device has not been sent yet. One that was sent cannot be cancelled.")]
[ProducesError(DeviceErrorCodes.CommandNotFound, ErrorKind.NotFound)]
[ProducesError(DeviceErrorCodes.CommandSent, ErrorKind.Conflict)]
internal sealed class CancelDeviceCommandHandler(IDeviceCommands commands, IAuditScope audit)
    : IHandler<CancelDeviceCommand, Result<SentDeviceCommand>> {
    /// <inheritdoc />
    public async ValueTask<Result<SentDeviceCommand>> HandleAsync(CancelDeviceCommand command, CancellationToken ct) {
        var id = command.CommandId.ToString();
        audit.SetResourceId(id);
        var cancelled = await commands.CancelAsync(command.CommandId, ct).ConfigureAwait(false);
        // The device as the parent, so that the entry is among those of the device too.
        if (cancelled.IsSuccess) {
            audit.SetResource(DevicesModule.CommandsResource, id, DevicesModule.Resource, cancelled.Value.DeviceId);
        }

        return cancelled;
    }
}
