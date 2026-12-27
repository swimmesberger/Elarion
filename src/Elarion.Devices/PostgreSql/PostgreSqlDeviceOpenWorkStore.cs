using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The versions and commands of devices on the scope's session (spec 0121, ADR-0280): part of the caller's unit of work, or
/// committed by each call. Only a call that needs two statements, or publishes an event, opens a unit of work of its own.
/// </summary>
internal sealed class PostgreSqlDeviceOpenWorkStore(
    ISqlSession session,
    DeviceOpenWorkNotice notice,
    IServiceProvider services) : IDeviceOpenWorkStore {
    // Without a consumer registered anywhere there is no bus, and an end is one statement.
    private IIntegrationEventBus? Bus => services.GetService<IIntegrationEventBus>();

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
        foreach (var deviceId in deviceIds) Wake(deviceId);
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
        Announce(configuration.DeviceId, tenantId);
        Wake(configuration.DeviceId);
    }

    /// <inheritdoc />
    public async ValueTask<DeviceOpenWorkEntry> FindOpenAsync(string deviceId, CancellationToken cancellationToken) {
        var row = await session.QueryFirstOrDefaultAsync<DeviceOpenWorkRow>(
                $"""
                 SELECT COALESCE(c.wanted, 1) AS wanted, c.applied, c.failed, n.id, n.kind, n.name, n.tenant_id, n.arguments,
                     n.state, n.runs_for, n.created_at, n.expires_at
                 FROM (SELECT {deviceId}::text AS device_id) d
                 LEFT JOIN {DeviceConfigurationRow.Table} c ON c.device_id = d.device_id
                 LEFT JOIN LATERAL (
                     SELECT * FROM {DeviceCommandRow.Table} WHERE device_id = d.device_id AND state < 3
                     ORDER BY (state = 0), seq LIMIT 1) n ON true
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return row!.ToEntry(deviceId);
    }

    /// <inheritdoc />
    public async ValueTask<bool> AddCommandAsync(DeviceCommandEntry command, bool replace,
        CancellationToken cancellationToken) {
        await using var own = replace ? await BeginOwnAsync(cancellationToken).ConfigureAwait(false) : null;
        if (replace) {
            const short cancelled = (short)DeviceCommandState.Cancelled;
            var ended = await session.QueryAsync<DeviceCommandRow>(
                    $"""
                     UPDATE {DeviceCommandRow.Table} SET state = {cancelled}, ended_at = {command.CreatedAt}
                     WHERE device_id = {command.DeviceId} AND name = {command.Name} AND state = 0
                     RETURNING *
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (Bus is { } bus)
                foreach (var row in ended)
                    await bus.PublishAsync(row.ToEntry().ToEvent(), cancellationToken).ConfigureAwait(false);
        }

        // Several callers at the same moment can exceed the limit by their number; it keeps a table from filling, no more.
        var added = await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceCommandRow.Table}
                     (id, device_id, tenant_id, kind, name, arguments, state, runs_for, created_at, expires_at)
                 SELECT {command.Id}, {command.DeviceId}, {command.TenantId}, {command.Kind}, {command.Name},
                     {command.Arguments}::json, 0, {command.RunsFor}, {command.CreatedAt}, {command.ExpiresAt}
                 WHERE (SELECT count(*) FROM {DeviceCommandRow.Table} WHERE device_id = {command.DeviceId} AND state < 3)
                     < {DeviceCommandLimits.MaxOpen}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (added == 0) return false;

        Announce(command.DeviceId, command.TenantId);
        Wake(command.DeviceId);
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<DeviceCommandEntry?> FindCommandAsync(Guid id, CancellationToken cancellationToken) {
        return (await session.FindAsync(DeviceCommandRow.ByKey(id), cancellationToken).ConfigureAwait(false))?.ToEntry();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DeviceCommandEntry>> ListCommandsAsync(string deviceId, long? before, int limit,
        CancellationToken cancellationToken) {
        var end = before ?? long.MaxValue;
        var rows = await session.QueryAsync<DeviceCommandRow>(
                $"{DeviceCommandRow.Select} WHERE device_id = {deviceId} AND seq < {end} ORDER BY seq DESC LIMIT {limit}",
                cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToEntry()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<bool> MarkSentAsync(DeviceCommandEntry command, DateTimeOffset now,
        CancellationToken cancellationToken) {
        // Another reader may have sent a command of an earlier number that became visible in between. The unique index on what
        // is sent refuses the second one where even this check comes too early.
        var marked = await session.ExecuteAsync(
                $"""
                 UPDATE {DeviceCommandRow.Table} SET state = 1, sent_at = {now} WHERE id = {command.Id} AND state = 0
                 AND NOT EXISTS (
                     SELECT 1 FROM {DeviceCommandRow.Table} WHERE device_id = {command.DeviceId} AND state IN (1, 2))
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (marked > 0) Announce(command.DeviceId, command.TenantId);
        return marked > 0;
    }

    /// <inheritdoc />
    public async ValueTask MarkRunningAsync(Guid id, string deviceId, DateTimeOffset now,
        CancellationToken cancellationToken) {
        var running = await session.QueryFirstOrDefaultAsync<DeviceCommandRow>(
                $"""
                 UPDATE {DeviceCommandRow.Table} SET state = 2, sent_at = COALESCE(sent_at, {now}), expires_at = {now} + runs_for
                 WHERE id = {id} AND device_id = {deviceId} AND state < 2 RETURNING *
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (running is not null) Announce(deviceId, running.TenantId);
    }

    /// <inheritdoc />
    public async ValueTask<DeviceCommandEntry?> EndCommandAsync(Guid id, string deviceId, DeviceCommandState state,
        string? result, string? error, DateTimeOffset now, bool waitingOnly, CancellationToken cancellationToken) {
        var bus = Bus;
        await using var own = bus is not null ? await BeginOwnAsync(cancellationToken).ConfigureAwait(false) : null;
        var below = waitingOnly ? 1 : 3;
        var row = await session.QueryFirstOrDefaultAsync<DeviceCommandRow>(
                $"""
                 UPDATE {DeviceCommandRow.Table}
                 SET state = {(short)state}, result = {result}::json, error = {error}, ended_at = {now}
                 WHERE id = {id} AND device_id = {deviceId} AND state < {below} RETURNING *
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return null;

        var ended = row.ToEntry();
        if (bus is not null) await bus.PublishAsync(ended.ToEvent(), cancellationToken).ConfigureAwait(false);
        Announce(deviceId, ended.TenantId);
        Wake(deviceId);
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ended;
    }

    private async ValueTask<IUnitOfWorkScope?> BeginOwnAsync(CancellationToken cancellationToken) {
        return session.CurrentTransaction is null
            ? await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, cancellationToken)
                .ConfigureAwait(false)
            : null;
    }

    private void Wake(string deviceId) {
        if (session.CurrentTransaction is null) notice.Send([deviceId]);
        else notice.SendAfterCommit((ISqlSessionEnlistment)session, deviceId);
    }

    private void Announce(string deviceId, string? tenantId) {
        var change = DeviceChange.OfWork(deviceId, tenantId);
        if (session.CurrentTransaction is null) notice.Announce([change]);
        else notice.AnnounceAfterCommit((ISqlSessionEnlistment)session, change);
    }
}
