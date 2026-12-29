using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Queues;

/// <summary><see cref="IQueueControl"/> on the scope's SQL session.</summary>
internal sealed class SqlQueueControl(IServiceProvider services, QueueCatalog catalog, QueueDatabase database, TimeProvider time) : IQueueControl {
    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<QueueInfo>> ListAsync(CancellationToken ct = default) {
        await using var store = QueueStoreCall.Open(services);
        var now = time.GetUtcNow();
        var tenant = TenantLabel.Matches(store.Tenant);
        var counts = await store.Session.QueryAsync<StateCount>(
                $"""
                 SELECT queue, state, count(*) AS messages, min(CASE WHEN state = 'waiting' AND due_on_utc <= {now} THEN due_on_utc END) AS oldest_due
                 FROM {store.Tables.M} WHERE 1 = 1{tenant} GROUP BY queue, state
                 """, ct)
            .ConfigureAwait(false);
        var behindDead = await store.Session.QueryAsync<StateCount>(
                $"""
                 SELECT queue, state, count(*) AS messages, NULL AS oldest_due FROM {store.Tables.M}
                 WHERE state = 'blocked'{tenant}
                   AND key IN (SELECT d.key FROM {store.Tables.M} d WHERE d.state = 'dead' AND d.order_no > 0)
                 GROUP BY queue, state
                 """, ct)
            .ConfigureAwait(false);
        var states = await store.Session.QueryAsync<QueueStateRow>($"SELECT * FROM {store.Tables.S}", ct).ConfigureAwait(false);
        var heldKeys = await store.Session.QueryAsync<HeldKeyCount>(
                $"SELECT queue, count(*) AS keys FROM {store.Tables.K} WHERE held_until > {now} GROUP BY queue", ct)
            .ConfigureAwait(false);
        return [
            .. catalog.Queues.Select(static queue => queue.Name).Concat(catalog.OutsideQueues).Concat(counts.Select(static count => count.Queue))
                .Concat(states.Select(static state => state.Queue)).Concat(heldKeys.Select(static held => held.Queue)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(queue => {
                    var state = states.Find(row => row.Queue == queue);
                    var held = state?.HeldUntil > now;
                    return new QueueInfo {
                        Queue = queue, IsConsumed = catalog.IsConsumed(queue), Waiting = Count(counts, queue, MessageStates.Waiting),
                        Blocked = Count(counts, queue, MessageStates.Blocked), Running = Count(counts, queue, MessageStates.Running),
                        Dead = Count(counts, queue, MessageStates.Dead), BehindDead = Count(behindDead, queue, MessageStates.Blocked),
                        OldestDueAt = counts.Find(count => count.Queue == queue && count.State == MessageStates.Waiting)?.OldestDue,
                        PausedAt = state?.PausedOnUtc, PauseNote = state?.PauseNote, HeldUntil = held ? state!.HeldUntil : null,
                        HoldReason = held ? state!.HoldReason : null, HeldKeys = heldKeys.Find(count => count.Queue == queue)?.Keys ?? 0
                    };
                })
        ];
    }

    private static long Count(List<StateCount> counts, string queue, string state) {
        return counts.Find(count => count.Queue == queue && count.State == state)?.Messages ?? 0;
    }

    /// <inheritdoc />
    public async ValueTask PauseAsync(string queue, string? note = null, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        await using var store = QueueStoreCall.Open(services);
        await store.Session.ExecuteAsync(
                $"""
                 INSERT INTO {store.Tables.S} AS s (queue, paused_on_utc, pause_note) VALUES ({queue}, {time.GetUtcNow()}, {note})
                 ON CONFLICT (queue) DO UPDATE SET paused_on_utc = coalesce(s.paused_on_utc, excluded.paused_on_utc), pause_note = excluded.pause_note
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(string queue, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        await using var store = QueueStoreCall.Open(services);
        var resumed = await store.Session.ExecuteAsync($"DELETE FROM {store.Tables.S} WHERE queue = {queue}", ct).ConfigureAwait(false) > 0;
        if (resumed) store.Services.GetRequiredService<QueueCommitted>().Resumed(store.Key, queue);
        return resumed;
    }

    /// <inheritdoc />
    public async ValueTask HoldAsync(string queue, DateTimeOffset until, string? reason = null, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        await using var store = QueueStoreCall.Open(services);
        await MessageEndings.HoldQueueAsync(store.Session, store.Tables, queue, until, reason, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask HoldKeyAsync(string queue, MessageKey key, DateTimeOffset until, string? reason = null, CancellationToken ct = default) {
        var stored = Stored(queue, key);
        await using var store = QueueStoreCall.Open(services);
        await MessageEndings.HoldKeyAsync(store.Session, store.Tables, queue, stored, until, reason, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeKeyAsync(string queue, MessageKey key, CancellationToken ct = default) {
        var stored = Stored(queue, key);
        await using var store = QueueStoreCall.Open(services);
        // One that is over holds nothing any more, and the upkeep deletes it when it has the time.
        var resumed = await store.Session.ExecuteAsync(
                $"DELETE FROM {store.Tables.K} WHERE queue = {queue} AND key = {stored} AND held_until > {time.GetUtcNow()}", ct)
            .ConfigureAwait(false) > 0;
        if (resumed) store.Services.GetRequiredService<QueueCommitted>().Resumed(store.Key, queue);
        return resumed;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<HeldKey>> FindHeldKeysAsync(string queue, IReadOnlyCollection<MessageKey> keys,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(keys);
        var asked = keys.Distinct().ToDictionary(key => Stored(queue, key), StringComparer.Ordinal);
        if (asked.Count == 0) return [];

        await using var store = QueueStoreCall.Open(services);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var held = await store.Session.QueryAsync<HeldKeyRow>(
                $"""
                 SELECT key, held_until, hold_reason FROM {store.Tables.K}
                 WHERE queue = {queue} AND key {sql.In(asked.Keys)} AND held_until > {time.GetUtcNow()} ORDER BY held_until, key
                 """, ct)
            .ConfigureAwait(false);
        return [.. held.Select(row => new HeldKey(asked[row.Key], row.HeldUntil, row.HoldReason))];
    }

    // A generated consumer stores the name of its queue and the tenant before the value; a layer's key is stored as it is.
    private string Stored(string queue, MessageKey key) {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentException.ThrowIfNullOrEmpty(key.Text, nameof(key));
        if (!catalog.MayHaveKeys(queue))
            throw new InvalidOperationException(
                $"The messages of the queue '{queue}' have no key, so none can be held. Name a member with [Queue(…, Key = nameof(…))], or hold "
                + "the whole queue with HoldAsync.");

        return catalog.Find(queue) is { KeyOf: not null } consumer ? QueueKeys.Of(services, consumer, key) : key.Text;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DeadMessageInfo>> ListDeadAsync(string queue, int count = 100, Guid? after = null,
        CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        await using var store = QueueStoreCall.Open(services);
        // Ids of version 7 are in the order of their making.
        var from = after is { } id ? new SqlStatement($" AND id > {id}") : SqlStatement.Empty;
        var rows = await store.Session.QueryAsync<MessageRow>(
                $"""
                 SELECT * FROM {store.Tables.M} WHERE queue = {queue} AND state = 'dead'{TenantLabel.Matches(store.Tenant)}{from}
                 ORDER BY id LIMIT {count}
                 """, ct)
            .ConfigureAwait(false);
        return [.. rows.Select(static row => new DeadMessageInfo { Message = row.ToInfo(), Body = row.Body })];
    }

    /// <inheritdoc />
    public async ValueTask<DeadMessageInfo?> FindDeadAsync(Guid id, CancellationToken ct = default) {
        await using var store = QueueStoreCall.Open(services);
        var row = await store.Session.QueryFirstOrDefaultAsync<MessageRow>(
                $"SELECT * FROM {store.Tables.M} WHERE id = {id} AND state = 'dead'{TenantLabel.Matches(store.Tenant)}", ct)
            .ConfigureAwait(false);
        return row is null ? null : new DeadMessageInfo { Message = row.ToInfo(), Body = row.Body };
    }
}
