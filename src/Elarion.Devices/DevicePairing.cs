namespace Elarion.Devices;

/// <summary>An issued pairing code. Only its hash is stored, so this is the one place it can be read.</summary>
public sealed record DevicePairingCode {
    /// <summary>The code to show to the person; grouping it for display is the application's.</summary>
    public required string Code { get; init; }

    /// <summary>The device it pairs.</summary>
    public required string DeviceId { get; init; }

    /// <summary>When it stops working.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Names the code's device without the code.</summary>
    public override string ToString() {
        return $"{nameof(DevicePairingCode)} {{ DeviceId = {DeviceId}, ExpiresAt = {ExpiresAt:O} }}";
    }
}

/// <summary>A successful pairing (<see cref="IDevices.PairAsync"/>).</summary>
public sealed record DevicePairing {
    /// <summary>The device the caller is from now on.</summary>
    public required Device Device { get; init; }

    /// <summary>
    /// The device the code was issued for. It differs from <see cref="Device"/> when a known chip was adopted; the
    /// application then moves the rows it keyed by this id to the other one, in the same unit of work.
    /// </summary>
    public required string IssuedForDeviceId { get; init; }

    /// <summary>The token Elarion made; null when the device sent its own. It cannot be read again.</summary>
    public string? Token { get; init; }

    /// <summary>The device key, for <see cref="DeviceCredentialKind.Key"/>. It cannot be read again.</summary>
    public ReadOnlyMemory<byte>? Key { get; init; }

    /// <summary>Whether the chip was already another device, and is that device again.</summary>
    public bool Adopted => !string.Equals(Device.Id, IssuedForDeviceId, StringComparison.Ordinal);

    /// <summary>Names the pairing without its secrets.</summary>
    public override string ToString() {
        return $"{nameof(DevicePairing)} {{ DeviceId = {Device.Id}, IssuedForDeviceId = {IssuedForDeviceId} }}";
    }
}

/// <summary>A replaced token (<see cref="IDevices.ReplaceTokenAsync"/>).</summary>
public sealed record DeviceTokenReplacement {
    /// <summary>The device.</summary>
    public required Device Device { get; init; }

    /// <summary>The token Elarion made; null when the device sent its own. It cannot be read again.</summary>
    public string? Token { get; init; }

    /// <summary>Names the device without the token.</summary>
    public override string ToString() {
        return $"{nameof(DeviceTokenReplacement)} {{ DeviceId = {Device.Id} }}";
    }
}
