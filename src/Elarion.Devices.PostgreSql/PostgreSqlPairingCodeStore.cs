using Elarion.Abstractions.Coordination;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The durable <see cref="IPairingCodeStore"/>, written once against the SQL session (ADR-0145): each call runs on a
/// session of its own on the host's <see cref="ISqlCatalogDatabase"/> (the catalog, on a store per tenant: ADR-0160),
/// outside any request's unit of work, as the EF Core store it replaces did on a scope of its own.
/// </summary>
/// <remarks>
/// A claim is one <c>DELETE … RETURNING</c> of a live code, so exactly one of several concurrent redeems observes it. A
/// reissue inserts the new code before it deletes the device's older ones, under a transaction-scoped advisory lock
/// per device (ADR-0087), so two nodes reissuing for one device serialize and a code-hash collision leaves the
/// current code alone.
/// </remarks>
internal sealed class PostgreSqlPairingCodeStore(IServiceScopeFactory scopeFactory, TimeProvider timeProvider)
    : IPairingCodeStore {
    // The claim reads the deleted row back through the generated mapper, so it names every mapped column.
    private static readonly SqlStatement ClaimedColumns =
        SqlStatement.Verbatim(DevicePairingCodeRowSqlMapper.Columns.All);

    /// <summary>The text of the per-device reissue lock: the framework scope <c>elarion.devices.pairing</c>.</summary>
    internal static string PairingLockKey(string deviceId) {
        return AdvisoryLockKey.FrameworkText(AdvisoryLockKey.Scopes.DevicePairing, deviceId);
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryReplaceAsync(PairingCodeEntry entry, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(entry);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var transaction = await scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>()
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Serialize reissues for one device across nodes. The table cannot make the device id unique (the new hash is
        // inserted before the old codes are removed, for collision safety), so this lock is the per-device fence.
        var lockKey = PairingLockKey(entry.DeviceId);
        await transaction.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))",
                cancellationToken)
            .ConfigureAwait(false);
        // Rolling-upgrade bridge (ADR-0087): nodes of 0.2.21 and earlier lock the bare device id. Taking that key too,
        // always after the scoped one, keeps old and new nodes serialized while both run; no old node waits on the
        // scoped key, so the fixed order cannot deadlock. Remove once 0.2.21 is no longer a supported upgrade source.
        await transaction.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({entry.DeviceId}, 0))",
                cancellationToken)
            .ConfigureAwait(false);

        // Insert first: on the astronomically unlikely code-hash collision, insert nothing and roll back without
        // touching the device's currently valid code.
        var now = timeProvider.GetUtcNow();
        var inserted = await transaction.ExecuteAsync(
                $"""
                 INSERT INTO {DevicePairingCodeRow.Table} (code_hash, device_id, expires_on_utc, created_on_utc)
                 VALUES ({entry.CodeHash}, {entry.DeviceId}, {entry.ExpiresAt}, {now})
                 ON CONFLICT (code_hash) DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (inserted != 1) return false; // disposing the transaction rolls it back

        await transaction.ExecuteAsync(
                $"""
                 DELETE FROM {DevicePairingCodeRow.Table}
                 WHERE device_id = {entry.DeviceId} AND code_hash <> {entry.CodeHash}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<int> RevokeAsync(string deviceId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenAsync(scope, cancellationToken).ConfigureAwait(false);
        return await session.ExecuteAsync(
                $"DELETE FROM {DevicePairingCodeRow.Table} WHERE device_id = {deviceId}", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<PairingCodeEntry?> ClaimAsync(string codeHash, DateTimeOffset now,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(codeHash);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenAsync(scope, cancellationToken).ConfigureAwait(false);
        // Single-statement claim: delete the code if it is still live and return it, so exactly one concurrent redeem
        // observes it.
        var claimed = await session.QueryAsync<DevicePairingCodeRow>(
                $"""
                 DELETE FROM {DevicePairingCodeRow.Table}
                 WHERE code_hash = {codeHash} AND expires_on_utc > {now}
                 RETURNING {ClaimedColumns}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return claimed is [var row]
            ? new PairingCodeEntry { CodeHash = row.CodeHash, DeviceId = row.DeviceId, ExpiresAt = row.ExpiresOnUtc }
            : null;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenAsync(scope, cancellationToken).ConfigureAwait(false);
        return await session.ExecuteAsync(
                $"DELETE FROM {DevicePairingCodeRow.Table} WHERE expires_on_utc <= {now}", cancellationToken)
            .ConfigureAwait(false);
    }

    // The catalog, resolved per call: on a store per tenant it belongs to no tenant (ADR-0160).
    private static ValueTask<ISqlOwnedSession> OpenAsync(AsyncServiceScope scope, CancellationToken cancellationToken) {
        return scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>().OpenSessionAsync(cancellationToken);
    }
}
