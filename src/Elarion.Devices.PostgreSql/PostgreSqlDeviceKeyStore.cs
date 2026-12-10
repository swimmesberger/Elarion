using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The durable <see cref="IDeviceKeyStore"/>, written once against the SQL session (ADR-0145): each call runs on a
/// session of its own on the host's <see cref="ISqlCatalogDatabase"/> (the catalog, on a store per tenant: ADR-0160),
/// outside any request's unit of work, as the EF Core store it replaces did on a scope of its own. A key is read during
/// a connection handshake, before any unit of work.
/// </summary>
internal sealed class PostgreSqlDeviceKeyStore(IServiceScopeFactory scopeFactory, TimeProvider timeProvider)
    : IDeviceKeyStore {
    /// <inheritdoc />
    public async ValueTask<ReadOnlyMemory<byte>?> GetKeyAsync(string deviceId,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>()
            .OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.FindAsync(DeviceKeyRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false);
        // Convert on the non-null branch only: a null key would otherwise become an EMPTY ReadOnlyMemory and report
        // the device as known.
        return row is null ? null : (ReadOnlyMemory<byte>?)row.Key;
    }

    /// <inheritdoc />
    public async ValueTask PutAsync(string deviceId, ReadOnlyMemory<byte> key,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>()
            .OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var bytes = key.ToArray();
        var now = timeProvider.GetUtcNow();
        // ON CONFLICT DO UPDATE: redeeming a code issued for an already-provisioned device id is the re-key
        // authorization, so the write rotates the key instead of failing.
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceKeyRow.Table} (device_id, key, created_on_utc)
                 VALUES ({deviceId}, {bytes}, {now})
                 ON CONFLICT (device_id) DO UPDATE SET key = EXCLUDED.key, created_on_utc = EXCLUDED.created_on_utc
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(string deviceId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>()
            .OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        return await session.DeleteAsync(DeviceKeyRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false);
    }
}
