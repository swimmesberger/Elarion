using System.Security.Cryptography;
using Elarion.Abstractions.Protection;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The cipher of the host's device keys, made when the first key is written or read: a host that allows no device keys
/// needs no <see cref="IColumnProtector"/>.
/// </summary>
internal sealed class DeviceKeyCiphers(DeviceOptions options, TimeProvider timeProvider, IColumnProtector? protector = null) {
    // As long as the ids Elarion makes, so its purpose costs the same.
    private static readonly string DecoyDeviceId = Guid.Empty.ToString();

    private readonly DeviceKeyCipher? _cipher = protector is null ? null : new DeviceKeyCipher(protector);
    private DeviceKeyRow? _decoy;

    /// <summary>The cipher.</summary>
    /// <exception cref="ColumnProtectionException">No <see cref="IColumnProtector"/> is registered.</exception>
    public DeviceKeyCipher Cipher => _cipher ?? throw new ColumnProtectionException(DeviceKeyCipher.MissingProtector);

    /// <summary>
    /// Opens a key that belongs to nobody, so an unknown id costs the decryption a known one costs and timing does not tell
    /// which ids exist.
    /// </summary>
    public void OpenDecoy() {
        // Two callers may both make one, and either will do. A key ring that fails once is asked again.
        _decoy ??= new DeviceKeyRow {
            DeviceId = DecoyDeviceId,
            ProtectedKey = Cipher.Protect(DecoyDeviceId, RandomNumberGenerator.GetBytes(options.KeySizeBytes)),
            CreatedOnUtc = timeProvider.GetUtcNow()
        };
        _ = Cipher.Open(_decoy);
    }
}
