using System.ComponentModel;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;

namespace Elarion.Devices.Operations;

/// <summary>Lists the devices that match, in the order of their ids, a page at a time.</summary>
public sealed record ListDevices : IQuery {
    /// <summary>The most devices one page can have; a larger <see cref="Limit"/> is clamped to it.</summary>
    public const int MaxLimit = 100;

    /// <summary>Only devices of this kind.</summary>
    [Description("Only devices of this kind, such as greenhouse.valve.")]
    public string? Kind { get; init; }

    /// <summary>Only devices in this state.</summary>
    [Description("Only devices in this state.")]
    public DeviceState? State { get; init; }

    /// <summary>Only devices with this presence.</summary>
    [Description("Only devices with this presence.")]
    public DevicePresence? Presence { get; init; }

    /// <summary>Only devices that run this software version.</summary>
    [Description("Only devices that run this software version.")]
    public string? SoftwareVersion { get; init; }

    /// <summary>Only devices whose name, id or hardware id contains this text, whatever its case.</summary>
    [Description("Only devices whose name, id or hardware id contains this text, whatever its case.")]
    public string? Search { get; init; }

    /// <summary>The <see cref="DevicePage.Next"/> of the page before; leave it out for the first one.</summary>
    [Description("The next of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <summary>How many devices a page has: 20 unless set, at most <see cref="MaxLimit"/>.</summary>
    [Description("How many devices a page has: 20 unless set, at most 100.")]
    public int Limit { get; init; } = 20;
}

/// <summary>Lists the devices the caller sees (<see cref="IDevices.ListAsync"/>).</summary>
[Operation(DevicesModule.List, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "list")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Description("Lists the devices (the application's own hardware) that match a kind, state, presence, software version or text, a page at a time.")]
internal sealed class ListDevicesHandler(IDevices devices) : IHandler<ListDevices, Result<DevicePage>> {
    /// <inheritdoc />
    public async ValueTask<Result<DevicePage>> HandleAsync(ListDevices query, CancellationToken ct) {
        return await devices.ListAsync(new DeviceQuery {
            Kind = query.Kind, State = query.State, Presence = query.Presence, SoftwareVersion = query.SoftwareVersion,
            Search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(), After = query.After,
            Limit = Math.Clamp(query.Limit, 1, ListDevices.MaxLimit)
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>Reads one device.</summary>
public sealed record GetDevice : IQuery {
    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }
}

/// <summary>One device as <c>devices.get</c> answers it.</summary>
public sealed record DeviceDetails {
    /// <summary>The device, as the list shows it.</summary>
    public required Device Device { get; init; }

    /// <summary>What it last reported about how it is, as the JSON it is stored as; <see langword="null"/> when it never did.</summary>
    public JsonElement? Status { get; init; }

    /// <summary>When it reported <see cref="Status"/>.</summary>
    public DateTimeOffset? StatusReportedAt { get; init; }

    /// <summary>
    /// Which version of its configuration it is to have and which it has; <see langword="null"/> for a kind without one. The
    /// content is the application's to show.
    /// </summary>
    public DeviceConfigurationState? Configuration { get; init; }
}

/// <summary>Reads one device with its newest status.</summary>
[Operation(DevicesModule.Get, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "get")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Description("Reads one device by its id: its state, whether it is there, the versions it runs, its newest status, and which version of its configuration it has.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
internal sealed class GetDeviceHandler(IDevices devices, IDeviceConfigurations configurations)
    : IHandler<GetDevice, Result<DeviceDetails>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceDetails>> HandleAsync(GetDevice query, CancellationToken ct) {
        if (await RequestedDevice.FindAsync(devices, query.Id, ct).ConfigureAwait(false) is not { } device)
            return DeviceErrors.NotFound;

        // The module does not know the application's type of the kind.
        var status = await devices.GetStatusAsync<JsonElement>(device.Id, ct).ConfigureAwait(false);
        return new DeviceDetails {
            Device = device, Status = status?.Value, StatusReportedAt = status?.ReportedAt,
            Configuration = await configurations.FindAsync(device.Id, ct).ConfigureAwait(false)
        };
    }
}

/// <summary>Reads what happened to one device.</summary>
public sealed record GetDeviceHistory : IQuery {
    /// <summary>The most entries one page can have; a larger <see cref="Limit"/> is clamped to it.</summary>
    public const int MaxLimit = 100;

    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }

    /// <summary>The <see cref="DeviceHistoryPage.Next"/> of the page before; leave it out for the newest entries.</summary>
    [Description("The next of the page before, to read older entries.")]
    public long? Before { get; init; }

    /// <summary>How many entries a page has: 50 unless set, at most <see cref="MaxLimit"/>.</summary>
    [Description("How many entries a page has: 50 unless set, at most 100.")]
    public int Limit { get; init; } = 50;
}

/// <summary>Reads a device's history, the newest entry first.</summary>
[Operation(DevicesModule.History, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "history")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Description("Reads what happened to one device, newest first: paired, blocked, offline, restarted, and what the device reported.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
internal sealed class GetDeviceHistoryHandler(IDevices devices)
    : IHandler<GetDeviceHistory, Result<DeviceHistoryPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceHistoryPage>> HandleAsync(GetDeviceHistory query, CancellationToken ct) {
        if (await RequestedDevice.FindAsync(devices, query.Id, ct).ConfigureAwait(false) is not { } device)
            return DeviceErrors.NotFound;

        return await devices.ListHistoryAsync(device.Id, new DeviceHistoryQuery {
            Before = query.Before, Limit = Math.Clamp(query.Limit, 1, GetDeviceHistory.MaxLimit)
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>Reads the device kinds the application declares: <c>devices.kinds</c>.</summary>
public sealed record ListDeviceKinds : IQuery;

/// <summary>What <c>devices.kinds</c> answers.</summary>
public sealed record DeviceKindList {
    /// <summary>The kinds, by name.</summary>
    public required IReadOnlyList<DeclaredDeviceKind> Kinds { get; init; }
}

/// <summary>One device kind, as the application declares it.</summary>
public sealed record DeclaredDeviceKind {
    /// <summary>Its name, such as <c>greenhouse.valve</c>.</summary>
    public required string Name { get; init; }

    /// <summary>How long a device of it may be silent until it counts as offline; null when that does not matter.</summary>
    public TimeSpan? OfflineAfter { get; init; }

    /// <summary>Whether its devices have a configuration.</summary>
    public required bool IsConfigured { get; init; }

    /// <summary>The names of the commands its devices know.</summary>
    public required IReadOnlyList<string> Commands { get; init; }
}

[Operation(DevicesModule.Kinds, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "kinds")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Description("Lists the kinds of devices the application declares, with how long each may be silent and the names of its commands.")]
internal sealed class ListDeviceKindsHandler(DeviceKinds kinds, DeviceCommandCatalog commands)
    : IHandler<ListDeviceKinds, Result<DeviceKindList>> {
    public ValueTask<Result<DeviceKindList>> HandleAsync(ListDeviceKinds query, CancellationToken ct) {
        return ValueTask.FromResult<Result<DeviceKindList>>(new DeviceKindList {
            Kinds = [
                .. kinds.Declared.Select(kind => new DeclaredDeviceKind {
                    Name = kind.Name, OfflineAfter = kinds.OfflineAfter(kind.Name), IsConfigured = kind.Configuration is not null,
                    Commands = commands.NamesOf(kind.Name)
                })
            ]
        });
    }
}

/// <summary>Creates a device, which is paired later.</summary>
public sealed record CreateDevice : ICommand {
    /// <summary>The kind: 1 to 64 lowercase letters, digits, <c>-</c> and <c>.</c>, starting with a letter.</summary>
    [Description("The kind, such as greenhouse.valve: lowercase letters, digits, - and ., starting with a letter.")]
    public required string Kind { get; init; }

    /// <summary>The name: 1 to 200 characters.</summary>
    [Description("What people call it, 1 to 200 characters.")]
    public required string Name { get; init; }
}

/// <summary>Creates a pending device (<see cref="IDevices.CreateAsync"/>).</summary>
[Operation(DevicesModule.Create, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "create")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Creates a device that is not paired yet. A person issues its pairing code afterwards.")]
[ProducesError(DeviceErrorCodes.KindInvalid, ErrorKind.Validation)]
[ProducesError(DeviceErrorCodes.NameInvalid, ErrorKind.Validation)]
internal sealed class CreateDeviceHandler(IDevices devices, IAuditScope audit) : IHandler<CreateDevice, Result<Device>> {
    /// <inheritdoc />
    public async ValueTask<Result<Device>> HandleAsync(CreateDevice command, CancellationToken ct) {
        var created = await devices.CreateAsync(
            new DeviceCreateOptions { Kind = command.Kind, Name = command.Name }, ct).ConfigureAwait(false);
        if (created.IsSuccess) {
            audit.SetResourceId(created.Value.Id);
            audit.AddDetail("kind", created.Value.Kind);
        }

        return created;
    }
}

/// <summary>Gives a device another name.</summary>
public sealed record RenameDevice : ICommand {
    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }

    /// <summary>The new name: 1 to 200 characters.</summary>
    [Description("The new name, 1 to 200 characters.")]
    public required string Name { get; init; }
}

/// <summary>Renames a device (<see cref="IDevices.RenameAsync"/>).</summary>
[Operation(DevicesModule.Rename, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "rename")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Gives a device another name.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(DeviceErrorCodes.NameInvalid, ErrorKind.Validation)]
internal sealed class RenameDeviceHandler(IDevices devices, IAuditScope audit) : IHandler<RenameDevice, Result<Device>> {
    /// <inheritdoc />
    public async ValueTask<Result<Device>> HandleAsync(RenameDevice command, CancellationToken ct) {
        audit.SetResourceId(command.Id);
        return RequestedDevice.IsMissing(command.Id)
            ? DeviceErrors.NotFound
            : await devices.RenameAsync(command.Id, command.Name, ct).ConfigureAwait(false);
    }
}

/// <summary>Sets the kind of a device an earlier version paired without one.</summary>
public sealed record AssignDeviceKind : ICommand {
    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }

    /// <summary>The kind.</summary>
    [Description("The kind, such as greenhouse.valve: lowercase letters, digits, - and ., starting with a letter.")]
    public required string Kind { get; init; }
}

/// <summary>Sets the kind of a device whose <see cref="Device.NeedsKind"/> is set, once (<see cref="IDevices.AssignKindAsync"/>).</summary>
[Operation(DevicesModule.AssignKind, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "assignKind")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Sets the kind of a device that an earlier version of the application paired without one. It can be set once.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(DeviceErrorCodes.KindInvalid, ErrorKind.Validation)]
[ProducesError(DeviceErrorCodes.KindAssigned, ErrorKind.Conflict)]
internal sealed class AssignDeviceKindHandler(IDevices devices, IAuditScope audit)
    : IHandler<AssignDeviceKind, Result<Device>> {
    /// <inheritdoc />
    public async ValueTask<Result<Device>> HandleAsync(AssignDeviceKind command, CancellationToken ct) {
        audit.SetResourceId(command.Id);
        audit.AddDetail("kind", command.Kind);
        return RequestedDevice.IsMissing(command.Id)
            ? DeviceErrors.NotFound
            : await devices.AssignKindAsync(command.Id, command.Kind, ct).ConfigureAwait(false);
    }
}

/// <summary>Issues the code a person types into a device to pair it.</summary>
public sealed record IssueDeviceCode : ICommand {
    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }

    /// <summary>
    /// Lets a chip that is already a device of the same kind be that device again (<see cref="DeviceCodeOptions.AdoptKnownHardware"/>).
    /// </summary>
    [Description("Whether a chip that is already a device of the same kind may use the code to be that device again.")]
    public bool AdoptKnownHardware { get; init; } = false;
}

/// <summary>
/// Issues a pairing code and ends the earlier ones (<see cref="IDevices.IssueCodeAsync"/>). The answer lets a device in, so
/// it is not on MCP, and the audit trail does not have the code.
/// </summary>
[Operation(DevicesModule.IssueCode, Transports = DevicesModule.SecretTransports)]
[RequirePermission(DevicesModule.Resource, "issueCode")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(DeviceErrorCodes.State, ErrorKind.Conflict)]
internal sealed class IssueDeviceCodeHandler(IDevices devices, IAuditScope audit)
    : IHandler<IssueDeviceCode, Result<DevicePairingCode>> {
    /// <inheritdoc />
    public async ValueTask<Result<DevicePairingCode>> HandleAsync(IssueDeviceCode command, CancellationToken ct) {
        audit.SetResourceId(command.Id);
        if (command.AdoptKnownHardware) audit.AddDetail("adoptKnownHardware", "true");
        return RequestedDevice.IsMissing(command.Id)
            ? DeviceErrors.NotFound
            : await devices.IssueCodeAsync(command.Id,
                new DeviceCodeOptions { AdoptKnownHardware = command.AdoptKnownHardware }, ct).ConfigureAwait(false);
    }
}

/// <summary>Withdraws the pairing codes of a device.</summary>
public sealed record RevokeDeviceCodes : ICommand {
    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }
}

/// <summary>What <c>devices.revokeCodes</c> did.</summary>
public sealed record RevokedDeviceCodes {
    /// <summary>Whether one of the codes still worked.</summary>
    public required bool Revoked { get; init; }
}

/// <summary>Withdraws every pairing code of a device (<see cref="IDevices.RevokeCodesAsync"/>).</summary>
[Operation(DevicesModule.RevokeCodes, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "revokeCodes")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Withdraws every pairing code of a device, and answers whether one of them still worked.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
internal sealed class RevokeDeviceCodesHandler(IDevices devices, IAuditScope audit)
    : IHandler<RevokeDeviceCodes, Result<RevokedDeviceCodes>> {
    /// <inheritdoc />
    public async ValueTask<Result<RevokedDeviceCodes>> HandleAsync(RevokeDeviceCodes command, CancellationToken ct) {
        audit.SetResourceId(command.Id);
        if (await RequestedDevice.FindAsync(devices, command.Id, ct).ConfigureAwait(false) is null) return DeviceErrors.NotFound;

        return new RevokedDeviceCodes { Revoked = await devices.RevokeCodesAsync(command.Id, ct).ConfigureAwait(false) };
    }
}

/// <summary>Keeps a device out.</summary>
public sealed record BlockDevice : ICommand {
    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }
}

/// <summary>Blocks an active device, which ends its open connections (<see cref="IDevices.BlockAsync"/>).</summary>
[Operation(DevicesModule.Block, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "block")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Keeps an active device out until it is unblocked, and ends its open connections. It keeps its credential.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(DeviceErrorCodes.State, ErrorKind.Conflict)]
internal sealed class BlockDeviceHandler(IDevices devices, IAuditScope audit) : IHandler<BlockDevice, Result<Device>> {
    /// <inheritdoc />
    public async ValueTask<Result<Device>> HandleAsync(BlockDevice command, CancellationToken ct) {
        audit.SetResourceId(command.Id);
        return RequestedDevice.IsMissing(command.Id)
            ? DeviceErrors.NotFound
            : await devices.BlockAsync(command.Id, ct).ConfigureAwait(false);
    }
}

/// <summary>Lets a blocked device in again.</summary>
public sealed record UnblockDevice : ICommand {
    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }
}

/// <summary>Unblocks a device (<see cref="IDevices.UnblockAsync"/>).</summary>
[Operation(DevicesModule.Unblock, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "unblock")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Lets a blocked device in again, with the credential it has.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(DeviceErrorCodes.State, ErrorKind.Conflict)]
internal sealed class UnblockDeviceHandler(IDevices devices, IAuditScope audit) : IHandler<UnblockDevice, Result<Device>> {
    /// <inheritdoc />
    public async ValueTask<Result<Device>> HandleAsync(UnblockDevice command, CancellationToken ct) {
        audit.SetResourceId(command.Id);
        return RequestedDevice.IsMissing(command.Id)
            ? DeviceErrors.NotFound
            : await devices.UnblockAsync(command.Id, ct).ConfigureAwait(false);
    }
}

/// <summary>Takes a device out of service for good.</summary>
public sealed record RetireDevice : ICommand {
    /// <summary>The device's id.</summary>
    [Description("The device's id.")]
    public required string Id { get; init; }
}

/// <summary>Retires a device: its credential is deleted and its row stays (<see cref="IDevices.RetireAsync"/>).</summary>
[Operation(DevicesModule.Retire, Transports = DevicesModule.Transports)]
[RequirePermission(DevicesModule.Resource, "retire")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Takes a device out of service for good: its credential is deleted and cannot be brought back. Its row and history stay.")]
[ProducesError(DeviceErrorCodes.NotFound, ErrorKind.NotFound)]
internal sealed class RetireDeviceHandler(IDevices devices, IAuditScope audit) : IHandler<RetireDevice, Result<Device>> {
    /// <inheritdoc />
    public async ValueTask<Result<Device>> HandleAsync(RetireDevice command, CancellationToken ct) {
        audit.SetResourceId(command.Id);
        return RequestedDevice.IsMissing(command.Id)
            ? DeviceErrors.NotFound
            : await devices.RetireAsync(command.Id, ct).ConfigureAwait(false);
    }
}
