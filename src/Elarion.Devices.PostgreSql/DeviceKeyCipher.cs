using System.Globalization;
using Elarion.Abstractions.Protection;
using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// How a device key rests in its row (ADR-0262): as a protected value whose purpose names the device, so a value copied
/// onto another device's row does not open.
/// </summary>
internal sealed class DeviceKeyCipher(IColumnProtector protector) {
    /// <summary>What a host without a protector is told when it starts, and when it uses the store.</summary>
    public const string MissingProtector =
        "DeviceOptions.AllowDeviceKeys is set, device keys are stored encrypted, and no IColumnProtector is registered: "
        + "reference Elarion.DataProtection and call AddElarionColumnProtection(), or register an IColumnProtector.";

    /// <summary>The root of the purpose a key is protected for.</summary>
    public const string PurposePrefix = "elarion.devices.key";

    /// <summary>The text of the protected value that holds <paramref name="key"/> for the device.</summary>
    public string Protect(string deviceId, ReadOnlySpan<byte> key) {
        return protector.Protect(Purpose(deviceId), Convert.ToBase64String(key)).Stored;
    }

    /// <summary>The key <paramref name="row"/> holds, and whether the row must be written again.</summary>
    /// <exception cref="ColumnProtectionException">The stored value does not open for this device.</exception>
    public OpenedDeviceKey Open(DeviceKeyRow row) {
        // Only an older node leaves a key in the clear beside a protected one, so the one in the clear is newer.
        if (row.Key is { } clear) return new OpenedDeviceKey(clear, true);

        try {
            // The constraint of the table rules out a row with neither.
            var value = ProtectedValue.FromStored(row.ProtectedKey!);
            var opened = protector.Unprotect(Purpose(row.DeviceId), value);
            return new OpenedDeviceKey(Convert.FromBase64String(opened.Plaintext), opened.RequiresReprotection);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException) {
            // Neither the text nor the inner message goes into the error: what is in the column may be anything.
            throw new ColumnProtectionException("A stored device key is damaged: it is not a protected key.");
        }
    }

    /// <summary>
    /// Writes <paramref name="key"/>, read from <paramref name="row"/>, back encrypted under the current key, unless the
    /// row changed since: a key that pairing stored in the meantime stays.
    /// </summary>
    /// <returns>Whether the row was written.</returns>
    public async ValueTask<bool> RewriteAsync(ISqlStatementSession session, DeviceKeyRow row, ReadOnlyMemory<byte> key,
        CancellationToken cancellationToken) {
        var protectedKey = Protect(row.DeviceId, key.Span);
        var written = await session.ExecuteAsync(
                $"""
                 UPDATE {DeviceKeyRow.Table} SET protected_key = {protectedKey}, key = NULL
                 WHERE device_id = {row.DeviceId} AND key IS NOT DISTINCT FROM {row.Key}
                   AND protected_key IS NOT DISTINCT FROM {row.ProtectedKey}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return written > 0;
    }

    private static string Purpose(string deviceId) {
        return string.Create(CultureInfo.InvariantCulture, $"{PurposePrefix}/{deviceId}");
    }
}

/// <summary>A device key read from its row.</summary>
/// <param name="Key">The key.</param>
/// <param name="NeedsRewrite">Whether the row holds it in the clear, or under a key of the key ring that is not the current one.</param>
internal readonly record struct OpenedDeviceKey(byte[] Key, bool NeedsRewrite);
