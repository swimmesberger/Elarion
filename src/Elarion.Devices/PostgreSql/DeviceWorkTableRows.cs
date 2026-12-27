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

/// <summary>What is open for one device: its versions with the columns of the command that is next, if there is one.</summary>
[SqlRecord("elarion_device_commands")]
internal sealed partial record DeviceOpenWorkRow {
    [SqlKey]
    public required long Wanted { get; init; }

    public long? Applied { get; init; }

    public long? Failed { get; init; }

    public Guid? Id { get; init; }

    public string? Kind { get; init; }

    public string? Name { get; init; }

    public string? TenantId { get; init; }

    public string? Arguments { get; init; }

    public short? State { get; init; }

    public TimeSpan? RunsFor { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>What the row holds.</summary>
    public DeviceOpenWorkEntry ToEntry(string deviceId) {
        return new DeviceOpenWorkEntry(
            new DeviceConfigurationEntry { DeviceId = deviceId, Wanted = Wanted, Applied = Applied, Failed = Failed },
            Id is not { } id
                ? null
                : new DeviceCommandEntry {
                    Id = id, DeviceId = deviceId, TenantId = TenantId, Kind = Kind!, Name = Name!, Arguments = Arguments!,
                    State = (DeviceCommandState)State!.Value, RunsFor = RunsFor!.Value, CreatedAt = CreatedAt!.Value,
                    ExpiresAt = ExpiresAt!.Value
                });
    }
}

/// <summary>The newest link of a device, a column of <c>elarion_device_status</c>.</summary>
[SqlRecord("elarion_device_status")]
internal sealed partial record DeviceLinkRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public required long Link { get; init; }
}

/// <summary>What is open for one of many devices, without its content.</summary>
[SqlRecord("elarion_device_commands")]
internal sealed partial record DeviceLinkPeekRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public required long Wanted { get; init; }

    public Guid? NextCommand { get; init; }
}
