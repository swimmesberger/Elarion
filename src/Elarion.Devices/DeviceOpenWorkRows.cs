using System.Text.Json;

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

/// <summary>A command as a store keeps it: the row of <c>elarion_device_commands</c>.</summary>
internal sealed record DeviceCommandEntry {
    /// <summary>What a command that was sent gets on top of its time, for an outcome that is under way.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    public required Guid Id { get; init; }

    /// <summary>The order of the commands of a device; the store sets it.</summary>
    public long Seq { get; init; }

    public required string DeviceId { get; init; }

    public string? TenantId { get; init; }

    public required string Kind { get; init; }

    public required string Name { get; init; }

    /// <summary>JSON.</summary>
    public required string Arguments { get; init; }

    public required DeviceCommandState State { get; init; }

    public required TimeSpan RunsFor { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? SentAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>JSON.</summary>
    public string? Result { get; init; }

    public string? Error { get; init; }

    public bool IsOpen => State is DeviceCommandState.Waiting or DeviceCommandState.Sent or DeviceCommandState.Running;

    /// <summary>Until when a waiting one may be sent: a device is told in whole seconds how long it may still start it.</summary>
    public DateTimeOffset SendableUntil => ExpiresAt - TimeSpan.FromSeconds(1);

    /// <summary>When it ends as expired once it was sent, unless the device ends it before.</summary>
    public DateTimeOffset OverdueAt => ExpiresAt + Grace;

    public SentDeviceCommand ToCommand() {
        return new SentDeviceCommand {
            Id = Id, DeviceId = DeviceId, Name = Name, State = State, Arguments = JsonElement.Parse(Arguments),
            CreatedAt = CreatedAt, ExpiresAt = ExpiresAt, SentAt = SentAt, EndedAt = EndedAt,
            Result = Result is null ? null : JsonElement.Parse(Result), Error = Error
        };
    }

    public DeviceCommandEnded ToEvent() {
        return new DeviceCommandEnded {
            CommandId = Id, DeviceId = DeviceId, Kind = Kind, Name = Name, State = State,
            Result = Result is null ? null : JsonElement.Parse(Result), Error = Error, EndedAt = EndedAt!.Value
        };
    }
}

/// <summary>
/// What is open for one device: its versions, and the command that was sent or runs. <paramref name="ComesSoon"/> when there is
/// none yet, but one waits that will be the next without another change.
/// </summary>
internal sealed record DeviceOpenWorkEntry(DeviceConfigurationEntry Configuration, DeviceCommandEntry? Next, bool ComesSoon = false);

/// <summary>
/// The versions and commands of devices, in the caller's unit of work and in the store of the device's tenant. After the
/// commit of a change it wakes the device's link, on whichever node, and tells <c>devices.changed</c>.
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
    /// Reads the versions, and answers the command the device has or else sends it the next one, after it ended what is over.
    /// Whoever asks at the same moment gets the same command.
    /// </summary>
    ValueTask<DeviceOpenWorkEntry> TakeOpenAsync(string deviceId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Adds a command, after it cancelled the waiting ones of its name if <paramref name="replace"/>; false when
    /// <see cref="DeviceCommandLimits.MaxOpen"/> are open.
    /// </summary>
    ValueTask<bool> AddCommandAsync(DeviceCommandEntry command, bool replace, CancellationToken cancellationToken);

    ValueTask<DeviceCommandEntry?> FindCommandAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads commands of a device, the newest first.</summary>
    ValueTask<IReadOnlyList<DeviceCommandEntry>> ListCommandsAsync(string deviceId, long? before, int limit,
        CancellationToken cancellationToken);

    /// <summary>Cancels a command that waits; answers null, and changes nothing, when it does not.</summary>
    ValueTask<DeviceCommandEntry?> CancelCommandAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Notes that a command runs, once; from now on it has the time it may run.</summary>
    ValueTask MarkRunningAsync(Guid id, string deviceId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Ends an open command of the device with the outcome it reported, and publishes <see cref="DeviceCommandEnded"/>. Of a
    /// command that is not open, or of another device, it changes nothing.
    /// </summary>
    ValueTask EndCommandAsync(Guid id, string deviceId, DeviceCommandState state, string? result, string? error,
        DateTimeOffset now, CancellationToken cancellationToken);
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

/// <summary>Wakes the links of this node.</summary>
internal sealed class DeviceLinkWakes {
    /// <summary>Set by the one <see cref="DeviceLinks"/>.</summary>
    public Action<string>? Woken { get; set; }

    public void Wake(string deviceId) {
        Woken?.Invoke(deviceId);
    }
}
