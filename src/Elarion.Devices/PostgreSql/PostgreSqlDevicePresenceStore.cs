using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Stores;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Contacts, the offline mark and the purge, each in the store of its devices (spec 0120, ADR-0270). Many contacts of one store
/// are one statement; the devices of a store that are marked, or whose mark is cleared, are one transaction with their history
/// entries and their events.
/// </summary>
/// <remarks>
/// <para>A history entry needs the row of its device as well, which handlers lock before the status. So both rows are locked
/// here before anything is written, and a device somebody holds is left for the next round: waiting for one would hold up the
/// others, or end in a deadlock.</para>
/// </remarks>
internal sealed class PostgreSqlDevicePresenceStore(
    DeviceStores stores,
    DeviceKinds kinds,
    DeviceChangeFeed feed) : IDevicePresenceStore {
    // What one purge deletes in one statement, so that none holds its locks for long.
    private const int PurgeBatch = 5000;

    /// <inheritdoc />
    public async ValueTask<IReadOnlySet<string>> WriteContactsAsync(IReadOnlyCollection<DeviceContact> contacts,
        CancellationToken cancellationToken) {
        var at = contacts.ToDictionary(static contact => contact.DeviceId, static contact => contact.At, StringComparer.Ordinal);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        skipped.UnionWith(await stores.ForAsync(at.Keys, async (services, mine) =>
            skipped.UnionWith(await WriteContactsAsync(services, mine, at, cancellationToken).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false));
        return skipped;
    }

    private async Task<HashSet<string>> WriteContactsAsync(IServiceProvider services, string[] deviceIds,
        Dictionary<string, DateTimeOffset> at, CancellationToken cancellationToken) {
        var ids = SqlArray.Of(deviceIds);
        var times = SqlArray.Of(deviceIds.Select(id => at[id]));
        List<DeviceContactRow> left;
        await using (var session = await services.GetRequiredService<ISqlDatabase>().OpenSessionAsync(cancellationToken).ConfigureAwait(false)) {
            // A row a handler holds is left out, not waited for: one slow handler must not keep the others' contacts. A new
            // row is added under a lock on its device, which a handler that adds one holds as well.
            left = await session.QueryAsync<DeviceContactRow>(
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
                     SELECT d.device_id, COALESCE(s.offline_since IS NOT NULL, false) AS marked,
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
                feed.Changed(new DeviceChange(row.DeviceId, DeviceState.Active, DevicePresence.Online, StoreScope.In(services).Key));
        var skipped = left.Where(static row => row is { Marked: false, First: false }).Select(static row => row.DeviceId)
            .ToHashSet(StringComparer.Ordinal);
        var back = left.Where(static row => row.Marked).ToArray();
        if (back.Length == 0) return skipped;

        skipped.UnionWith(back.Select(static row => row.DeviceId));
        var backIds = back.Select(static row => row.DeviceId).ToArray();
        await CommitAsync(services, async (session, publish, token) => {
            var written = await ReturnAsync(session, backIds, at, publish, token).ConfigureAwait(false);
            foreach (var device in written) skipped.Remove(device.DeviceId);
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
        // Asked in every store at once, and the caller's answer may write to them.
        await stores.EveryAsync((services, token) => MarkSilentAsync(services, kindNames, before, now, confirm, token),
            "Marking devices offline", cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkSilentAsync(IServiceProvider services, string[] kindNames, DateTimeOffset[] before, DateTimeOffset now,
        Func<IReadOnlyList<SilentDevice>, CancellationToken, ValueTask<IReadOnlySet<string>>>? confirm, CancellationToken cancellationToken) {
        List<SilentDeviceRow> due;
        await using (var session = await services.GetRequiredService<ISqlDatabase>().OpenSessionAsync(cancellationToken).ConfigureAwait(false)) {
            due = await session.QueryAsync<SilentDeviceRow>(
                    $"""
                     SELECT d.device_id, d.kind, s.last_seen_at, s.watched_from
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
        await CommitAsync(services, async (session, publish, token) => {
            var mine = due.Select(static row => row.DeviceId).ToArray();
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
                     RETURNING d.device_id, d.kind, d.name, s.last_seen_at, s.offline_since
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
        await stores.EveryAsync(async (services, token) => {
            await using var session = await services.GetRequiredService<ISqlDatabase>().OpenSessionAsync(token).ConfigureAwait(false);
            int deleted;
            do
                deleted = await session.ExecuteAsync(
                        $"""
                         DELETE FROM {DeviceHistoryRow.Table} WHERE id IN (
                             SELECT id FROM {DeviceHistoryRow.Table} WHERE at < {before} LIMIT {PurgeBatch} FOR UPDATE SKIP LOCKED)
                         """,
                        token)
                    .ConfigureAwait(false);
            while (deleted == PurgeBatch);
        }, "Deleting old device history", cancellationToken).ConfigureAwait(false);
    }

    private static DeviceChange ChangeOf(DevicePresenceChange device, DevicePresence presence) {
        return new DeviceChange(device.DeviceId, DeviceState.Active, presence, null);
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
                 RETURNING d.device_id, d.kind, d.name, s.last_seen_at,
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

    // One transaction in the store of the scope, with a way to publish that does nothing without a bus.
    private async Task CommitAsync(IServiceProvider services, StoreWork work, CancellationToken cancellationToken) {
        await using var unitOfWork = await services.GetRequiredService<IUnitOfWork>()
            .BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false);
        var bus = services.GetService<IIntegrationEventBus>();
        var changes = await work(services.GetRequiredService<ISqlSession>(),
            publish => bus is null ? Task.CompletedTask : publish(bus), cancellationToken).ConfigureAwait(false);
        await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        var store = StoreScope.In(services).Key;
        foreach (var change in changes) feed.Changed(change with { Store = store });
    }

    // Answers the changes to announce once its transaction committed.
    private delegate Task<IReadOnlyList<DeviceChange>> StoreWork(ISqlStatementSession session,
        Func<Func<IIntegrationEventBus, Task>, Task> publish, CancellationToken cancellationToken);
}
