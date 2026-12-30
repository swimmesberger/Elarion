namespace Elarion.Devices;

/// <summary>A device as a store keeps it: the row of <c>elarion_devices</c>, or its likeness in memory.</summary>
internal sealed record DeviceEntry {
    public required string Id { get; init; }

    public required string Kind { get; init; }

    public required string Name { get; init; }

    public required DeviceState State { get; init; }

    public string? HardwareId { get; init; }

    /// <summary>The hash of the token; null for a device that never paired, has a key, or is retired.</summary>
    public string? TokenHash { get; init; }

    /// <summary>The hash of the token that takes over with its first use.</summary>
    public string? NextTokenHash { get; init; }

    /// <summary>False for a device an earlier version paired, until its kind is set.</summary>
    public bool KindAssigned { get; init; } = true;

    /// <summary>Raised by every pairing: the connections of an earlier one end.</summary>
    public int Generation { get; init; }

    public DateTimeOffset? RefusedAt { get; init; }

    /// <summary>The device the refused chip is.</summary>
    public string? RefusedFor { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? PairedAt { get; init; }

    /// <summary>What is known of its contacts and reports; a store reads it and does not write it with the device.</summary>
    public DeviceStatusEntry? Status { get; init; }

    public Device ToDevice(DeviceKinds kinds, DateTimeOffset? heard = null) {
        return new Device {
            Id = Id, Kind = Kind, Name = Name, State = State, HardwareId = HardwareId,
            NeedsKind = !KindAssigned, CreatedAt = CreatedAt, PairedAt = PairedAt,
            Refusal = RefusedAt is { } at && RefusedFor is { } known
                ? new DeviceRefusal { At = at, KnownDeviceId = known }
                : null,
            Presence = kinds.PresenceOf(this), LastSeenAt = heard > Status?.LastSeenAt ? heard : Status?.LastSeenAt ?? heard,
            SoftwareVersion = Status?.SoftwareVersion,
            HardwareModel = Status?.HardwareModel, ProtocolVersion = Status?.ProtocolVersion, StartedAt = Status?.StartedAt,
            RestartReason = Status?.RestartReason
        };
    }

    public DeviceIdentity ToIdentity(string? store) {
        return new DeviceIdentity { Id = Id, Kind = Kind, Name = Name, Store = store, Generation = Generation };
    }
}

/// <summary>What a store keeps of a device's contacts and reports: the row of <c>elarion_device_status</c>.</summary>
internal sealed record DeviceStatusEntry {
    public required string DeviceId { get; init; }

    public DateTimeOffset? LastSeenAt { get; init; }

    /// <summary>When it was paired or unblocked: its silence counts from here.</summary>
    public DateTimeOffset? WatchedFrom { get; init; }

    /// <summary>The mark: since when it is offline.</summary>
    public DateTimeOffset? OfflineSince { get; init; }

    public string? SoftwareVersion { get; init; }

    public string? HardwareModel { get; init; }

    public string? ProtocolVersion { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public string? RestartReason { get; init; }

    /// <summary>When the last report with an uptime arrived.</summary>
    public DateTimeOffset? UptimeAt { get; init; }

    /// <summary>The number of its newest link; read under the device's lock and written by <see cref="IDeviceLinkStore"/> only.</summary>
    public long Link { get; init; }
}

/// <summary>A history entry to write.</summary>
internal sealed record DeviceHistoryDraft {
    public required string DeviceId { get; init; }

    public required DateTimeOffset At { get; init; }

    public required string Kind { get; init; }

    public DeviceHistorySource Source { get; init; }

    public DateTimeOffset? DeviceAt { get; init; }

    public string? Message { get; init; }

    /// <summary>JSON.</summary>
    public string? Data { get; init; }

    public string? Key { get; init; }
}

/// <summary>A pairing code as a store keeps it, by its hash. A used one stays until it can no longer be repeated.</summary>
internal sealed record DeviceCodeEntry {
    public required string CodeHash { get; init; }

    /// <summary>The device it was issued for.</summary>
    public required string DeviceId { get; init; }

    /// <summary>When it stops working; the moment it was used, for a used one.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Whether a known chip may use it to be its earlier device again.</summary>
    public bool Adopt { get; init; }

    /// <summary>The device it paired; null while it is unused.</summary>
    public string? PairedDeviceId { get; init; }

    /// <summary>The hash of the token the device sent; null when it sent none, and then nothing can be repeated.</summary>
    public string? UsedTokenHash { get; init; }

    /// <summary>When a used code would have expired: until then its request can be repeated.</summary>
    public DateTimeOffset? RepeatUntil { get; init; }

    public bool IsUsed => PairedDeviceId is not null;
}

/// <summary>
/// The rows under <see cref="DeviceService"/>, which holds the rules. PostgreSQL and memory implement it, so both follow the
/// same ones; an application with a store of its own implements <see cref="IDevices"/> instead.
/// </summary>
internal interface IDeviceStore {
    /// <summary>Reads a device in the caller's unit of work, without a lock.</summary>
    ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Reads the devices that exist, in the caller's unit of work and without a lock.</summary>
    ValueTask<IReadOnlyCollection<DeviceEntry>> FindManyAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken);

    /// <summary>Reads devices in the order of their ids.</summary>
    ValueTask<IReadOnlyList<DeviceEntry>> ListAsync(DeviceQuery query, int limit,
        CancellationToken cancellationToken);

    /// <summary>The newest status document of a device, as JSON, and when it was reported.</summary>
    ValueTask<(string Json, DateTimeOffset At)?> FindStatusAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Reads history entries, the newest first.</summary>
    ValueTask<IReadOnlyList<DeviceHistoryEntry>> ListHistoryAsync(string deviceId, long? before, int limit,
        CancellationToken cancellationToken);

    /// <summary>Joins the caller's unit of work, or begins a transaction that <see cref="IDeviceWork.CommitAsync"/> commits.</summary>
    ValueTask<IDeviceWork> BeginAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Writes that a chip was refused as <paramref name="deviceId"/>, apart from the caller's unit of work, which is about
    /// to be rolled back. A failure is logged and not thrown: the chip is refused either way.
    /// </summary>
    ValueTask RecordRefusalAsync(string deviceId, string knownDeviceId, DateTimeOffset at,
        CancellationToken cancellationToken);
}

/// <summary>
/// One transaction. Its locks are taken in one order everywhere, so no two calls wait for each other: the hardware id, the
/// devices by their ids, the code.
/// </summary>
internal interface IDeviceWork : IAsyncDisposable {
    /// <summary>Reads a device without a lock.</summary>
    ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Locks the devices, in the order of their ids, and reads them; one that does not exist is missing.</summary>
    ValueTask<IReadOnlyDictionary<string, DeviceEntry>> LockAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken);

    /// <summary>Locks a hardware id and reads the device that has it and is not retired.</summary>
    ValueTask<DeviceEntry?> LockHardwareAsync(string hardwareId, CancellationToken cancellationToken);

    /// <summary>Stores a new device; false when the id exists.</summary>
    ValueTask<bool> InsertAsync(DeviceEntry device, CancellationToken cancellationToken);

    /// <summary>Writes a device this work has locked.</summary>
    ValueTask UpdateAsync(DeviceEntry device, CancellationToken cancellationToken);

    /// <summary>Deletes a device this work has locked.</summary>
    ValueTask DeleteAsync(string deviceId, CancellationToken cancellationToken);

    ValueTask<DeviceCodeEntry?> FindCodeAsync(string codeHash, CancellationToken cancellationToken);

    ValueTask<DeviceCodeEntry?> LockCodeAsync(string codeHash, CancellationToken cancellationToken);

    /// <summary>Stores a new code; false when the hash exists.</summary>
    ValueTask<bool> InsertCodeAsync(DeviceCodeEntry code, CancellationToken cancellationToken);

    /// <summary>Marks a code this work has locked as used.</summary>
    ValueTask UseCodeAsync(DeviceCodeEntry code, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the codes issued for the device or used by it, except <paramref name="exceptHash"/>; answers how many of them
    /// still worked.
    /// </summary>
    ValueTask<int> DeleteCodesAsync(string deviceId, string? exceptHash, DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>Deletes at most <paramref name="limit"/> codes that neither work nor can be repeated.</summary>
    ValueTask DeleteExpiredCodesAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);

    /// <summary>Stores the device's key, in place of an earlier one.</summary>
    ValueTask PutKeyAsync(string deviceId, ReadOnlyMemory<byte> key, DateTimeOffset now,
        CancellationToken cancellationToken);

    ValueTask DeleteKeyAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>
    /// Locks what is known of a device's contacts and reports, after the device itself, and reads it; an empty entry when
    /// there is nothing.
    /// </summary>
    ValueTask<DeviceStatusEntry> LockStatusAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Writes what this work has locked, and the status document when one is given.</summary>
    ValueTask PutStatusAsync(DeviceStatusEntry status, string? document, DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>Which of these keys the history of the device has.</summary>
    ValueTask<IReadOnlySet<string>> FindHistoryKeysAsync(string deviceId, IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken);

    /// <summary>The newest entries of a device noted after <paramref name="since"/>, at most <paramref name="limit"/>.</summary>
    ValueTask<IReadOnlyList<(DeviceHistorySource Source, string Kind)>> ListRecentHistoryAsync(string deviceId,
        DateTimeOffset since, int limit, CancellationToken cancellationToken);

    /// <summary>Adds entries in their order.</summary>
    ValueTask AddHistoryAsync(IReadOnlyCollection<DeviceHistoryDraft> entries, CancellationToken cancellationToken);

    /// <summary>
    /// Tells <c>devices.changed</c> of a device as it is after this work, once the transaction it is part of committed.
    /// </summary>
    void Announce(DeviceChange change);

    /// <summary>Commits what <see cref="IDeviceStore.BeginAsync"/> began; does nothing in the caller's unit of work.</summary>
    ValueTask CommitAsync(CancellationToken cancellationToken);
}

/// <summary>A device, and the key of the store it was found in; none on a host with one database.</summary>
internal sealed record FoundDevice(DeviceEntry Device, string? Store);

/// <summary>The rows under <see cref="DeviceCredentialService"/>, each call apart from any unit of work.</summary>
internal interface IDeviceCredentialStore {
    ValueTask<FoundDevice?> FindAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Makes the next token the current one, if it still is the next one.</summary>
    ValueTask PromoteTokenAsync(string deviceId, string nextTokenHash, CancellationToken cancellationToken);

    /// <summary>The device and its key, whatever its state; null when it has none.</summary>
    ValueTask<(FoundDevice Found, ReadOnlyMemory<byte> Key)?> FindKeyAsync(string deviceId,
        CancellationToken cancellationToken);
}

/// <summary>The rows under <see cref="DevicePresenceService"/>, each call apart from any unit of work.</summary>
internal interface IDevicePresenceStore {
    /// <summary>
    /// Writes when devices were last heard, never an earlier time than is there; clears the mark of those that were offline,
    /// with their history entry and event. Answers the devices it had to leave out because somebody holds their row.
    /// </summary>
    ValueTask<IReadOnlySet<string>> WriteContactsAsync(IReadOnlyCollection<DeviceContact> contacts,
        CancellationToken cancellationToken);

    /// <summary>Marks every device that was silent for longer than its kind allows, with its history entry and event.</summary>
    /// <param name="limits">The kinds, and how long a device of each may be silent.</param>
    /// <param name="now">The time to judge at.</param>
    /// <param name="confirm">
    /// Answers which of the devices that look silent may be marked, or <see langword="null"/> for all of them. It may write a later
    /// contact of one: what is written then decides.
    /// </param>
    /// <param name="cancellationToken">Cancels it.</param>
    ValueTask MarkSilentAsync(IReadOnlyCollection<DeviceSilenceLimit> limits, DateTimeOffset now,
        Func<IReadOnlyList<SilentDevice>, CancellationToken, ValueTask<IReadOnlySet<string>>>? confirm, CancellationToken cancellationToken);

    /// <summary>Deletes the history entries noted before a time.</summary>
    ValueTask DeleteHistoryAsync(DateTimeOffset before, CancellationToken cancellationToken);
}

/// <summary>A device that is silent for too long by what is written of it.</summary>
/// <param name="DeviceId">The device.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="LastSeenAt">The last contact that is written.</param>
/// <param name="WatchedFrom">When it was paired or unblocked, if its silence counts from there.</param>
internal sealed record SilentDevice(string DeviceId, string Kind, DateTimeOffset LastSeenAt, DateTimeOffset? WatchedFrom) {
    /// <summary>Since when it is silent.</summary>
    public DateTimeOffset Since => WatchedFrom > LastSeenAt ? WatchedFrom.Value : LastSeenAt;
}
