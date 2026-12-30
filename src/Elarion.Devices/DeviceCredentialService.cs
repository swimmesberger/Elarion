using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Elarion.Devices;

/// <summary>The rules of <see cref="IDeviceCredentials"/>, over the rows of an <see cref="IDeviceCredentialStore"/>.</summary>
internal sealed class DeviceCredentialService(
    IDeviceCredentialStore store,
    DeviceOptions options,
    DeviceContacts contacts) : IDeviceCredentials {
    /// <inheritdoc />
    public async ValueTask<DeviceTokenMatch?> VerifyTokenAsync(string deviceId, string token,
        CancellationToken cancellationToken = default) {
        if (!DeviceIds.IsWellFormed(deviceId) || !DeviceToken.IsWellFormed(token)) return null;

        var hash = DeviceToken.Hash(token);
        var found = await store.FindAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (found?.Device is not { State: DeviceState.Active or DeviceState.Blocked, TokenHash: { } current } device) return null;

        var isCurrent = SameHash(hash, current);
        var isNext = device.NextTokenHash is { } next && SameHash(hash, next);
        if (!isCurrent && !isNext) return null;

        var blocked = device.State == DeviceState.Blocked;
        // The first use of the new token ends the old one; a blocked device did not get in, so it did not use it.
        if (isNext && !blocked) await store.PromoteTokenAsync(deviceId, hash, cancellationToken).ConfigureAwait(false);
        if (!blocked) contacts.Heard(deviceId);
        return new DeviceTokenMatch { Device = device.ToIdentity(found.Store), IsBlocked = blocked };
    }

    /// <inheritdoc />
    public async ValueTask<DeviceKeyMatch?> FindKeyAsync(string deviceId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        if (!options.AllowDeviceKeys) throw new InvalidOperationException(DeviceOptions.DeviceKeysNotAllowed);

        return await store.FindKeyAsync(deviceId, cancellationToken).ConfigureAwait(false) is
            var (found, key) && found.Device.State == DeviceState.Active
            ? new DeviceKeyMatch { Device = found.Device.ToIdentity(found.Store), Key = key }
            : null;
    }

    /// <summary>Compares two hashes in a time that does not depend on where they differ.</summary>
    internal static bool SameHash(string left, string right) {
        return CryptographicOperations.FixedTimeEquals(
            MemoryMarshal.AsBytes(left.AsSpan()), MemoryMarshal.AsBytes(right.AsSpan()));
    }
}
