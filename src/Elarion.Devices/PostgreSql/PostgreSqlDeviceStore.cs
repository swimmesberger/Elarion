using System.Globalization;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The devices on the scope's catalog session (ADR-0160, ADR-0269): inside a unit of work every statement is part of it;
/// without one, and always under a store per tenant, where the catalog is a database of its own, each call opens a
/// transaction on that session and commits it. A second connection is taken only to record a refusal beside the caller's
/// unit of work.
/// </summary>
internal sealed class PostgreSqlDeviceStore(
    ISqlOwnStoreSession session,
    ISqlOwnStoreDatabase database,
    DeviceKeyCiphers ciphers,
    DeviceKinds kinds,
    DeviceChangeNotice notice,
    ILogger<PostgreSqlDeviceStore> logger) : IDeviceStore {
    // The caller's own unit of work may have locked the device, and it waits for the refusal to be recorded.
    private static readonly TimeSpan RefusalLockTimeout = TimeSpan.FromSeconds(1);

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
    public async ValueTask<IReadOnlyCollection<DeviceEntry>> FindManyAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken) {
        var rows = await session.QueryAsync<DeviceRow>(
                $"{DeviceRow.Select} WHERE device_id = ANY({SqlArray.Of(deviceIds)})", cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToEntry()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DeviceEntry>> ListAsync(DeviceQuery query, string? tenant, int limit,
        CancellationToken cancellationToken) {
        var where = new SqlWhere();
        if (tenant is not null) where.And($"d.tenant_id = {tenant}");
        if (query.Kind is { } kind) where.And($"d.kind = {kind}");
        if (query.State is { } state) where.And($"d.state = {(short)state}");
        if (query.After is { } after) where.And($"d.device_id > {after}");
        if (query.SoftwareVersion is { } version) where.And($"s.software_version = {version}");
        if (query.Search is { } search) {
            var pattern = $"%{search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal)}%";
            where.And($"(d.name ILIKE {pattern} OR d.device_id ILIKE {pattern} OR d.hardware_id ILIKE {pattern})");
        }

        if (query.Presence is { } presence) {
            // The words of DeviceKinds.PresenceOf.
            var judged = SqlArray.Of(kinds.LimitedKinds);
            where.And(presence switch {
                DevicePresence.Offline => new SqlStatement(
                    $"d.state = 1 AND d.kind = ANY({judged}) AND s.offline_since IS NOT NULL"),
                DevicePresence.Online => new SqlStatement(
                    $"""
                     d.state = 1 AND d.kind = ANY({judged}) AND s.offline_since IS NULL AND s.last_seen_at IS NOT NULL
                     AND (s.watched_from IS NULL OR s.last_seen_at >= s.watched_from)
                     """),
                _ => new SqlStatement(
                    $"""
                     (d.state <> 1 OR d.kind <> ALL({judged}) OR (s.offline_since IS NULL
                      AND (s.last_seen_at IS NULL OR s.last_seen_at < s.watched_from)))
                     """)
            });
        }

        var rows = await session.QueryAsync<DeviceView>(
                $"{DeviceView.Joined} {where} ORDER BY d.device_id LIMIT {limit}", cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToEntry()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<(string Json, DateTimeOffset At)?> FindStatusAsync(string deviceId,
        CancellationToken cancellationToken) {
        var row = await session.QueryFirstOrDefaultAsync<DeviceStatusDocumentRow>(
                $"{DeviceStatusDocumentRow.Select} WHERE device_id = {deviceId} AND status IS NOT NULL", cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : (row.Status, row.StatusAt);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DeviceHistoryEntry>> ListHistoryAsync(string deviceId, long? before, int limit,
        CancellationToken cancellationToken) {
        var end = before ?? long.MaxValue;
        var rows = await session.QueryAsync<DeviceHistoryRow>(
                $"{DeviceHistoryRow.Select} WHERE device_id = {deviceId} AND id < {end} ORDER BY id DESC LIMIT {limit}",
                cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToEntry()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<IDeviceWork> BeginAsync(CancellationToken cancellationToken) {
        // On the session and not on a connection of its own: a scope that holds one connection and waits for another stops
        // the host once as many of them run as the pool has connections.
        var own = session.CurrentTransaction is null
            ? await ((IUnitOfWork)session).BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false)
            : null;
        return new Work(session, own, ciphers, notice);
    }

    /// <inheritdoc />
    public async ValueTask RecordRefusalAsync(string deviceId, string knownDeviceId, DateTimeOffset at,
        CancellationToken cancellationToken) {
        try {
            DeviceEntry? refused;
            if (session.CurrentTransaction is null) {
                await using var own = await ((IUnitOfWork)session)
                    .BeginAsync(new UnitOfWorkOptions { LockTimeout = RefusalLockTimeout }, cancellationToken)
                    .ConfigureAwait(false);
                refused = await MarkRefusedAsync(session, deviceId, knownDeviceId, at, cancellationToken).ConfigureAwait(false);
                await own.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else {
                // Beside the caller's unit of work, which may roll back because of the refusal.
                await using var beside = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await beside.ExecuteAsync(
                    $"SELECT set_config('lock_timeout', {RefusalLockTimeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}, true)",
                    cancellationToken).ConfigureAwait(false);
                refused = await MarkRefusedAsync(beside, deviceId, knownDeviceId, at, cancellationToken).ConfigureAwait(false);
                await beside.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (refused is not null) notice.Announce([DeviceChange.Of(refused, kinds)]);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            logger.LogWarning(ex,
                "A chip was refused as device {DeviceId} because it is device {KnownDeviceId}, and the device could not be "
                + "marked with it.", deviceId, knownDeviceId);
        }
    }

    private static async ValueTask<DeviceEntry?> MarkRefusedAsync(ISqlStatementSession on, string deviceId, string knownDeviceId,
        DateTimeOffset at, CancellationToken cancellationToken) {
        var marked = await on.ExecuteAsync(
                $"""
                 UPDATE {DeviceRow.Table} SET refused_at = {at}, refused_for = {knownDeviceId}
                 WHERE device_id = {deviceId}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (marked == 0) return null;
        await DeviceHistoryRows.AddAsync(on, [
            new DeviceHistoryDraft {
                DeviceId = deviceId, Kind = DeviceHistoryKinds.Refused, At = at, Message = knownDeviceId
            }
        ], cancellationToken).ConfigureAwait(false);
        return await FindAsync(on, deviceId, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<DeviceEntry?> FindAsync(ISqlStatementSession on, string deviceId,
        CancellationToken cancellationToken) {
        return (await on.QueryFirstOrDefaultAsync<DeviceView>(
            $"{DeviceView.Joined} WHERE d.device_id = {deviceId}", cancellationToken).ConfigureAwait(false))?.ToEntry();
    }

    /// <param name="on">The session, in the caller's transaction or in <paramref name="own"/>.</param>
    /// <param name="own">The transaction this work opened, or null.</param>
    /// <param name="ciphers">Encrypts device keys.</param>
    /// <param name="notice">Tells the other nodes after the commit.</param>
    private sealed class Work(ISqlOwnStoreSession on, IUnitOfWorkScope? own, DeviceKeyCiphers ciphers,
        DeviceChangeNotice notice) : IDeviceWork {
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
            if (device.State != DeviceState.Pending) notice.SendAfterCommit((ISqlSessionEnlistment)on, device.Id);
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
        public async ValueTask<DeviceStatusEntry> LockStatusAsync(string deviceId, CancellationToken cancellationToken) {
            // Without a row nothing needs a lock: whoever adds one first locks the device, which this work has locked.
            var row = await on.FindAsync(DeviceStatusRow.ByKey(deviceId), RowLockMode.Update, cancellationToken)
                .ConfigureAwait(false);
            return row?.ToEntry() ?? new DeviceStatusEntry { DeviceId = deviceId };
        }

        /// <inheritdoc />
        public async ValueTask PutStatusAsync(DeviceStatusEntry status, string? document, DateTimeOffset now,
            CancellationToken cancellationToken) {
            DateTimeOffset? at = document is null ? null : now;
            await on.ExecuteAsync(
                    $"""
                     INSERT INTO {DeviceStatusRow.Table} AS s (device_id, last_seen_at, watched_from, offline_since,
                         software_version, hardware_model, protocol_version, started_at, restart_reason, uptime_at, status,
                         status_at)
                     VALUES ({status.DeviceId}, {status.LastSeenAt}, {status.WatchedFrom}, {status.OfflineSince},
                         {status.SoftwareVersion}, {status.HardwareModel}, {status.ProtocolVersion}, {status.StartedAt},
                         {status.RestartReason}, {status.UptimeAt}, {document}::json, {at})
                     ON CONFLICT (device_id) DO UPDATE SET last_seen_at = EXCLUDED.last_seen_at,
                         watched_from = EXCLUDED.watched_from, offline_since = EXCLUDED.offline_since,
                         software_version = EXCLUDED.software_version, hardware_model = EXCLUDED.hardware_model,
                         protocol_version = EXCLUDED.protocol_version, started_at = EXCLUDED.started_at,
                         restart_reason = EXCLUDED.restart_reason, uptime_at = EXCLUDED.uptime_at,
                         status = COALESCE(EXCLUDED.status, s.status), status_at = COALESCE(EXCLUDED.status_at, s.status_at)
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async ValueTask<IReadOnlySet<string>> FindHistoryKeysAsync(string deviceId,
            IReadOnlyCollection<string> keys, CancellationToken cancellationToken) {
            return (await on.QueryValuesAsync<string>(
                    $"""
                     SELECT entry_key FROM {DeviceHistoryRow.Table}
                     WHERE device_id = {deviceId} AND entry_key = ANY({SqlArray.Of(keys)})
                     """,
                    cancellationToken).ConfigureAwait(false))
                .ToHashSet(StringComparer.Ordinal);
        }

        /// <inheritdoc />
        public async ValueTask<IReadOnlyList<(DeviceHistorySource Source, string Kind)>> ListRecentHistoryAsync(
            string deviceId, DateTimeOffset since, int limit, CancellationToken cancellationToken) {
            // Not their messages and data, which may be megabytes.
            var rows = await on.QueryAsync<DeviceHistoryMark>(
                    $"SELECT source, kind, at FROM {DeviceHistoryRow.Table} WHERE device_id = {deviceId} ORDER BY id DESC LIMIT {limit}",
                    cancellationToken)
                .ConfigureAwait(false);
            return rows.Where(row => row.At > since)
                .Select(static row => ((DeviceHistorySource)row.Source, row.Kind)).ToArray();
        }

        /// <inheritdoc />
        public ValueTask AddHistoryAsync(IReadOnlyCollection<DeviceHistoryDraft> entries,
            CancellationToken cancellationToken) {
            return DeviceHistoryRows.AddAsync(on, entries, cancellationToken);
        }

        /// <inheritdoc />
        public void Announce(DeviceChange change) {
            notice.AnnounceAfterCommit((ISqlSessionEnlistment)on, change);
        }

        /// <inheritdoc />
        public async ValueTask CommitAsync(CancellationToken cancellationToken) {
            if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync() {
            // Without a commit it rolls back; the caller's session is the caller's.
            return own?.DisposeAsync() ?? ValueTask.CompletedTask;
        }

        private Task<List<DeviceView>> LockRowsAsync(string[] ids, CancellationToken cancellationToken) {
            return on.QueryAsync<DeviceView>(
                $"{DeviceView.Joined} WHERE d.device_id = ANY({SqlArray.Of(ids)}) ORDER BY d.device_id FOR UPDATE OF d",
                cancellationToken);
        }
    }
}
