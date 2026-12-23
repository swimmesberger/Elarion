using System.Security.Cryptography;
using Elarion.Abstractions.Protection;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The durable <see cref="IDeviceKeyStore"/>, written once against the SQL session (ADR-0145): each call runs on a
/// session of its own on the host's <see cref="ISqlCatalogDatabase"/> (the catalog, on a store per tenant: ADR-0160),
/// outside any request's unit of work, as the EF Core store it replaces did on a scope of its own. A key is read during
/// a connection handshake, before any unit of work.
/// </summary>
/// <remarks>
/// A key rests encrypted, through the host's <see cref="IColumnProtector"/> (ADR-0262). The store fails closed: it cannot
/// be constructed without a protector, and a value that does not open throws <see cref="ColumnProtectionException"/>
/// instead of answering "unknown device", which would invite a caller to pair the device again and hide a wrong key ring.
/// </remarks>
internal sealed class PostgreSqlDeviceKeyStore : IDeviceKeyStore {
    // As long as the ids pairing makes, so its purpose costs the same.
    private static readonly string DecoyDeviceId = Guid.Empty.ToString();

    private readonly DeviceKeyCipher _cipher;
    private readonly Lazy<DeviceKeyRow> _decoy;
    private readonly ILogger<PostgreSqlDeviceKeyStore> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the store.</summary>
    /// <exception cref="ColumnProtectionException">No <see cref="IColumnProtector"/> is registered.</exception>
    public PostgreSqlDeviceKeyStore(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        DeviceProvisioningOptions options,
        ILogger<PostgreSqlDeviceKeyStore> logger,
        IColumnProtector? protector = null) {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
        _cipher = new DeviceKeyCipher(protector ?? throw new ColumnProtectionException(DeviceKeyCipher.MissingProtector));
        // PublicationOnly keeps no exception, so a key ring that fails once is asked again.
        _decoy = new Lazy<DeviceKeyRow>(() => new DeviceKeyRow {
            DeviceId = DecoyDeviceId,
            ProtectedKey = _cipher.Protect(DecoyDeviceId, RandomNumberGenerator.GetBytes(options.KeySizeBytes)),
            CreatedOnUtc = timeProvider.GetUtcNow()
        }, LazyThreadSafetyMode.PublicationOnly);
    }

    /// <inheritdoc />
    public async ValueTask<ReadOnlyMemory<byte>?> GetKeyAsync(string deviceId,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var scope = _scopeFactory.CreateAsyncScope();
        await using var session = await scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>()
            .OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.FindAsync(DeviceKeyRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false);
        if (row is null) {
            // An unknown id costs the decryption a known one costs, so timing does not tell which ids exist.
            _ = _cipher.Open(_decoy.Value);
            return null;
        }

        var opened = _cipher.Open(row);
        if (opened.NeedsRewrite)
            try {
                await _cipher.RewriteAsync(session, row, opened.Key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                // The device has proven nothing yet and its key is known: a failed clean-up is no reason to refuse it.
                _logger.LogWarning(ex,
                    "A stored device key could not be encrypted again; the next read or the next start tries again.");
            }

        return opened.Key;
    }

    /// <inheritdoc />
    public async ValueTask PutAsync(string deviceId, ReadOnlyMemory<byte> key,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var scope = _scopeFactory.CreateAsyncScope();
        await using var session = await scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>()
            .OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var protectedKey = _cipher.Protect(deviceId, key.Span);
        var now = _timeProvider.GetUtcNow();
        // ON CONFLICT DO UPDATE: redeeming a code issued for an already-provisioned device id is the re-key
        // authorization, so the write rotates the key instead of failing.
        await session.ExecuteAsync(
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
    public async ValueTask<bool> RemoveAsync(string deviceId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var scope = _scopeFactory.CreateAsyncScope();
        await using var session = await scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>()
            .OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        return await session.DeleteAsync(DeviceKeyRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false);
    }
}
