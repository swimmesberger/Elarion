using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Stores;

namespace Elarion.Devices;

/// <summary>
/// Checks what a device signs in with. The authentication scheme of <c>Elarion.Devices.AspNetCore</c> and
/// <see cref="HmacChallengeVerifier"/> ask it; a store of an application's own implements it beside <see cref="IDevices"/>.
/// </summary>
/// <remarks>
/// Every call reads the device's row, outside any unit of work and without a cache, so that a block holds at once. On a host with several
/// stores a device whose store is closed cannot be judged: each call then throws <see cref="StoreClosedException"/>, which means that the
/// device is to come back later.
/// </remarks>
[UsesCapability(ElarionCapability.Devices)]
public interface IDeviceCredentials {
    /// <summary>
    /// The device a token belongs to, or <see langword="null"/> when the device is unknown, not paired or retired, or the
    /// token is wrong. The first use of a replacement token ends the token before it.
    /// </summary>
    ValueTask<DeviceTokenMatch?> VerifyTokenAsync(string deviceId, string token,
        CancellationToken cancellationToken = default);

    /// <summary>The key of an active device, or <see langword="null"/> for any other device or one without a key.</summary>
    /// <exception cref="InvalidOperationException">The host does not allow device keys.</exception>
    ValueTask<DeviceKeyMatch?> FindKeyAsync(string deviceId, CancellationToken cancellationToken = default);
}

/// <summary>Who a device is, as its principal says it (<see cref="DevicePrincipal"/>).</summary>
public sealed record DeviceIdentity {
    /// <summary>The device's id.</summary>
    public required string Id { get; init; }

    /// <summary>The device's kind.</summary>
    public required string Kind { get; init; }

    /// <summary>The device's name.</summary>
    public required string Name { get; init; }

    /// <summary>The key of the store the device is in; null on a host with one database.</summary>
    public string? Store { get; init; }

    /// <summary>
    /// How often the device was paired. A connection opened with an earlier pairing ends when the device is paired again.
    /// </summary>
    public int Generation { get; init; }
}

/// <summary>A device whose token was right.</summary>
public sealed record DeviceTokenMatch {
    /// <summary>The device.</summary>
    public required DeviceIdentity Device { get; init; }

    /// <summary>Whether the device is blocked: it proved who it is and may not come in.</summary>
    public required bool IsBlocked { get; init; }
}

/// <summary>A device and the key it signs in with.</summary>
public sealed record DeviceKeyMatch {
    /// <summary>The device.</summary>
    public required DeviceIdentity Device { get; init; }

    /// <summary>The key.</summary>
    public required ReadOnlyMemory<byte> Key { get; init; }

    /// <summary>Names the device without its key.</summary>
    public override string ToString() {
        return $"{nameof(DeviceKeyMatch)} {{ DeviceId = {Device.Id} }}";
    }
}
