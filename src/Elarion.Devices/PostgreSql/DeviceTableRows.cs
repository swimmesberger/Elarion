using System.Text.Json;
using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>A device, a row of <c>elarion_devices</c> (spec 0111).</summary>
[SqlRecord("elarion_devices")]
internal sealed partial record DeviceRow {
    /// <summary>The device's id.</summary>
    [SqlKey]
    public required string DeviceId { get; init; }

    /// <summary>The tenant it was created in; null without one.</summary>
    public string? TenantId { get; init; }

    /// <summary>Its kind.</summary>
    public required string Kind { get; init; }

    /// <summary>Its name.</summary>
    public required string Name { get; init; }

    /// <summary>The number of its <see cref="DeviceState"/>.</summary>
    public required short State { get; init; }

    /// <summary>The hardware id its chip sent.</summary>
    public string? HardwareId { get; init; }

    /// <summary>The SHA-256 of its token, lower-case hex; null while it has none.</summary>
    public string? TokenHash { get; init; }

    /// <summary>The SHA-256 of the token that takes over with its first use.</summary>
    public string? NextTokenHash { get; init; }

    /// <summary>False for a device an earlier version paired, until its kind is set.</summary>
    public required bool KindAssigned { get; init; }

    /// <summary>How often it was paired.</summary>
    public required int CredentialGeneration { get; init; }

    /// <summary>When a chip was last refused as this device.</summary>
    public DateTimeOffset? RefusedAt { get; init; }

    /// <summary>The device the refused chip is.</summary>
    public string? RefusedFor { get; init; }

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it was last paired.</summary>
    public DateTimeOffset? PairedAt { get; init; }

    /// <summary>The row of <paramref name="device"/>.</summary>
    public static DeviceRow From(DeviceEntry device) {
        return new DeviceRow {
            DeviceId = device.Id, TenantId = device.TenantId, Kind = device.Kind, Name = device.Name,
            State = (short)device.State, HardwareId = device.HardwareId, TokenHash = device.TokenHash,
            NextTokenHash = device.NextTokenHash, KindAssigned = device.KindAssigned,
            CredentialGeneration = device.Generation, RefusedAt = device.RefusedAt, RefusedFor = device.RefusedFor,
            CreatedAt = device.CreatedAt, PairedAt = device.PairedAt
        };
    }

    /// <summary>The device the row holds.</summary>
    public DeviceEntry ToEntry() {
        return new DeviceEntry {
            Id = DeviceId, TenantId = TenantId, Kind = Kind, Name = Name, State = (DeviceState)State,
            HardwareId = HardwareId, TokenHash = TokenHash, NextTokenHash = NextTokenHash, KindAssigned = KindAssigned,
            Generation = CredentialGeneration, RefusedAt = RefusedAt, RefusedFor = RefusedFor, CreatedAt = CreatedAt,
            PairedAt = PairedAt
        };
    }
}

/// <summary>
/// A provisioned device's symmetric key, a row of <c>elarion_device_keys</c>, the table the package's migration stream
/// creates (ADR-0145), for a device that signs in with a key.
/// </summary>
[SqlRecord("elarion_device_keys")]
internal sealed partial record DeviceKeyRow {
    /// <summary>The device id (at most <see cref="DeviceIds.MaxLength"/> characters).</summary>
    [SqlKey]
    public required string DeviceId { get; init; }

    /// <summary>
    /// The device's HMAC key in the clear: only in a row a version before ADR-0262 wrote. When it is set beside
    /// <see cref="ProtectedKey"/>, an older node stored it later, so it is the current key.
    /// </summary>
    public byte[]? Key { get; init; }

    /// <summary>
    /// The device's HMAC key as the text of a protected value (ADR-0262). The text and not a <c>ProtectedValue</c>: the
    /// mapper would refuse to read a damaged one, and with it every other row of the same statement.
    /// </summary>
    public string? ProtectedKey { get; init; }

    /// <summary>When the key was written.</summary>
    public required DateTimeOffset CreatedOnUtc { get; init; }
}

/// <summary>
/// A pairing code, a row of <c>elarion_device_pairing_codes</c>. Only the code's hash is stored. A used one stays until its
/// request can no longer be repeated.
/// </summary>
[SqlRecord("elarion_device_pairing_codes")]
internal sealed partial record DevicePairingCodeRow {
    /// <summary>The SHA-256 of the code, lower-case hex.</summary>
    [SqlKey]
    public required string CodeHash { get; init; }

    /// <summary>The device the code was issued for.</summary>
    public required string DeviceId { get; init; }

    /// <summary>When the code stops working; the moment it was used, for a used one.</summary>
    public required DateTimeOffset ExpiresOnUtc { get; init; }

    /// <summary>When the code was issued.</summary>
    public required DateTimeOffset CreatedOnUtc { get; init; }

    /// <summary>Whether a known chip may use it to be its earlier device again.</summary>
    public required bool Adopt { get; init; }

    /// <summary>The SHA-256 of the token it was used with.</summary>
    public string? UsedTokenHash { get; init; }

    /// <summary>The device it paired; null while it is unused.</summary>
    public string? PairedDeviceId { get; init; }

    /// <summary>Until when the request that used it can be repeated.</summary>
    public DateTimeOffset? RepeatUntil { get; init; }

    /// <summary>The row of <paramref name="code"/>.</summary>
    public static DevicePairingCodeRow From(DeviceCodeEntry code) {
        return new DevicePairingCodeRow {
            CodeHash = code.CodeHash, DeviceId = code.DeviceId, ExpiresOnUtc = code.ExpiresAt, CreatedOnUtc = code.CreatedAt,
            Adopt = code.Adopt, UsedTokenHash = code.UsedTokenHash, PairedDeviceId = code.PairedDeviceId,
            RepeatUntil = code.RepeatUntil
        };
    }

    /// <summary>The code the row holds.</summary>
    public DeviceCodeEntry ToEntry() {
        return new DeviceCodeEntry {
            CodeHash = CodeHash, DeviceId = DeviceId, ExpiresAt = ExpiresOnUtc, CreatedAt = CreatedOnUtc, Adopt = Adopt,
            UsedTokenHash = UsedTokenHash, PairedDeviceId = PairedDeviceId, RepeatUntil = RepeatUntil
        };
    }
}

/// <summary>A device with what is known of its contacts and reports.</summary>
[SqlRecord("elarion_devices")]
internal sealed partial record DeviceView {
    [SqlKey]
    public required string DeviceId { get; init; }

    public string? TenantId { get; init; }

    public required string Kind { get; init; }

    public required string Name { get; init; }

    public required short State { get; init; }

    public string? HardwareId { get; init; }

    public string? TokenHash { get; init; }

    public string? NextTokenHash { get; init; }

    public required bool KindAssigned { get; init; }

    public required int CredentialGeneration { get; init; }

    public DateTimeOffset? RefusedAt { get; init; }

    public string? RefusedFor { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? PairedAt { get; init; }

    public DateTimeOffset? LastSeenAt { get; init; }

    public DateTimeOffset? WatchedFrom { get; init; }

    public DateTimeOffset? OfflineSince { get; init; }

    public string? SoftwareVersion { get; init; }

    public string? HardwareModel { get; init; }

    public string? ProtocolVersion { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public string? RestartReason { get; init; }

    public DateTimeOffset? UptimeAt { get; init; }

    /// <summary>The select from the devices (<c>d</c>) with their status (<c>s</c>), which a device may not have yet.</summary>
    public static readonly SqlStatement Joined = SqlStatement.Verbatim(
        "SELECT d.device_id, d.tenant_id, d.kind, d.name, d.state, d.hardware_id, d.token_hash, d.next_token_hash, "
        + "d.kind_assigned, d.credential_generation, d.refused_at, d.refused_for, d.created_at, d.paired_at, "
        + "s.last_seen_at, s.watched_from, s.offline_since, s.software_version, s.hardware_model, s.protocol_version, "
        + "s.started_at, s.restart_reason, s.uptime_at "
        + "FROM elarion_devices d LEFT JOIN elarion_device_status s ON s.device_id = d.device_id");

    /// <summary>The device the row holds.</summary>
    public DeviceEntry ToEntry() {
        return new DeviceEntry {
            Id = DeviceId, TenantId = TenantId, Kind = Kind, Name = Name, State = (DeviceState)State,
            HardwareId = HardwareId, TokenHash = TokenHash, NextTokenHash = NextTokenHash, KindAssigned = KindAssigned,
            Generation = CredentialGeneration, RefusedAt = RefusedAt, RefusedFor = RefusedFor, CreatedAt = CreatedAt,
            PairedAt = PairedAt,
            Status = new DeviceStatusEntry {
                DeviceId = DeviceId, LastSeenAt = LastSeenAt, WatchedFrom = WatchedFrom, OfflineSince = OfflineSince,
                SoftwareVersion = SoftwareVersion, HardwareModel = HardwareModel, ProtocolVersion = ProtocolVersion,
                StartedAt = StartedAt, RestartReason = RestartReason, UptimeAt = UptimeAt
            }
        };
    }
}

/// <summary>A device's contacts and what it last said about itself, a row of <c>elarion_device_status</c> (spec 0120).</summary>
[SqlRecord("elarion_device_status")]
internal sealed partial record DeviceStatusRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public DateTimeOffset? LastSeenAt { get; init; }

    public DateTimeOffset? WatchedFrom { get; init; }

    public DateTimeOffset? OfflineSince { get; init; }

    public string? SoftwareVersion { get; init; }

    public string? HardwareModel { get; init; }

    public string? ProtocolVersion { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public string? RestartReason { get; init; }

    public DateTimeOffset? UptimeAt { get; init; }

    public required long Link { get; init; }

    /// <summary>What the row holds.</summary>
    public DeviceStatusEntry ToEntry() {
        return new DeviceStatusEntry {
            DeviceId = DeviceId, LastSeenAt = LastSeenAt, WatchedFrom = WatchedFrom, OfflineSince = OfflineSince,
            SoftwareVersion = SoftwareVersion, HardwareModel = HardwareModel, ProtocolVersion = ProtocolVersion,
            StartedAt = StartedAt, RestartReason = RestartReason, UptimeAt = UptimeAt, Link = Link
        };
    }
}

/// <summary>The status document of a device: columns of <c>elarion_device_status</c> only their reader needs.</summary>
[SqlRecord("elarion_device_status")]
internal sealed partial record DeviceStatusDocumentRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public required string Status { get; init; }

    public required DateTimeOffset StatusAt { get; init; }
}

/// <summary>An entry of a device's history, a row of <c>elarion_device_history</c>.</summary>
[SqlRecord("elarion_device_history")]
internal sealed partial record DeviceHistoryRow {
    [SqlKey]
    public required long Id { get; init; }

    public required short Source { get; init; }

    public required string Kind { get; init; }

    public required DateTimeOffset At { get; init; }

    public DateTimeOffset? DeviceAt { get; init; }

    public string? Message { get; init; }

    public string? Data { get; init; }

    /// <summary>The entry the row holds.</summary>
    public DeviceHistoryEntry ToEntry() {
        JsonElement? data = null;
        if (Data is { } json) {
            using var document = JsonDocument.Parse(json);
            data = document.RootElement.Clone();
        }

        return new DeviceHistoryEntry {
            Id = Id, Source = (DeviceHistorySource)Source, Kind = Kind, At = At, DeviceAt = DeviceAt, Message = Message,
            Data = data
        };
    }
}

/// <summary>A device whose presence changes: what its event and its history entry say.</summary>
[SqlRecord("elarion_devices")]
internal sealed partial record DevicePresenceChange {
    [SqlKey]
    public required string DeviceId { get; init; }

    public required string Kind { get; init; }

    public required string Name { get; init; }

    public string? TenantId { get; init; }

    public required DateTimeOffset LastSeenAt { get; init; }

    public DateTimeOffset? OfflineSince { get; init; }
}

/// <summary>A device something is due for, and its tenant.</summary>
[SqlRecord("elarion_devices")]
internal sealed partial record DeviceTenantRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public string? TenantId { get; init; }

    /// <summary>Whether it is marked offline.</summary>
    public required bool Marked { get; init; }

    /// <summary>Whether its contact was written and is the first since it was paired, imported or unblocked.</summary>
    public required bool First { get; init; }

    public required string Kind { get; init; }

    public required short State { get; init; }
}

/// <summary>A device that is silent for too long by what is written of it.</summary>
[SqlRecord("elarion_devices")]
internal sealed partial record SilentDeviceRow {
    [SqlKey]
    public required string DeviceId { get; init; }

    public string? TenantId { get; init; }

    public required string Kind { get; init; }

    public required DateTimeOffset LastSeenAt { get; init; }

    public DateTimeOffset? WatchedFrom { get; init; }
}

/// <summary>What counting a device's recent entries needs of them.</summary>
[SqlRecord]
internal sealed partial record DeviceHistoryMark {
    public required short Source { get; init; }

    public required string Kind { get; init; }

    public required DateTimeOffset At { get; init; }
}
