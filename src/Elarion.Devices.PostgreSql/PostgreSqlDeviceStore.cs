using Elarion.Abstractions.Coordination;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The devices on the scope's catalog session (ADR-0160, ADR-0269): inside a unit of work every statement is part of it;
/// without one, and always under a store per tenant, where the catalog is a database of its own, each call opens a
/// transaction and commits it.
/// </summary>
internal sealed class PostgreSqlDeviceStore(
    ISqlCatalogSession session,
    ISqlCatalogDatabase database,
    DeviceKeyCiphers ciphers,
    DeviceChangeNotice notice,
    ILogger<PostgreSqlDeviceStore> logger) : IDeviceStore {
    /// <summary>The text of the lock on one hardware id of one tenant.</summary>
    internal static string HardwareLockKey(string? tenant, string hardwareId) {
        // The length keeps two pairs of a tenant and an id from having one text.
        return AdvisoryLockKey.FrameworkText(AdvisoryLockKey.Scopes.DeviceHardware,
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{tenant?.Length ?? 0}:{tenant}:{hardwareId}"));
    }

    /// <inheritdoc />
    public async ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) {
        return await FindAsync(session, deviceId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DeviceEntry>> ListAsync(DeviceQuery query, string? tenant, int limit,
        CancellationToken cancellationToken) {
        var where = new SqlWhere();
        if (tenant is not null) where.And($"tenant_id = {tenant}");
        if (query.Kind is { } kind) where.And($"kind = {kind}");
        if (query.State is { } state) where.And($"state = {(short)state}");
        if (query.After is { } after) where.And($"device_id > {after}");
        var rows = await session.QueryAsync<DeviceRow>(
                $"{DeviceRow.Select} {where} ORDER BY device_id LIMIT {limit}", cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToEntry()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<IDeviceWork> BeginAsync(CancellationToken cancellationToken) {
        if (session.CurrentTransaction is not null) return new Work(session, null, ciphers, notice);

        var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        return new Work(transaction, transaction, ciphers, notice);
    }

    /// <inheritdoc />
    public async ValueTask RecordRefusalAsync(string deviceId, string knownDeviceId, DateTimeOffset at,
        CancellationToken cancellationToken) {
        try {
            await using var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            // The caller's own unit of work may have locked the device, and it waits for this call.
            await transaction.ExecuteAsync($"SET LOCAL lock_timeout = '1s'", cancellationToken).ConfigureAwait(false);
            await transaction.ExecuteAsync(
                    $"""
                     UPDATE {DeviceRow.Table} SET refused_at = {at}, refused_for = {knownDeviceId}
                     WHERE device_id = {deviceId}
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            logger.LogWarning(ex,
                "A chip was refused as device {DeviceId} because it is device {KnownDeviceId}, and the device could not be "
                + "marked with it.", deviceId, knownDeviceId);
        }
    }

    private static async ValueTask<DeviceEntry?> FindAsync(ISqlStatementSession on, string deviceId,
        CancellationToken cancellationToken) {
        return (await on.FindAsync(DeviceRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false))?.ToEntry();
    }

    private sealed class Work(ISqlStatementSession on, ISqlTransaction? own, DeviceKeyCiphers ciphers,
        DeviceChangeNotice notice) : IDeviceWork {
        // Changed in the transaction of this work; those in the caller's are the notice's to keep.
        private readonly List<string> _changed = [];

        /// <inheritdoc />
        public async ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) {
            return await PostgreSqlDeviceStore.FindAsync(on, deviceId, cancellationToken).ConfigureAwait(false)
                   ?? (await LockAsync([deviceId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(deviceId);
        }

        /// <inheritdoc />
        public async ValueTask<IReadOnlyDictionary<string, DeviceEntry>> LockAsync(IReadOnlyCollection<string> deviceIds,
            CancellationToken cancellationToken) {
            var ids = deviceIds.ToArray();
            var rows = await LockRowsAsync(ids, cancellationToken).ConfigureAwait(false);
            if (rows.Count < ids.Length) {
                foreach (var id in ids.Except(rows.Select(static row => row.DeviceId), StringComparer.Ordinal)) {
                    await DeviceAdoption.AdoptPairedAsync(on, id, cancellationToken).ConfigureAwait(false);
                    await DeviceAdoption.AdoptIssuedAsync(on, id, cancellationToken).ConfigureAwait(false);
                }

                rows = await LockRowsAsync(ids, cancellationToken).ConfigureAwait(false);
            }

            return rows.ToDictionary(static row => row.DeviceId, static row => row.ToEntry(), StringComparer.Ordinal);
        }

        /// <inheritdoc />
        public async ValueTask<DeviceEntry?> LockHardwareAsync(string? tenant, string hardwareId,
            CancellationToken cancellationToken) {
            var key = HardwareLockKey(tenant, hardwareId);
            await on.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken)
                .ConfigureAwait(false);
            var tenantOrNone = tenant ?? "";
            var row = await on.QueryFirstOrDefaultAsync<DeviceRow>(
                    $"""
                     {DeviceRow.Select} WHERE COALESCE(tenant_id, '') = {tenantOrNone} AND hardware_id = {hardwareId}
                     AND state <> 3
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            return row?.ToEntry();
        }

        /// <inheritdoc />
        public async ValueTask<bool> InsertAsync(DeviceEntry device, CancellationToken cancellationToken) {
            return (await on.InsertOrGetAsync(DeviceRow.From(device), cancellationToken).ConfigureAwait(false)).Inserted;
        }

        /// <inheritdoc />
        public async ValueTask UpdateAsync(DeviceEntry device, CancellationToken cancellationToken) {
            await on.OverwriteAsync(DeviceRow.From(device), cancellationToken).ConfigureAwait(false);
            // A device that was never paired has no connection to end.
            if (device.State == DeviceState.Pending) return;
            if (own is null) notice.SendAfterCommit((ISqlSessionEnlistment)on, device.Id);
            else _changed.Add(device.Id);
        }

        /// <inheritdoc />
        public async ValueTask DeleteAsync(string deviceId, CancellationToken cancellationToken) {
            await on.DeleteAsync(DeviceRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async ValueTask<DeviceCodeEntry?> FindCodeAsync(string codeHash, CancellationToken cancellationToken) {
            return (await on.FindAsync(DevicePairingCodeRow.ByKey(codeHash), cancellationToken).ConfigureAwait(false))
                ?.ToEntry();
        }

        /// <inheritdoc />
        public async ValueTask<DeviceCodeEntry?> LockCodeAsync(string codeHash, CancellationToken cancellationToken) {
            return (await on.FindAsync(DevicePairingCodeRow.ByKey(codeHash), RowLockMode.Update, cancellationToken)
                .ConfigureAwait(false))?.ToEntry();
        }

        /// <inheritdoc />
        public async ValueTask<bool> InsertCodeAsync(DeviceCodeEntry code, CancellationToken cancellationToken) {
            return (await on.InsertOrGetAsync(DevicePairingCodeRow.From(code), cancellationToken).ConfigureAwait(false))
                .Inserted;
        }

        /// <inheritdoc />
        public async ValueTask UseCodeAsync(DeviceCodeEntry code, CancellationToken cancellationToken) {
            await on.OverwriteAsync(DevicePairingCodeRow.From(code), cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async ValueTask<int> DeleteCodesAsync(string deviceId, string? exceptHash, DateTimeOffset now,
            CancellationToken cancellationToken) {
            var kept = exceptHash ?? "";
            var expiries = await on.QueryValuesAsync<DateTimeOffset>(
                    $"""
                     DELETE FROM {DevicePairingCodeRow.Table}
                     WHERE (device_id = {deviceId} OR paired_device_id = {deviceId}) AND code_hash <> {kept}
                     RETURNING expires_on_utc
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            return expiries.Count(expiry => expiry > now);
        }

        /// <inheritdoc />
        public async ValueTask DeleteExpiredCodesAsync(DateTimeOffset now, int limit,
            CancellationToken cancellationToken) {
            // SKIP LOCKED: these rows belong to other devices, and a clean-up must not wait for their pairing.
            await on.ExecuteAsync(
                    $"""
                     DELETE FROM {DevicePairingCodeRow.Table} WHERE code_hash IN (
                         SELECT code_hash FROM {DevicePairingCodeRow.Table}
                         WHERE expires_on_utc <= {now} AND (repeat_until IS NULL OR repeat_until <= {now})
                         LIMIT {limit} FOR UPDATE SKIP LOCKED)
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async ValueTask PutKeyAsync(string deviceId, ReadOnlyMemory<byte> key, DateTimeOffset now,
            CancellationToken cancellationToken) {
            var protectedKey = ciphers.Cipher.Protect(deviceId, key.Span);
            await on.ExecuteAsync(
                    $"""
                     INSERT INTO {DeviceKeyRow.Table} (device_id, protected_key, created_on_utc)
                     VALUES ({deviceId}, {protectedKey}, {now})
                     ON CONFLICT (device_id) DO UPDATE
                     SET protected_key = EXCLUDED.protected_key, key = NULL, created_on_utc = EXCLUDED.created_on_utc
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async ValueTask DeleteKeyAsync(string deviceId, CancellationToken cancellationToken) {
            await on.DeleteAsync(DeviceKeyRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async ValueTask CommitAsync(CancellationToken cancellationToken) {
            if (own is null) return;
            await own.CommitAsync(cancellationToken).ConfigureAwait(false);
            notice.Send(_changed);
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync() {
            // Without a commit it rolls back; the caller's session is the caller's.
            return own?.DisposeAsync() ?? ValueTask.CompletedTask;
        }

        private Task<List<DeviceRow>> LockRowsAsync(string[] ids, CancellationToken cancellationToken) {
            return on.QueryAsync<DeviceRow>(
                $"{DeviceRow.Select} WHERE device_id = ANY({SqlArray.Of(ids)}) ORDER BY device_id FOR UPDATE", cancellationToken);
        }
    }
}
