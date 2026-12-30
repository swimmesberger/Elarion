using Elarion.Sql;

// The hardware models and the first devices are text[] columns, a type only PostgreSQL has.
[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]

namespace Elarion.Devices.Updates;

/// <summary>A release without its image, a row of <c>elarion_device_releases</c>.</summary>
[SqlRecord("elarion_device_releases")]
internal sealed partial record DeviceReleaseRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string Kind { get; init; }

    public required string Version { get; init; }

    public required long Number { get; init; }

    public required IReadOnlyList<string> Models { get; init; }

    public required int Size { get; init; }

    public required string Sha256 { get; init; }

    public required string Manifest { get; init; }

    public required byte[] Signature { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DeviceRelease ToRelease() {
        return new DeviceRelease {
            Id = Id, Kind = Kind, Version = Version, Number = Number, Models = Models, Size = Size, Sha256 = Sha256,
            CreatedAt = CreatedAt
        };
    }

    public DeviceUpdateOffer ToOffer() {
        return new DeviceUpdateOffer { Id = Id, Manifest = Manifest, Signature = Signature };
    }
}

/// <summary>A part of an image.</summary>
[SqlRecord("elarion_device_releases")]
internal sealed partial record DeviceImagePartRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required byte[] Part { get; init; }
}

/// <summary>A rollout, a row of <c>elarion_device_rollouts</c>.</summary>
[SqlRecord("elarion_device_rollouts")]
internal sealed partial record DeviceRolloutRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required Guid ReleaseId { get; init; }

    public required string Kind { get; init; }

    /// <summary>The number of its <see cref="DeviceRolloutState"/>.</summary>
    public required short State { get; init; }

    public required int FirstCount { get; init; }

    public required IReadOnlyList<string> FirstDevices { get; init; }

    public required int AtOnce { get; init; }

    public required int StopAfter { get; init; }

    /// <summary>The minute of the day its window opens; null without one.</summary>
    public short? WindowFrom { get; init; }

    public short? WindowTo { get; init; }

    public string? TimeZone { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ChangedAt { get; init; }

    public DeviceUpdateWindow? Window => TimeZone is null
        ? null
        : new DeviceUpdateWindow { From = Minute(WindowFrom), To = Minute(WindowTo), TimeZone = TimeZone };

    public DeviceRollout ToRollout(DeviceRelease release, DeviceRolloutProgress progress) {
        return new DeviceRollout {
            Id = Id, Release = release, State = (DeviceRolloutState)State, Progress = progress, CreatedAt = CreatedAt,
            ChangedAt = ChangedAt,
            Options = new DeviceRolloutOptions {
                First = FirstCount, FirstDevices = FirstDevices, AtOnce = AtOnce, StopAfter = StopAfter, Window = Window
            }
        };
    }

    private static TimeOnly Minute(short? minute) {
        return TimeOnly.MinValue.AddMinutes(minute ?? 0);
    }
}

/// <summary>What became of an update. The numbers are stored.</summary>
internal enum DeviceUpdateState : short {
    Updating = 0,
    Updated = 1,
    Failed = 2
}

/// <summary>A device that began an update, a row of <c>elarion_device_updates</c>.</summary>
[SqlRecord("elarion_device_updates")]
internal sealed partial record DeviceUpdateRow {
    [SqlKey]
    public required Guid RolloutId { get; init; }

    [SqlKey]
    public required string DeviceId { get; init; }

    /// <summary>The number of its <see cref="DeviceUpdateState"/>.</summary>
    public required short State { get; init; }

    /// <summary>How often it has started with other software since it was offered the release.</summary>
    public required int Starts { get; init; }

    /// <summary>The start that was counted last, by the device's uptime.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    public required DateTimeOffset OfferedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? Error { get; init; }
}

/// <summary>An update that failed, or whose device did not return in time.</summary>
[SqlRecord]
internal sealed partial record FailedDeviceUpdateRow {
    public required string DeviceId { get; init; }

    public required DateTimeOffset OfferedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? Error { get; init; }
}

/// <summary>The id of a release.</summary>
[SqlRecord("elarion_device_releases")]
internal sealed partial record DeviceReleaseIdRow {
    [SqlKey]
    public required Guid Id { get; init; }
}

/// <summary>The version of a release.</summary>
[SqlRecord("elarion_device_releases")]
internal sealed partial record DeviceReleaseVersionRow {
    [SqlKey]
    public required string Version { get; init; }
}

/// <summary>What an active device runs, from the store it is in.</summary>
[SqlRecord("elarion_devices")]
internal sealed partial record DeviceSoftwareRow {
    /// <summary>Reads the active devices; add a condition on <c>d</c>.</summary>
    public static readonly SqlStatement Active = SqlStatement.Verbatim(
        """
        SELECT d.device_id, d.kind, s.software_version, s.hardware_model, s.started_at
        FROM elarion_devices d LEFT JOIN elarion_device_status s ON s.device_id = d.device_id WHERE d.state = 1
        """);

    [SqlKey]
    public required string DeviceId { get; init; }

    public required string Kind { get; init; }

    public string? SoftwareVersion { get; init; }

    public string? HardwareModel { get; init; }

    public DateTimeOffset? StartedAt { get; init; }
}

/// <summary>Whether a release or an update may concern a device that reported.</summary>
[SqlRecord]
internal sealed partial record DeviceStandingRow {
    /// <summary>The number of the release it runs; null when that is no release this application knows.</summary>
    public long? Number { get; init; }

    /// <summary>Whether a rollout of its kind runs.</summary>
    public required bool HasRollout { get; init; }

    /// <summary>
    /// Whether an update of it ends with what it runs: it runs the release it did not return with yet, or a higher one than it
    /// was offered.
    /// </summary>
    public required bool HasUpdate { get; init; }
}

/// <summary>How many active devices of one store run the same software on the same hardware.</summary>
[SqlRecord]
internal sealed partial record DeviceSoftwareCountRow {
    public required string Kind { get; init; }

    public string? SoftwareVersion { get; init; }

    public string? HardwareModel { get; init; }

    public required int Devices { get; init; }
}

/// <summary>The name of a device.</summary>
[SqlRecord("elarion_devices")]
internal sealed partial record DeviceNameRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public required string Name { get; init; }
}

/// <summary>How many devices of a rollout are in which state.</summary>
[SqlRecord("elarion_device_rollouts")]
internal sealed partial record DeviceRolloutCountsRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required int Updating { get; init; }

    public required int Updated { get; init; }

    public required int Failed { get; init; }

    /// <summary>Of the failed, those that are not back in time and of which nothing was noted yet.</summary>
    public required int Late { get; init; }

    /// <summary>Of the devices it named to be first, those that are active and run other software.</summary>
    public required int FirstWaiting { get; init; }

    /// <summary>Of the devices it named to be first, those that are active and run the release.</summary>
    public required int FirstBack { get; init; }
}
