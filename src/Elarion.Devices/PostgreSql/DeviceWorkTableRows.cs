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
