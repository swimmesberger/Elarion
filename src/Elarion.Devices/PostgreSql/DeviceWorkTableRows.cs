using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>The versions of a device's configuration, a row of <c>elarion_device_configurations</c> (spec 0121).</summary>
[SqlRecord("elarion_device_configurations")]
internal sealed partial record DeviceConfigurationRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public required long Wanted { get; init; }

    public long? Applied { get; init; }

    public DateTimeOffset? AppliedAt { get; init; }

    public long? Failed { get; init; }

    public DateTimeOffset? FailedAt { get; init; }

    public string? Error { get; init; }

    /// <summary>What the row holds.</summary>
    public DeviceConfigurationEntry ToEntry() {
        return new DeviceConfigurationEntry {
            DeviceId = DeviceId, Wanted = Wanted, Applied = Applied, AppliedAt = AppliedAt, Failed = Failed,
            FailedAt = FailedAt, Error = Error
        };
    }
}

/// <summary>A command to a device, a row of <c>elarion_device_commands</c> (spec 0121).</summary>
[SqlRecord("elarion_device_commands")]
internal sealed partial record DeviceCommandRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required long Seq { get; init; }

    public required string DeviceId { get; init; }

    public string? TenantId { get; init; }

    public required string Kind { get; init; }

    public required string Name { get; init; }

    public required string Arguments { get; init; }

    public required short State { get; init; }

    public required TimeSpan RunsFor { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? SentAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? Result { get; init; }

    public string? Error { get; init; }

    /// <summary>The command the row holds.</summary>
    public DeviceCommandEntry ToEntry() {
        return new DeviceCommandEntry {
            Id = Id, Seq = Seq, DeviceId = DeviceId, TenantId = TenantId, Kind = Kind, Name = Name, Arguments = Arguments,
            State = (DeviceCommandState)State, RunsFor = RunsFor, CreatedAt = CreatedAt, ExpiresAt = ExpiresAt, SentAt = SentAt,
            EndedAt = EndedAt, Result = Result, Error = Error
        };
    }
}

/// <summary>What one look at a device finds: the versions of its configuration, and its open command that is sent or the oldest.</summary>
[SqlRecord("elarion_device_configurations")]
internal sealed partial record DeviceLookRow {
    [SqlKey]
    public required long Wanted { get; init; }

    public long? Applied { get; init; }

    public long? Failed { get; init; }

    public Guid? CommandId { get; init; }

    public short? CommandState { get; init; }

    public DateTimeOffset? CommandExpiresAt { get; init; }

    /// <summary>The versions.</summary>
    public DeviceConfigurationEntry ToEntry(string deviceId) {
        return new DeviceConfigurationEntry { DeviceId = deviceId, Wanted = Wanted, Applied = Applied, Failed = Failed };
    }
}

/// <summary>The newest link of a device, a column of <c>elarion_device_status</c>.</summary>
[SqlRecord("elarion_device_status")]
internal sealed partial record DeviceLinkRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public required long Link { get; init; }
}

/// <summary>The version one of many devices should have.</summary>
[SqlRecord("elarion_device_configurations")]
internal sealed partial record DeviceWantedRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public required long Wanted { get; init; }
}
