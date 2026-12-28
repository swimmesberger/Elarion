using Elarion.Abstractions.MultiTenancy;
using Elarion.ClientCommands;
using Elarion.ClientCommands.PostgreSql;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The versions of devices on the scope's session (spec 0121, ADR-0280): part of the caller's unit of work, or committed by each
/// call. What is open for a device is read in one round trip, with the statement of the ledger beside its own (ADR-0293).
/// </summary>
internal sealed class PostgreSqlDeviceOpenWorkStore(
    ISqlSession session,
    PostgreSqlCommandLedger<DeviceCommandLayer> commands,
    DeviceOpenWorkNotice notice,
    IServiceProvider services) : IDeviceOpenWorkStore {
    /// <inheritdoc />
    public bool Serves(string? tenantId) {
        return tenantId is not null || services.GetService<IStoreLoop>() is null;
    }

    /// <inheritdoc />
    public async ValueTask RaiseAsync(IReadOnlyCollection<string> deviceIds, CancellationToken cancellationToken) {
        // The first change is version 2: a device without a row wants version 1.
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceConfigurationRow.Table} AS c (device_id, wanted)
                 SELECT id, 2 FROM unnest({SqlArray.Of(deviceIds)}) AS i (id) ORDER BY id
                 ON CONFLICT (device_id) DO UPDATE SET wanted = c.wanted + 1
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var deviceId in deviceIds) notice.Wake(session, deviceId);
    }

    /// <inheritdoc />
    public async ValueTask<DeviceConfigurationEntry> FindConfigurationAsync(string deviceId,
        CancellationToken cancellationToken) {
        var row = await session.FindAsync(DeviceConfigurationRow.ByKey(deviceId), cancellationToken).ConfigureAwait(false);
        return row?.ToEntry() ?? DeviceConfigurationEntry.None(deviceId);
    }

    /// <inheritdoc />
    public async ValueTask PutConfigurationAsync(DeviceConfigurationEntry configuration, string? tenantId,
        CancellationToken cancellationToken) {
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceConfigurationRow.Table} AS c
                     (device_id, wanted, applied, applied_at, failed, failed_at, error)
                 VALUES ({configuration.DeviceId}, {configuration.Wanted}, {configuration.Applied}, {configuration.AppliedAt},
                     {configuration.Failed}, {configuration.FailedAt}, {configuration.Error})
                 ON CONFLICT (device_id) DO UPDATE SET wanted = GREATEST(c.wanted, EXCLUDED.wanted),
                     applied = EXCLUDED.applied, applied_at = EXCLUDED.applied_at, failed = EXCLUDED.failed,
                     failed_at = EXCLUDED.failed_at, error = EXCLUDED.error
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        notice.Announce(session, DeviceChange.OfWork(configuration.DeviceId, tenantId));
        notice.Wake(session, configuration.DeviceId);
    }

    /// <inheritdoc />
    public async ValueTask<DeviceOpenWorkEntry> TakeOpenAsync(CommandPrincipal device, DateTimeOffset now,
        CancellationToken cancellationToken) {
        SqlBatchResult<DeviceConfigurationRow?> versions = null!;
        var (command, wasSeen) = await commands.TakeAsync(device, now,
                look => versions = look.QueryFirstOrDefault<DeviceConfigurationRow>(
                    $"{DeviceConfigurationRow.Select} WHERE device_id = {device.Id}"),
                cancellationToken)
            .ConfigureAwait(false);
        // The command the look saw has expired, and the one that follows can have been committed with a newer version.
        var configuration = wasSeen
            ? versions.Value?.ToEntry() ?? DeviceConfigurationEntry.None(device.Id)
            : await FindConfigurationAsync(device.Id, cancellationToken).ConfigureAwait(false);
        return new DeviceOpenWorkEntry(configuration, command);
    }
}
