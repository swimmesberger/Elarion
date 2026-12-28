using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The versions and commands of devices on the scope's session (spec 0121, ADR-0280): part of the caller's unit of work, or
/// committed by each call.
/// </summary>
/// <remarks>
/// A command is a record here and a message of the queue with the same id (ADR-0291). Each change goes to the message first,
/// then to the record, in one transaction: the queue ends messages in that order too, so the two never wait for each other.
/// </remarks>
internal sealed class PostgreSqlDeviceOpenWorkStore(
    ISqlSession session,
    IQueueStore queue,
    DeviceOpenWorkNotice notice,
    TimeProvider time,
    IServiceProvider services) : IDeviceOpenWorkStore {
    // Another reader may send a command between two looks at it.
    private const int Attempts = 10;

    // What the device said of the command whose message this scope is ending.
    private Reported? _reported;

    // Without a consumer registered anywhere there is no bus.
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
    public async ValueTask<DeviceOpenWorkEntry> TakeOpenAsync(string deviceId, DateTimeOffset now,
        CancellationToken cancellationToken) {
        await using var own = await BeginOwnAsync(cancellationToken).ConfigureAwait(false);
        var look = (await session.QueryFirstOrDefaultAsync<DeviceLookRow>(
                $"""
                 WITH turn AS MATERIALIZED (SELECT {Turn(deviceId)})
                 SELECT COALESCE(c.wanted, 1) AS wanted, c.applied, c.failed, o.id AS command_id, o.state AS command_state,
                     o.expires_at AS command_expires_at
                 FROM turn LEFT JOIN {DeviceConfigurationRow.Table} c ON c.device_id = {deviceId}
                     LEFT JOIN LATERAL (
                         SELECT id, state, expires_at FROM {DeviceCommandRow.Table} WHERE device_id = {deviceId} AND state < 3
                         ORDER BY state = 0, seq LIMIT 1) o ON true
                 """,
                cancellationToken)
            .ConfigureAwait(false))!;
        // The read began before the turn, so it may be behind: the queue decides. Where nothing is open it is not asked, since a
        // send that commits now wakes the device's link after this.
        var (next, comesSoon) = look.CommandId is null
            ? (null, false)
            : await NextAsync(deviceId, look, now, cancellationToken).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new DeviceOpenWorkEntry(look.ToEntry(deviceId), next, comesSoon);
    }

    private async ValueTask<(DeviceCommandEntry? Next, bool ComesSoon)> NextAsync(string deviceId, DeviceLookRow look, DateTimeOffset now,
        CancellationToken cancellationToken) {
        var overdueAt = look.CommandExpiresAt + DeviceCommandEntry.Grace;
        if (look.CommandState != 0 && now < overdueAt
                                   && await FindCommandAsync(look.CommandId!.Value, cancellationToken).ConfigureAwait(false) is { IsOpen: true } has)
            return (has, false);

        if (await TakeNextAsync(deviceId, now, (look.CommandId!.Value, overdueAt!.Value), cancellationToken).ConfigureAwait(false) is { } next)
            return (next, false);

        // A send in a transaction above read committed cannot see that nothing is before its command, which is blocked until the
        // queue finds it. No hint tells the link of that.
        return (null, await queue.PeekAsync(DeviceCommandMessages.Name, [DeviceCommandMessages.KeyOf(deviceId)], cancellationToken)
            .ConfigureAwait(false) is [{ State: MessageState.Blocked }]);
    }

    // The queue gives a message to one taker and tells the others nothing; they wait here, so that all get the same command.
    private static SqlStatement Turn(string deviceId) {
        return new SqlStatement($"pg_advisory_xact_lock(hashtextextended('elarion.device.commands:' || {deviceId}, 0))");
    }

    // In the turn of the device. How long a command has is in its record alone, and the caller knows it of the one it expects.
    private async ValueTask<DeviceCommandEntry?> TakeNextAsync(string deviceId, DateTimeOffset now,
        (Guid Id, DateTimeOffset OverdueAt) expected, CancellationToken cancellationToken) {
        var key = DeviceCommandMessages.KeyOf(deviceId);
        var left = expected.OverdueAt - now;
        var options = new TakeOptions { Key = key, For = left > DeviceCommandEntry.Grace ? left : DeviceCommandEntry.Grace };
        while (await queue.TakeAsync(DeviceCommandMessages.Name, deviceId, options, cancellationToken).ConfigureAwait(false)
               is [var message]) {
            var sent = await session.QueryFirstOrDefaultAsync<DeviceCommandRow>(
                    $"UPDATE {DeviceCommandRow.Table} SET state = 1, sent_at = {now} WHERE id = {message.Id} AND state = 0 RETURNING *",
                    cancellationToken)
                .ConfigureAwait(false);
            if (sent is null) {
                // Its record is gone, so there is nothing to send.
                await queue.EndTakenAsync(message.Id, deviceId, ct: cancellationToken).ConfigureAwait(false);
                continue;
            }

            var command = sent.ToEntry();
            if (command.Id != expected.Id)
                await queue.ExtendAsync(command.Id, deviceId, command.OverdueAt - now, cancellationToken).ConfigureAwait(false);
            Announce(deviceId, command.TenantId);
            return command;
        }

        var taken = await queue.ListTakenAsync(DeviceCommandMessages.Name, deviceId, key, cancellationToken).ConfigureAwait(false);
        return taken is [var one, ..] ? await FindCommandAsync(one.Id, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> AddCommandAsync(DeviceCommandEntry command, bool replace,
        CancellationToken cancellationToken) {
        await using var own = await BeginOwnAsync(cancellationToken).ConfigureAwait(false);
        // Those it replaces make room for it. Several callers at the same moment can exceed the limit by their number; it keeps
        // a table from filling, no more.
        var added = await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceCommandRow.Table}
                     (id, device_id, tenant_id, kind, name, arguments, state, runs_for, created_at, expires_at)
                 SELECT {command.Id}, {command.DeviceId}, {command.TenantId}, {command.Kind}, {command.Name},
                     {command.Arguments}::json, 0, {command.RunsFor}, {command.CreatedAt}, {command.ExpiresAt}
                 WHERE (SELECT count(*) FROM {DeviceCommandRow.Table} WHERE device_id = {command.DeviceId} AND state < 3
                         AND NOT ({replace} AND name = {command.Name} AND state = 0))
                     < {DeviceCommandLimits.MaxOpen}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (added == 0) return false;

        await queue.EnqueueAsync(DeviceCommandMessages.Of(command), cancellationToken).ConfigureAwait(false);
        if (replace) {
            // After the send, which waited for every other one to this device: what those added is among them.
            var replaced = await session.QueryValuesAsync<Guid>(
                    $"""
                     SELECT id FROM {DeviceCommandRow.Table}
                     WHERE device_id = {command.DeviceId} AND name = {command.Name} AND state = 0 AND id <> {command.Id} ORDER BY seq
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            foreach (var id in replaced) await queue.CancelWaitingAsync(id, cancellationToken).ConfigureAwait(false);
        }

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
    public async ValueTask<DeviceCommandEntry?> CancelCommandAsync(Guid id, CancellationToken cancellationToken) {
        return await queue.CancelWaitingAsync(id, cancellationToken).ConfigureAwait(false) == MessageChange.Made
            ? await FindCommandAsync(id, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <inheritdoc />
    public async ValueTask MarkRunningAsync(Guid id, string deviceId, DateTimeOffset now,
        CancellationToken cancellationToken) {
        var command = await FindCommandAsync(id, cancellationToken).ConfigureAwait(false);
        if (command is not { State: DeviceCommandState.Waiting or DeviceCommandState.Sent } || command.DeviceId != deviceId)
            return;

        await using var own = await BeginOwnAsync(cancellationToken).ConfigureAwait(false);
        await RunAsync().ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);

        async ValueTask RunAsync() {
            // What sent it was rolled back, and the device has it all the same.
            if (command.State == DeviceCommandState.Waiting) {
                await session.ExecuteAsync($"SELECT {Turn(deviceId)}", cancellationToken).ConfigureAwait(false);
                if ((await TakeNextAsync(deviceId, now, (id, command.OverdueAt), cancellationToken).ConfigureAwait(false))?.Id != id) return;
            }

            var has = command.RunsFor + DeviceCommandEntry.Grace;
            if (!(await queue.ExtendAsync(id, deviceId, has, cancellationToken).ConfigureAwait(false)).IsSuccess) return;

            var running = await session.ExecuteAsync(
                    $"""
                     UPDATE {DeviceCommandRow.Table} SET state = 2, expires_at = {now} + runs_for WHERE id = {id} AND state = 1
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (running > 0) Announce(deviceId, command.TenantId);
        }
    }

    /// <inheritdoc />
    public async ValueTask EndCommandAsync(Guid id, string deviceId, DeviceCommandState state, string? result, string? error,
        DateTimeOffset now, CancellationToken cancellationToken) {
        _reported = new Reported(id, state, result, error, now);
        try {
            var failure = state == DeviceCommandState.Failed ? DeviceErrors.CommandUnsuccessful(state, error) : null;
            for (var attempt = 0; attempt < Attempts; attempt++) {
                if ((await queue.EndTakenAsync(id, deviceId, failure, cancellationToken).ConfigureAwait(false)).IsSuccess) return;

                // What sent it was rolled back, and the device did it all the same: the message goes, the outcome counts.
                var command = await FindCommandAsync(id, cancellationToken).ConfigureAwait(false);
                if (command is not { State: DeviceCommandState.Waiting } || command.DeviceId != deviceId) return;
                if (await queue.CancelWaitingAsync(id, cancellationToken).ConfigureAwait(false) != MessageChange.Running) return;
            }
        }
        finally {
            _reported = null;
        }
    }

    /// <summary>
    /// Writes to the record how the message of a command ended, in the transaction that ends it, and tells who wants to know.
    /// </summary>
    public async ValueTask EndedAsync(MessageEnd end, CancellationToken cancellationToken) {
        var outcome = _reported is { } reported && reported.Id == end.Id
            ? reported
            : new Reported(end.Id, DeviceCommandMessages.StateOf(end.Outcome), null, null, DeviceTimes.Now(time));
        var row = await session.QueryFirstOrDefaultAsync<DeviceCommandRow>(
                $"""
                 UPDATE {DeviceCommandRow.Table}
                 SET state = {(short)outcome.State}, result = {outcome.Result}::json, error = {outcome.Error}, ended_at = {outcome.At}
                 WHERE id = {end.Id} AND state < 3 RETURNING *
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return;

        var ended = row.ToEntry();
        if (Bus is { } bus) await bus.PublishAsync(ended.ToEvent(), cancellationToken).ConfigureAwait(false);
        Announce(ended.DeviceId, ended.TenantId);
        Wake(ended.DeviceId);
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

    private sealed record Reported(Guid Id, DeviceCommandState State, string? Result, string? Error, DateTimeOffset At);
}
