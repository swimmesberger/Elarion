using Elarion.Abstractions.Coordination;
using Elarion.ClientCommands;

namespace Elarion.Devices;

/// <summary>What a store keeps of a device's configuration: the row of <c>elarion_device_configurations</c>, if any.</summary>
internal sealed record DeviceConfigurationEntry {
    /// <summary>What every device of a configured kind wants before the first change; it has no row until something differs.</summary>
    public static DeviceConfigurationEntry None(string deviceId) => new() { DeviceId = deviceId, Wanted = 1 };

    public required string DeviceId { get; init; }

    public required long Wanted { get; init; }

    public long? Applied { get; init; }

    public DateTimeOffset? AppliedAt { get; init; }

    public long? Failed { get; init; }

    public DateTimeOffset? FailedAt { get; init; }

    public string? Error { get; init; }

    public DeviceConfigurationState ToState() {
        return new DeviceConfigurationState {
            Wanted = Wanted, Applied = Applied, AppliedAt = AppliedAt, Failed = Failed, FailedAt = FailedAt, Error = Error
        };
    }

    /// <summary>The entry after the device said something about it.</summary>
    public DeviceConfigurationEntry After(DeviceConfigurationReport report, DateTimeOffset now) {
        var entry = this;
        if (report.Applied is { } said) {
            long? applied = said == 0 ? null : said;
            if (applied != entry.Applied) entry = entry with { Applied = applied, AppliedAt = applied is null ? null : now };
            // Somebody restored a backup of the database: the device must see a version it does not have (FR-006).
            if (said > entry.Wanted) entry = entry with { Wanted = said + 1 };
            if (entry.Failed <= said) entry = entry with { Failed = null, FailedAt = null, Error = null };
        }

        if (report.Failed is { } failed && failed > (entry.Applied ?? 0)
                                        && (failed != entry.Failed || report.Error != entry.Error))
            entry = entry with { Failed = failed, FailedAt = now, Error = report.Error };
        return entry;
    }
}

/// <summary>What is open for one device: its versions, and its command, or when to look for one again.</summary>
internal sealed record DeviceOpenWorkEntry(DeviceConfigurationEntry Configuration, NextCommand Command);

/// <summary>
/// The versions of devices, and what is open for one, in the caller's unit of work and in the store of the device's tenant. After
/// the commit of a change it wakes the device's link, on whichever node, and tells <c>devices.changed</c>. The commands are in
/// the ledger of <see cref="DeviceCommandLayer"/>.
/// </summary>
internal interface IDeviceOpenWorkStore {
    /// <summary>
    /// Whether there is a store for devices of this tenant: under a store per tenant a device in no tenant has neither
    /// configuration nor commands.
    /// </summary>
    bool Serves(string? tenantId);

    /// <summary>Raises the version wanted of each device.</summary>
    ValueTask RaiseAsync(IReadOnlyCollection<string> deviceIds, CancellationToken cancellationToken);

    ValueTask<DeviceConfigurationEntry> FindConfigurationAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Writes what the device said of its configuration; never lowers the version wanted.</summary>
    ValueTask PutConfigurationAsync(DeviceConfigurationEntry configuration, string? tenantId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads the versions, and answers the command the device has or else gives it the next one, as the ledger does. The versions
    /// are never older than what was committed before the command (FR-027).
    /// </summary>
    ValueTask<DeviceOpenWorkEntry> TakeOpenAsync(CommandPrincipal device, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>A device with a link on this node, and what the node knows of it.</summary>
internal sealed record DeviceLinkPeek(string DeviceId, long Wanted, Guid? NextCommand);

/// <summary>What <see cref="DeviceLinks"/> asks, each call apart from any unit of work and for every tenant.</summary>
internal interface IDeviceLinkStore {
    /// <summary>Counts a new link of the device and answers its number.</summary>
    ValueTask<long> NextLinkAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>The number of the newest link of each device.</summary>
    ValueTask<IReadOnlyDictionary<string, long>> FindLinksAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken);

    /// <summary>What is open for each device, without its content.</summary>
    ValueTask<IReadOnlyCollection<DeviceLinkPeek>> PeekAsync(IReadOnlyCollection<DeviceIdentity> devices,
        CancellationToken cancellationToken);

    /// <summary>Deletes the commands that ended before a time.</summary>
    ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken);
}

/// <summary>Wakes the link of a device, on whichever node it is.</summary>
internal sealed class DeviceLinkWakes(INodeHints hints) {
    public void Wake(string deviceId) {
        hints.Send(DeviceLinks.Channel, DeviceLinks.WakeHint(deviceId));
    }
}
