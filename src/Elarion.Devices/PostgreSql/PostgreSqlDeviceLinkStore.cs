using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The links of devices in the catalog, and the round over every store that finds what a hint missed and ends commands whose
/// time is over (spec 0121).
/// </summary>
internal sealed class PostgreSqlDeviceLinkStore(
    IServiceScopeFactory scopeFactory,
    ISqlCatalogDatabase database,
    ILogger<PostgreSqlDeviceLinkStore> logger,
    IStoreLoop? stores = null) : IDeviceLinkStore {
    // What one transaction ends or one statement deletes, so that none holds its locks for long.
    private const int EndBatch = 500;
    private const int PurgeBatch = 5000;

    /// <inheritdoc />
    public async ValueTask<long> NextLinkAsync(string deviceId, CancellationToken cancellationToken) {
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        // The device first, as everybody who adds a status locks it.
        var number = await session.QueryValueOrDefaultAsync<long?>(
                $"""
                 WITH device AS (
                     SELECT device_id FROM {DeviceRow.Table} WHERE device_id = {deviceId} FOR KEY SHARE)
                 INSERT INTO {DeviceStatusRow.Table} AS s (device_id, link) SELECT device_id, 1 FROM device
                 ON CONFLICT (device_id) DO UPDATE SET link = s.link + 1 RETURNING link
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return number ?? throw new InvalidOperationException($"The device '{deviceId}' does not exist, so it has no link.");
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, long>> FindLinksAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken) {
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await session.QueryAsync<DeviceLinkRow>(
                $"{DeviceLinkRow.Select} WHERE device_id = ANY({SqlArray.Of(deviceIds)})", cancellationToken)
            .ConfigureAwait(false);
        return rows.ToDictionary(static row => row.DeviceId, static row => row.Link, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<DeviceLinkPeek>> PeekAsync(IReadOnlyCollection<DeviceIdentity> devices,
        CancellationToken cancellationToken) {
        var found = new List<DeviceLinkPeek>();
        await EveryStore.RunAsync(stores, scopeFactory, async (scopes, token) => {
            await using var scope = scopes.CreateAsyncScope();
            var tenant = stores is null ? null : scope.ServiceProvider.GetRequiredService<ITenantContext>().TenantId;
            var ids = devices.Where(device => stores is null || device.TenantId == tenant)
                .Select(static device => device.Id).ToArray();
            if (ids.Length == 0) return;

            var rows = await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryAsync<DeviceLinkPeekRow>(
                    $"""
                     SELECT i.id AS device_id, COALESCE(c.wanted, 1) AS wanted, n.id AS next_command
                     FROM unnest({SqlArray.Of(ids)}) AS i (id)
                     LEFT JOIN {DeviceConfigurationRow.Table} c ON c.device_id = i.id
                     LEFT JOIN LATERAL (
                         SELECT id FROM {DeviceCommandRow.Table} WHERE device_id = i.id AND state < 3
                         ORDER BY (state = 0), seq LIMIT 1) n ON true
                     """,
                    token)
                .ConfigureAwait(false);
            lock (found) found.AddRange(rows.Select(static row => new DeviceLinkPeek(row.DeviceId, row.Wanted, row.NextCommand)));
        }, logger, "Reading what is open for linked devices", cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <inheritdoc />
    public async ValueTask EndOverdueAsync(DateTimeOffset now, CancellationToken cancellationToken) {
        var sentBefore = now - DeviceCommandEntry.Grace;
        await EveryStore.RunAsync(stores, scopeFactory, async (scopes, token) => {
            List<string> tenants;
            await using (var scope = scopes.CreateAsyncScope())
                tenants = await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryValuesAsync<string>(
                        $"""
                         SELECT DISTINCT COALESCE(tenant_id, '') FROM {DeviceCommandRow.Table}
                         WHERE state < 3 AND expires_at <= {now} AND (state = 0 OR expires_at <= {sentBefore})
                         """,
                        token)
                    .ConfigureAwait(false);
            foreach (var tenant in tenants)
                while (await EndOverdueAsync(scopes, tenant, now, sentBefore, token).ConfigureAwait(false) == EndBatch) {
                    // The next batch.
                }
        }, logger, "Ending device commands whose time is over", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        await EveryStore.RunAsync(stores, scopeFactory, async (scopes, token) => {
            await using var scope = scopes.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            int deleted;
            do
                deleted = await session.ExecuteAsync(
                        $"""
                         DELETE FROM {DeviceCommandRow.Table} WHERE id IN (
                             SELECT id FROM {DeviceCommandRow.Table} WHERE state >= 3 AND ended_at < {before}
                             LIMIT {PurgeBatch} FOR UPDATE SKIP LOCKED)
                         """,
                        token)
                    .ConfigureAwait(false);
            while (deleted == PurgeBatch);
        }, logger, "Deleting old device commands", cancellationToken).ConfigureAwait(false);
    }

    // Several nodes do this at once: each takes the rows no other holds.
    private static async Task<int> EndOverdueAsync(IServiceScopeFactory scopes, string tenantId, DateTimeOffset now,
        DateTimeOffset sentBefore, CancellationToken cancellationToken) {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var tenant = TenantLabel.Enter(services, tenantId.Length == 0 ? null : tenantId);
        await using var unitOfWork = await services.GetRequiredService<IUnitOfWork>()
            .BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false);
        var session = services.GetRequiredService<ISqlSession>();
        var rows = await session.QueryAsync<DeviceCommandRow>(
                $"""
                 UPDATE {DeviceCommandRow.Table} SET state = 5, ended_at = {now} WHERE id IN (
                     SELECT id FROM {DeviceCommandRow.Table}
                     WHERE state < 3 AND expires_at <= {now} AND (state = 0 OR expires_at <= {sentBefore})
                     AND COALESCE(tenant_id, '') = {tenantId}
                     ORDER BY expires_at LIMIT {EndBatch} FOR UPDATE SKIP LOCKED)
                 RETURNING *
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        var bus = services.GetService<IIntegrationEventBus>();
        var notice = services.GetRequiredService<DeviceOpenWorkNotice>();
        foreach (var row in rows) {
            if (bus is not null) await bus.PublishAsync(row.ToEntry().ToEvent(), cancellationToken).ConfigureAwait(false);
            notice.AnnounceAfterCommit((ISqlSessionEnlistment)session, DeviceChange.OfWork(row.DeviceId, row.TenantId));
            notice.SendAfterCommit((ISqlSessionEnlistment)session, row.DeviceId);
        }

        await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count;
    }
}
