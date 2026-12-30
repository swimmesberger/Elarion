using Elarion.ClientCommands;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>The links of devices, each in the store of its device, and the round that finds what a hint missed (spec 0121).</summary>
internal sealed class PostgreSqlDeviceLinkStore(DeviceStores stores) : IDeviceLinkStore {
    /// <inheritdoc />
    public async ValueTask<long> NextLinkAsync(string deviceId, CancellationToken cancellationToken) {
        long? number = null;
        if (await stores.OfAsync(deviceId, cancellationToken).ConfigureAwait(false) is { } scopes) {
            await using var scope = scopes.CreateAsyncScope();
            // The device first, as everybody who adds a status locks it.
            number = await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryValueOrDefaultAsync<long?>(
                    $"""
                     WITH device AS (
                         SELECT device_id FROM {DeviceRow.Table} WHERE device_id = {deviceId} FOR KEY SHARE)
                     INSERT INTO {DeviceStatusRow.Table} AS s (device_id, link) SELECT device_id, 1 FROM device
                     ON CONFLICT (device_id) DO UPDATE SET link = s.link + 1 RETURNING link
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return number ?? throw new InvalidOperationException($"The device '{deviceId}' does not exist, so it has no link.");
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, long>> FindLinksAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken) {
        var links = new Dictionary<string, long>(StringComparer.Ordinal);
        await stores.ForAsync(deviceIds, async (services, mine) => {
            foreach (var row in await services.GetRequiredService<ISqlSession>().QueryAsync<DeviceLinkRow>(
                         $"{DeviceLinkRow.Select} WHERE device_id = ANY({SqlArray.Of(mine)})", cancellationToken).ConfigureAwait(false))
                links[row.DeviceId] = row.Link;
        }, cancellationToken).ConfigureAwait(false);
        return links;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<DeviceLinkPeek>> PeekAsync(IReadOnlyCollection<DeviceIdentity> devices,
        CancellationToken cancellationToken) {
        var found = new List<DeviceLinkPeek>();
        await stores.ForAsync([.. devices.Select(static device => device.Id)], async (services, mine) => {
            var wanted = (await services.GetRequiredService<ISqlSession>().QueryAsync<DeviceWantedRow>(
                    $"{DeviceWantedRow.Select} WHERE device_id = ANY({SqlArray.Of(mine)})", cancellationToken).ConfigureAwait(false))
                .ToDictionary(static row => row.DeviceId, static row => row.Wanted, StringComparer.Ordinal);
            var next = await services.GetRequiredService<ICommandLedger<DeviceCommandLayer>>().PeekAsync(mine, cancellationToken)
                .ConfigureAwait(false);
            // A device without a row wants version 1.
            found.AddRange(mine.Select(id => new DeviceLinkPeek(id, wanted.GetValueOrDefault(id, 1),
                next.TryGetValue(id, out var command) ? command : null)));
        }, cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <inheritdoc />
    public async ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        await stores.EveryAsync(async (services, token) => await services.GetRequiredService<ICommandLedger<DeviceCommandLayer>>()
            .DeleteEndedAsync(before, token).ConfigureAwait(false), "Deleting old device commands", cancellationToken).ConfigureAwait(false);
    }
}
