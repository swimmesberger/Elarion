using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// A provisioned device's symmetric key, a row of <c>elarion_device_keys</c>, the table the package's migration stream
/// creates (ADR-0145). One row per device: redeeming a code for a known device rotates its key.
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
/// A single-use pairing code, a row of <c>elarion_device_pairing_codes</c>. Only the code's hash is stored; the row is
/// deleted when the code is redeemed, superseded, revoked or swept after it expired.
/// </summary>
[SqlRecord("elarion_device_pairing_codes")]
internal sealed partial record DevicePairingCodeRow {
    /// <summary>The SHA-256 of the code, lower-case hex.</summary>
    [SqlKey]
    public required string CodeHash { get; init; }

    /// <summary>The device the code provisions.</summary>
    public required string DeviceId { get; init; }

    /// <summary>When the code stops being redeemable.</summary>
    public required DateTimeOffset ExpiresOnUtc { get; init; }

    /// <summary>When the code was issued.</summary>
    public required DateTimeOffset CreatedOnUtc { get; init; }
}
