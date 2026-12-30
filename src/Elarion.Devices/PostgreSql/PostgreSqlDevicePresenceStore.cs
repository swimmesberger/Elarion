using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Stores;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Contacts, the offline mark and the purge on the catalog (spec 0120, ADR-0270). Many contacts are one statement; a device
/// that is marked, or whose mark is cleared, gets a transaction with the others of its tenant, in which its history entry
/// and its event are written.
/// </summary>
/// <remarks>
/// Under a store per tenant the event is written in the tenant's store and the mark in the catalog. The device's row stays
/// locked in between and the event commits first, so a crash can repeat it and never lose it.
/// <para>A history entry needs the row of its device as well, which handlers lock before the status. So both rows are locked
/// here before anything is written, and a device somebody holds is left for the next round: waiting for one would hold up the
/// others, or end in a deadlock.</para>
/// </remarks>
internal sealed class PostgreSqlDevicePresenceStore(
    IServiceScopeFactory scopeFactory,
    ISqlOwnStoreDatabase database,
    DeviceKinds kinds,
    DeviceChangeFeed feed,
    ILogger<PostgreSqlDevicePresenceStore> logger,
    IStoreLoop? stores = null) : IDevicePresenceStore {
    // What one purge deletes in one statement, so that none holds its locks for long.
    private const int PurgeBatch = 5000;

    /// <inheritdoc />
    public async ValueTask<IReadOnlySet<string>> WriteContactsAsync(IReadOnlyCollection<DeviceContact> contacts,
        CancellationToken cancellationToken) {
        var ids = SqlArray.Of(contacts.Select(static contact => contact.DeviceId));
        var times = SqlArray.Of(contacts.Select(static contact => contact.At));
        List<DeviceTenantRow> left;
        await using (var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false)) {
            // A row a handler holds is left out, not waited for: one slow handler must not keep the others' contacts. A new
            // row is added under a lock on its device, which a handler that adds one holds as well.
            left = await session.QueryAsync<DeviceTenantRow>(
                    $"""
                     WITH heard AS (SELECT * FROM unnest({ids}, {times}) AS h (device_id, at)),
                     present AS (
                         SELECT s.device_id, (s.last_seen_at IS NULL OR s.last_seen_at < s.watched_from)
                             AND (s.watched_from IS NULL OR h.at >= s.watched_from) AS first
                         FROM {DeviceStatusRow.Table} s JOIN heard h ON h.device_id = s.device_id
                         WHERE s.offline_since IS NULL ORDER BY s.device_id FOR UPDATE OF s SKIP LOCKED),
                     updated AS (
                         UPDATE {DeviceStatusRow.Table} s SET last_seen_at = GREATEST(s.last_seen_at, h.at)
                         FROM present p JOIN heard h ON h.device_id = p.device_id
                         WHERE s.device_id = p.device_id RETURNING s.device_id, p.first),
                     missing AS (
                         SELECT d.device_id FROM {DeviceRow.Table} d JOIN heard h ON h.device_id = d.device_id
                         WHERE NOT EXISTS (SELECT 1 FROM {DeviceStatusRow.Table} s WHERE s.device_id = d.device_id)
                         ORDER BY d.device_id FOR KEY SHARE OF d SKIP LOCKED),
                     added AS (
                         INSERT INTO {DeviceStatusRow.Table} (device_id, last_seen_at)
                         SELECT m.device_id, h.at FROM missing m JOIN heard h ON h.device_id = m.device_id
                         ON CONFLICT (device_id) DO NOTHING RETURNING device_id, true AS first),
                     written AS (SELECT device_id, first FROM updated UNION ALL SELECT device_id, first FROM added)
                     SELECT d.device_id, d.tenant_id, COALESCE(s.offline_since IS NOT NULL, false) AS marked,
                         COALESCE(w.first, false) AS first, d.kind, d.state
                     FROM {DeviceRow.Table} d JOIN heard h ON h.device_id = d.device_id
                     LEFT JOIN {DeviceStatusRow.Table} s ON s.device_id = d.device_id
                     LEFT JOIN written w ON w.device_id = d.device_id
                     WHERE w.device_id IS NULL OR w.first
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // Nobody could tell whether it is there, and now it is.
        foreach (var row in left)
            if (row is { First: true, State: (short)DeviceState.Active } && kinds.HasLimit(row.Kind))
                feed.Changed(new DeviceChange(row.DeviceId, DeviceState.Active, DevicePresence.Online, row.TenantId));
        var skipped = left.Where(static row => row is { Marked: false, First: false }).Select(static row => row.DeviceId)
            .ToHashSet(StringComparer.Ordinal);
        var back = left.Where(static row => row.Marked).ToArray();
        if (back.Length == 0) return skipped;

        var at = contacts.ToDictionary(static contact => contact.DeviceId, static contact => contact.At,
            StringComparer.Ordinal);
        skipped.UnionWith(back.Select(static row => row.DeviceId));
        await InTenantsAsync(back.Select(static row => (row.DeviceId, row.TenantId)), async (session, mine, publish, token) => {
            var written = await ReturnAsync(session, mine, at, publish, token).ConfigureAwait(false);
            lock (skipped) {
                foreach (var device in written) skipped.Remove(device.DeviceId);
            }

            return written.Where(static device => device.OfflineSince is not null)
                .Select(static device => ChangeOf(device, DevicePresence.Online)).ToArray();
        }, cancellationToken).ConfigureAwait(false);
        return skipped;
    }

    /// <inheritdoc />
    public async ValueTask MarkSilentAsync(IReadOnlyCollection<DeviceSilenceLimit> limits, DateTimeOffset now,
        Func<IReadOnlyList<SilentDevice>, CancellationToken, ValueTask<IReadOnlySet<string>>>? confirm, CancellationToken cancellationToken) {
        var kindNames = limits.Select(static limit => limit.Kind).ToArray();
        var before = limits.Select(limit => now - limit.OfflineAfter).ToArray();
        List<SilentDeviceRow> due;
        await using (var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false)) {
            due = await session.QueryAsync<SilentDeviceRow>(
                    $"""
                     SELECT d.device_id, d.tenant_id, d.kind, s.last_seen_at, s.watched_from
                     FROM {DeviceStatusRow.Table} s
                     JOIN {DeviceRow.Table} d ON d.device_id = s.device_id
                     JOIN unnest({SqlArray.Of(kindNames)}, {SqlArray.Of(before)}) AS k (kind, before) ON k.kind = d.kind
                     WHERE d.state = 1 AND s.offline_since IS NULL AND s.last_seen_at IS NOT NULL
                     AND GREATEST(s.last_seen_at, s.watched_from) < k.before
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (due.Count > 0 && confirm is not null) {
            var confirmed = await confirm([
                .. due.Select(static row => new SilentDevice(row.DeviceId, row.Kind, row.LastSeenAt, row.WatchedFrom))
            ], cancellationToken).ConfigureAwait(false);
            due.RemoveAll(row => !confirmed.Contains(row.DeviceId));
        }

        if (due.Count == 0) return;
        await InTenantsAsync(due.Select(static row => (row.DeviceId, row.TenantId)), async (session, mine, publish, token) => {
            var marked = await session.QueryAsync<DevicePresenceChange>(
                    $"""
                     WITH silent AS (
                         SELECT s.device_id FROM {DeviceStatusRow.Table} s JOIN {DeviceRow.Table} d ON d.device_id = s.device_id
                         JOIN unnest({SqlArray.Of(kindNames)}, {SqlArray.Of(before)}) AS k (kind, before) ON k.kind = d.kind
                         WHERE s.device_id = ANY({SqlArray.Of(mine)}) AND d.state = 1 AND s.offline_since IS NULL
                         AND s.last_seen_at IS NOT NULL AND GREATEST(s.last_seen_at, s.watched_from) < k.before
                         ORDER BY s.device_id FOR UPDATE OF s SKIP LOCKED FOR KEY SHARE OF d SKIP LOCKED)
                     UPDATE {DeviceStatusRow.Table} s SET offline_since = {now}
                     FROM silent, {DeviceRow.Table} d
                     WHERE s.device_id = silent.device_id AND d.device_id = s.device_id
                     RETURNING d.device_id, d.kind, d.name, d.tenant_id, s.last_seen_at, s.offline_since
                     """,
                    token)
                .ConfigureAwait(false);
            if (marked.Count == 0) return [];

            await DeviceHistoryRows.AddAsync(session, marked.Select(device => new DeviceHistoryDraft {
                DeviceId = device.DeviceId, Kind = DeviceHistoryKinds.WentOffline, At = now
            }).ToArray(), token).ConfigureAwait(false);
            await publish(async bus => {
                foreach (var device in marked)
                    await bus.PublishAsync(new DeviceWentOffline {
                        DeviceId = device.DeviceId, Kind = device.Kind, Name = device.Name, LastSeenAt = device.LastSeenAt
                    }, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            return marked.Select(static device => ChangeOf(device, DevicePresence.Offline)).ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DeleteHistoryAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        int deleted;
        do
            deleted = await session.ExecuteAsync(
                    $"""
                     DELETE FROM {DeviceHistoryRow.Table} WHERE id IN (
                         SELECT id FROM {DeviceHistoryRow.Table} WHERE at < {before} LIMIT {PurgeBatch} FOR UPDATE SKIP LOCKED)
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        while (deleted == PurgeBatch);
    }

    private static DeviceChange ChangeOf(DevicePresenceChange device, DevicePresence presence) {
        return new DeviceChange(device.DeviceId, DeviceState.Active, presence, device.TenantId);
    }

    // Clears the marks, with their entries and events, and answers the devices whose contact is written; those that came back
    // have the time since when they were offline.
    private static async ValueTask<IReadOnlyCollection<DevicePresenceChange>> ReturnAsync(ISqlStatementSession session, string[] mine,
        Dictionary<string, DateTimeOffset> heard, Func<Func<IIntegrationEventBus, Task>, Task> publish,
        CancellationToken cancellationToken) {
        var times = mine.Select(deviceId => heard[deviceId]).ToArray();
        var margin = DevicePresenceService.Margin;
        // A contact from before the mark that was written late is no return: the device was judged silent since.
        var written = await session.QueryAsync<DevicePresenceChange>(
                $"""
                 WITH was AS (
                     SELECT s.device_id, s.offline_since, h.at FROM {DeviceStatusRow.Table} s
                     JOIN {DeviceRow.Table} d ON d.device_id = s.device_id
                     JOIN unnest({SqlArray.Of(mine)}, {SqlArray.Of(times)}) AS h (device_id, at) ON h.device_id = s.device_id
                     ORDER BY s.device_id FOR UPDATE OF s SKIP LOCKED FOR KEY SHARE OF d SKIP LOCKED)
                 UPDATE {DeviceStatusRow.Table} s SET last_seen_at = GREATEST(s.last_seen_at, was.at),
                     offline_since = CASE WHEN was.at > was.offline_since - {margin} THEN NULL ELSE s.offline_since END
                 FROM was, {DeviceRow.Table} d
                 WHERE s.device_id = was.device_id AND d.device_id = s.device_id
                 RETURNING d.device_id, d.kind, d.name, d.tenant_id, s.last_seen_at,
                     CASE WHEN s.offline_since IS NULL THEN was.offline_since END AS offline_since
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        var back = written.Where(static device => device.OfflineSince is not null).ToArray();
        if (back.Length > 0) {
            await DeviceHistoryRows.AddAsync(session, back.Select(static device => new DeviceHistoryDraft {
                DeviceId = device.DeviceId, Kind = DeviceHistoryKinds.CameBack, At = device.LastSeenAt
            }).ToArray(), cancellationToken).ConfigureAwait(false);
            await publish(async bus => {
                foreach (var device in back)
                    await bus.PublishAsync(new DeviceCameBack {
                        DeviceId = device.DeviceId, Kind = device.Kind, Name = device.Name, LastSeenAt = device.LastSeenAt,
                        OfflineSince = device.OfflineSince!.Value
                    }, cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        return written;
    }

    // Runs the work once per tenant, each in a transaction of its own. The work gets the catalog's session, its devices, and
    // a way to publish in the tenant that does nothing where nobody would receive an event.
    private async ValueTask InTenantsAsync(IEnumerable<(string DeviceId, string? TenantId)> devices, TenantWork work,
        CancellationToken cancellationToken) {
        var tenants = devices.GroupBy(static device => device.TenantId ?? "", StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Select(static device => device.DeviceId).ToArray(),
                StringComparer.Ordinal);
        if (stores is null) {
            foreach (var (tenantId, mine) in tenants) {
                await using var scope = scopeFactory.CreateAsyncScope();
                using var tenant = TenantLabel.Enter(scope.ServiceProvider, tenantId.Length == 0 ? null : tenantId);
                await using var unitOfWork = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false);
                var bus = scope.ServiceProvider.GetService<IIntegrationEventBus>();
                var changes = await work(scope.ServiceProvider.GetRequiredService<ISqlOwnStoreSession>(), mine,
                    publish => bus is null ? Task.CompletedTask : publish(bus), cancellationToken).ConfigureAwait(false);
                await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
                Announce(changes);
            }

            return;
        }

        var results = await stores.ForEachStoreAsync(async (scopes, token) => {
            await using var scope = scopes.CreateAsyncScope();
            var tenantId = scope.ServiceProvider.GetRequiredService<ITenantContext>().TenantId;
            if (tenantId is null || !tenants.TryGetValue(tenantId, out var mine)) return;

            await using var catalog = await database.BeginTransactionAsync(token).ConfigureAwait(false);
            var changes = await work(catalog, mine, async publish => {
                if (scope.ServiceProvider.GetService<IIntegrationEventBus>() is not { } bus) return;
                await using var unitOfWork = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, token).ConfigureAwait(false);
                await publish(bus).ConfigureAwait(false);
                await unitOfWork.CommitAsync(token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            await catalog.CommitAsync(token).ConfigureAwait(false);
            Announce(changes);
        }, cancellationToken).ConfigureAwait(false);
        foreach (var result in results) {
            if (result.Error is { } error)
                logger.LogWarning(error, "The presence of devices of tenant {TenantId} could not be written; it is tried again.",
                    result.Store);
            tenants.Remove(result.Store);
        }

        // The devices of no tenant, and of a tenant that is not active: nobody there consumes an event.
        if (tenants.Count == 0) return;
        await using var rest = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var others = await work(rest, tenants.Values.SelectMany(static mine => mine).ToArray(), static _ => Task.CompletedTask,
            cancellationToken).ConfigureAwait(false);
        await rest.CommitAsync(cancellationToken).ConfigureAwait(false);
        Announce(others);
    }

    private void Announce(IEnumerable<DeviceChange> changes) {
        foreach (var change in changes) feed.Changed(change);
    }

    // Answers the changes to announce once its transaction committed.
    private delegate Task<IReadOnlyList<DeviceChange>> TenantWork(ISqlStatementSession session, string[] deviceIds,
        Func<Func<IIntegrationEventBus, Task>, Task> publish, CancellationToken cancellationToken);
}
