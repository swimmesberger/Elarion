using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Makes the devices a version before spec 0111 paired, or issued a code for, rows of <c>elarion_devices</c>: all of them in
/// the migration, and one by one afterwards, because nodes of that version keep pairing during a rolling deployment.
/// </summary>
internal static class DeviceAdoption {
    // The kind and the state are the numbers and names of Device.UnassignedKind and DeviceState.
    private const string PairedDevices =
        """
        INSERT INTO elarion_devices
            (device_id, kind, name, state, kind_assigned, credential_generation, created_at, paired_at)
        SELECT device_id, 'device', device_id, 1, false, 1, created_on_utc, created_on_utc FROM elarion_device_keys
        """;

    private const string IssuedDevices =
        """
        INSERT INTO elarion_devices (device_id, kind, name, state, kind_assigned, credential_generation, created_at)
        SELECT DISTINCT ON (device_id) device_id, 'device', device_id, 0, false, 0, created_on_utc
        FROM elarion_device_pairing_codes
        """;

    /// <summary>An active device per stored key.</summary>
    public const string EveryPairedDevice = PairedDevices + " ON CONFLICT (device_id) DO NOTHING";

    /// <summary>A pending device per code of a device that has no key yet.</summary>
    public const string EveryIssuedDevice =
        IssuedDevices + " ORDER BY device_id, created_on_utc ON CONFLICT (device_id) DO NOTHING";

    /// <summary>
    /// The device whose key an older node stored: a new row, or the row it has, when that one was never paired or has a
    /// token. The older node stored the key later, because pairing with a token here deletes the key.
    /// </summary>
    public static async ValueTask AdoptPairedAsync(ISqlStatementSession session, string deviceId,
        CancellationToken cancellationToken) {
        await session.ExecuteAsync(
                $"""
                 {SqlStatement.Verbatim(PairedDevices)} WHERE device_id = {deviceId}
                 ON CONFLICT (device_id) DO UPDATE
                 SET state = 1, token_hash = NULL, next_token_hash = NULL, paired_at = EXCLUDED.paired_at,
                     credential_generation = elarion_devices.credential_generation + 1
                 WHERE elarion_devices.state = 0 OR (elarion_devices.state = 1 AND elarion_devices.token_hash IS NOT NULL)
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The device an older node issued a code for. A used code is not one of them: it may name a device that was removed
    /// when its chip was adopted.
    /// </summary>
    public static async ValueTask AdoptIssuedAsync(ISqlStatementSession session, string deviceId,
        CancellationToken cancellationToken) {
        await session.ExecuteAsync(
                $"""
                 {SqlStatement.Verbatim(IssuedDevices)} WHERE device_id = {deviceId} AND paired_device_id IS NULL
                 ORDER BY device_id, created_on_utc ON CONFLICT (device_id) DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }
}
