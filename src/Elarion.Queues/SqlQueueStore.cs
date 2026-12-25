using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;

namespace Elarion.Queues;

/// <summary><see cref="IQueueStore"/> on the scope's SQL session.</summary>
internal sealed class SqlQueueStore(
    ISqlSession session, IUnitOfWork unitOfWork, QueueCatalog catalog, IServiceProvider services, TimeProvider time) : IQueueStore {
    /// <inheritdoc />
    public async ValueTask EnqueueAsync(StoredMessage message, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        var now = time.GetUtcNow();
        await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_queue_messages (id, name, body, state, due_on_utc, attempt, losses, enqueued_on_utc)
                 VALUES ({message.Id}, {message.Name}, {message.Body}, 'waiting', {message.DueAt ?? now}, 0, 0, {now})
                 """, ct)
            .ConfigureAwait(false);
    }

    internal async ValueTask EnqueueManyAsync(string name, string[] bodies, CancellationToken ct) {
        if (bodies.Length == 0) return;

        var now = time.GetUtcNow();
        var ids = new Guid[bodies.Length];
        for (var i = 0; i < ids.Length; i++) ids[i] = Guid.CreateVersion7(now);
        // A microsecond apart, so they are due in their order: ids of one millisecond are in none.
        await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_queue_messages (id, name, body, state, due_on_utc, attempt, losses, enqueued_on_utc)
                 SELECT m.id, {name}, m.body, 'waiting', {now} + (m.n - {bodies.Length}) * interval '1 microsecond', 0, 0, {now}
                 FROM unnest({SqlArray.Of(ids)}, {SqlArray.Of(bodies)}) WITH ORDINALITY AS m(id, body, n)
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MessageInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return [];

        var rows = await session.QueryAsync<MessageRow>(
            $"{MessageRow.Select} WHERE id = ANY({SqlArray.Of(ids)})", ct).ConfigureAwait(false);
        return [.. rows.Select(static row => new MessageInfo(row.Id, StateOf(row.State), row.DueOnUtc, row.Attempt, row.Error))];
    }

    /// <inheritdoc />
    public async ValueTask<MessageChange> MoveAsync(Guid id, DateTimeOffset dueAt, CancellationToken ct = default) {
        var moved = await session.ExecuteAsync(
                $"UPDATE elarion_queue_messages SET due_on_utc = {dueAt} WHERE id = {id} AND state = 'waiting'", ct)
            .ConfigureAwait(false);
        return moved > 0 ? MessageChange.Made : await WhyNotAsync(id, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<MessageChange> RetryAsync(Guid id, CancellationToken ct = default) {
        var retried = await session.ExecuteAsync(
                $"""
                 UPDATE elarion_queue_messages SET state = 'waiting', due_on_utc = {time.GetUtcNow()}, attempt = 0
                 WHERE id = {id} AND state = 'dead'
                 """, ct)
            .ConfigureAwait(false);
        return retried > 0 ? MessageChange.Made : await WhyNotAsync(id, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<MessageChange> CancelAsync(Guid id, CancellationToken ct = default) {
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var row = await session.QueryFirstOrDefaultAsync<MessageRow>(
            $"DELETE FROM elarion_queue_messages WHERE id = {id} AND state <> 'running' RETURNING *", ct).ConfigureAwait(false);
        if (row is not null && catalog.Find(row.Name)?.EndedAsync is { } ended)
            await ended(services, new MessageEnd(row.Id, row.Name, MessageOutcome.Cancelled, row.Attempt, row.Error), ct)
                .ConfigureAwait(false);

        await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return row is not null ? MessageChange.Made : await WhyNotAsync(id, ct).ConfigureAwait(false);
    }

    private async ValueTask<MessageChange> WhyNotAsync(Guid id, CancellationToken ct) {
        var state = await session.QueryValueOrDefaultAsync<string?>(
            $"SELECT state FROM elarion_queue_messages WHERE id = {id}", ct).ConfigureAwait(false);
        return state == MessageStates.Running ? MessageChange.Running : MessageChange.NotApplicable;
    }

    private static MessageState StateOf(string state) {
        return state switch {
            MessageStates.Waiting => MessageState.Waiting,
            MessageStates.Running => MessageState.Running,
            _ => MessageState.Dead
        };
    }
}

/// <summary><see cref="IQueue{T}"/> on the scope's SQL session.</summary>
internal sealed class SqlQueue<T>(SqlQueueStore store, QueueCatalog catalog, IElarionJsonSerialization json) : IQueue<T> where T : class {
    private static readonly EnqueueOptions Now = new();

    /// <inheritdoc />
    public ValueTask<Guid> EnqueueAsync(T message, CancellationToken ct = default) {
        return EnqueueAsync(message, Now, ct);
    }

    /// <inheritdoc />
    public async ValueTask<Guid> EnqueueAsync(T message, EnqueueOptions options, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(options);
        var queue = catalog.For(typeof(T));
        var id = Guid.CreateVersion7();
        await store.EnqueueAsync(
                new StoredMessage { Id = id, Name = queue.Name, Body = queue.Serialize!(message, json.Options), DueAt = options.DueAt }, ct)
            .ConfigureAwait(false);
        return id;
    }

    /// <inheritdoc />
    public ValueTask EnqueueManyAsync(IReadOnlyCollection<T> messages, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(messages);
        var queue = catalog.For(typeof(T));
        return store.EnqueueManyAsync(queue.Name, [.. messages.Select(message => queue.Serialize!(message, json.Options))], ct);
    }
}
