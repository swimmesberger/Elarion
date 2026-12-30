using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.ClientCommands;
using Elarion.Sql;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The links of devices in the catalog, and the round over every store that finds what a hint missed (spec 0121).
/// </summary>
internal sealed class PostgreSqlDeviceLinkStore(
    IServiceScopeFactory scopeFactory,
    ISqlOwnStoreDatabase database,
    ILogger<PostgreSqlDeviceLinkStore> logger,
    IStoreLoop? stores = null) : IDeviceLinkStore {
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
            var here = devices.Where(device => stores is null || device.TenantId == tenant)
                .Select(static device => device.ToPrincipal()).ToArray();
            if (here.Length == 0) return;

            var wanted = (await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryAsync<DeviceWantedRow>(
                    $"{DeviceWantedRow.Select} WHERE device_id = ANY({SqlArray.Of(here.Select(static device => device.Id).ToArray())})", token).ConfigureAwait(false))
                .ToDictionary(static row => row.DeviceId, static row => row.Wanted, StringComparer.Ordinal);
            var next = await scope.ServiceProvider.GetRequiredService<ICommandLedger<DeviceCommandLayer>>().PeekAsync(here, token)
                .ConfigureAwait(false);
            // A device without a row wants version 1.
            lock (found)
                found.AddRange(here.Select(device => new DeviceLinkPeek(device.Id, wanted.GetValueOrDefault(device.Id, 1),
                    next.TryGetValue(device, out var command) ? command : null)));
        }, logger, "Reading what is open for linked devices", cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <inheritdoc />
    public async ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        await EveryStore.RunAsync(stores, scopeFactory, async (scopes, token) => {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICommandLedger<DeviceCommandLayer>>().DeleteEndedAsync(before, token)
                .ConfigureAwait(false);
        }, logger, "Deleting old device commands", cancellationToken).ConfigureAwait(false);
    }
}
