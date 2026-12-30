using Elarion.Abstractions.Protection;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The credentials of the devices, each call on a session of its own on the catalog (ADR-0160): a device signs in before
/// there is a unit of work, or a tenant.
/// </summary>
/// <remarks>
/// A key rests encrypted (ADR-0262). A value that does not open throws <see cref="ColumnProtectionException"/> instead of
/// answering "unknown device", which would invite a person to pair the device again and hide a wrong key ring.
/// </remarks>
internal sealed class PostgreSqlDeviceCredentialStore(
    IServiceScopeFactory scopeFactory,
    DeviceKeyCiphers ciphers,
    ILogger<PostgreSqlDeviceCredentialStore> logger) : IDeviceCredentialStore {
    /// <inheritdoc />
    public async ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenAsync(scope, cancellationToken).ConfigureAwait(false);
        return await FindAsync(session, deviceId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask PromoteTokenAsync(string deviceId, string nextTokenHash, CancellationToken cancellationToken) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenAsync(scope, cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync(
                $"""
                 UPDATE {DeviceRow.Table} SET token_hash = next_token_hash, next_token_hash = NULL
                 WHERE device_id = {deviceId} AND next_token_hash = {nextTokenHash}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<(DeviceEntry Device, ReadOnlyMemory<byte> Key)?> FindKeyAsync(string deviceId,
        CancellationToken cancellationToken) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenAsync(scope, cancellationToken).ConfigureAwait(false);
        // Both are read for an unknown id as well, so that it costs what a known one costs.
        var row = await session.FindAsync(DeviceKeyRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false);
        var device = await FindAsync(session, deviceId, cancellationToken).ConfigureAwait(false);
        if (row is null) {
            ciphers.OpenDecoy();
            return null;
        }

        var opened = ciphers.Cipher.Open(row);
        if (device is null or { State: DeviceState.Pending } or { State: DeviceState.Active, TokenHash: not null }) {
            // A node of an earlier version paired the device after this version's migration ran.
            await DeviceAdoption.AdoptPairedAsync(session, deviceId, cancellationToken).ConfigureAwait(false);
            device = await FindAsync(session, deviceId, cancellationToken).ConfigureAwait(false);
        }

        if (opened.NeedsRewrite)
            try {
                await ciphers.Cipher.RewriteAsync(session, row, opened.Key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                // The device has proven nothing yet and its key is known: a failed clean-up is no reason to refuse it.
                logger.LogWarning(ex,
                    "A stored device key could not be encrypted again; the next read or the next start tries again.");
            }

        // A token since the key was read: the pairing that set it deleted the key.
        return device is null or { TokenHash: not null } ? null : (device, opened.Key);
    }

    private static async ValueTask<DeviceEntry?> FindAsync(ISqlStatementSession session, string deviceId,
        CancellationToken cancellationToken) {
        return (await session.FindAsync(DeviceRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false))?.ToEntry();
    }

    // The catalog, resolved per call: on a store per tenant it belongs to no tenant.
    private static ValueTask<ISqlOwnedSession> OpenAsync(AsyncServiceScope scope, CancellationToken cancellationToken) {
        return scope.ServiceProvider.GetRequiredService<ISqlOwnStoreDatabase>().OpenSessionAsync(cancellationToken);
    }
}
