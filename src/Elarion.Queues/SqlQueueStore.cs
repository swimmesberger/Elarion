using System.Data.Common;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;

namespace Elarion.Queues;

/// <summary><see cref="IQueueStore"/> on the scope's SQL session.</summary>
internal sealed class SqlQueueStore(
    ISqlSession session, IUnitOfWork unitOfWork, QueueCatalog catalog, IServiceProvider services, TimeProvider time) : IQueueStore {
    /// <inheritdoc />
    public async ValueTask<EnqueuedMessage> EnqueueAsync(StoredMessage message, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        if (message.InOrder && (message.Key is null || message.OneWaiting != OneWaiting.No))
            throw new ArgumentException("A message in order needs a key, and any number of messages of the key may wait.", nameof(message));

        if (message.OneWaiting != OneWaiting.No)
            return (await EnqueueOneWaitingAsync(message.Name, message.OneWaiting, [message], ct).ConfigureAwait(false))[0];

        var now = time.GetUtcNow();
        long? order = message.InOrder ? MessageOrder.AskForPlace : null;
        await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_queue_messages (id, name, body, state, due_on_utc, attempt, losses, enqueued_on_utc, key, order_no,
                     order_continues, one_waiting)
                 VALUES ({message.Id}, {message.Name}, {message.Body}, 'waiting', {message.DueAt ?? now}, 0, 0, {now}, {message.Key}, {order},
                     {message.ContinueAfterFailure}, false)
                 """, ct)
            .ConfigureAwait(false);
        return new EnqueuedMessage(message.Id, EnqueueOutcome.Added);
    }

    internal async ValueTask EnqueueManyAsync(QueueHandlerDescriptor queue, IReadOnlyList<(string Body, string? Key)> messages,
        CancellationToken ct) {
        if (messages.Count == 0) return;

        var now = time.GetUtcNow();
        if (queue.OneWaiting != OneWaiting.No) {
            // Of the messages of one key only one can wait: the first under Keep, the last under Replace. In the order of the
            // keys, so two of these sends do not wait for each other.
            var single = messages.GroupBy(static message => message.Key, StringComparer.Ordinal)
                .OrderBy(static group => group.Key, StringComparer.Ordinal)
                .Select(group => queue.OneWaiting == OneWaiting.Keep ? group.First() : group.Last())
                .Select(message => new StoredMessage {
                    Id = Guid.CreateVersion7(now), Name = queue.Name, Body = message.Body, Key = message.Key
                });
            await EnqueueOneWaitingAsync(queue.Name, queue.OneWaiting, [.. single], ct).ConfigureAwait(false);
            return;
        }

        var ids = new Guid[messages.Count];
        for (var i = 0; i < ids.Length; i++) ids[i] = Guid.CreateVersion7(now);
        long? order = queue.InOrder ? MessageOrder.AskForPlace : null;
        // A microsecond apart, so they are due in their order: ids of one millisecond are in none. Written key by key, so two
        // sends take the locks of their keys in one order.
        await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_queue_messages (id, name, body, state, due_on_utc, attempt, losses, enqueued_on_utc, key, order_no,
                     order_continues, one_waiting)
                 SELECT m.id, {queue.Name}, m.body, 'waiting', {now} + (m.n - {messages.Count}) * interval '1 microsecond', 0, 0, {now},
                     nullif(m.key, ''), {order}, {queue.ContinueAfterFailure}, false
                 FROM unnest({SqlArray.Of(ids)}, {SqlArray.Of(messages.Select(static message => message.Body))},
                     {SqlArray.Of(messages.Select(static message => message.Key ?? ""))}) WITH ORDINALITY AS m(id, body, key, n)
                 ORDER BY m.key, m.n
                 """, ct)
            .ConfigureAwait(false);
    }

    // The unique index over the waiting ones decides between two sends, and between a send and a message that waits again.
    private async ValueTask<EnqueuedMessage[]> EnqueueOneWaitingAsync(string name, OneWaiting rule, StoredMessage[] messages, CancellationToken ct) {
        var now = time.GetUtcNow();
        var keeps = rule == OneWaiting.Keep;
        // One that waits under a former name counts too: it takes the name the index compares.
        if (catalog.Find(name) is { Aliases: { Count: > 0 } aliases } queue && queue.Name == name)
            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_queue_messages m SET name = {name}
                     WHERE m.name = ANY({SqlArray.Of(aliases)}) AND m.state = 'waiting' AND m.one_waiting
                       AND NOT EXISTS (SELECT 1 FROM elarion_queue_messages w WHERE w.name = {name} AND w.state = 'waiting'
                                       AND w.one_waiting AND coalesce(w.key, '') = coalesce(m.key, ''))
                     """, ct)
                .ConfigureAwait(false);

        var outcomes = new EnqueuedMessage[messages.Length];
        for (var i = 0; i < messages.Length; i++) {
            var message = messages[i];
            var due = message.DueAt ?? now;
            var written = await session.QueryFirstOrDefaultAsync<WrittenMessage>(
                    $"""
                     INSERT INTO elarion_queue_messages AS m (id, name, body, state, due_on_utc, attempt, losses, enqueued_on_utc, key,
                         order_continues, one_waiting)
                     VALUES ({message.Id}, {name}, {message.Body}, 'waiting', {due}, 0, 0, {now}, {message.Key}, false, true)
                     ON CONFLICT (name, coalesce(key, '')) WHERE state = 'waiting' AND one_waiting DO UPDATE
                     SET due_on_utc = CASE WHEN {keeps} THEN least(m.due_on_utc, excluded.due_on_utc) ELSE excluded.due_on_utc END,
                         body = CASE WHEN {keeps} THEN m.body ELSE excluded.body END,
                         attempt = CASE WHEN {keeps} THEN m.attempt ELSE 0 END,
                         losses = CASE WHEN {keeps} THEN m.losses ELSE 0 END,
                         error = CASE WHEN {keeps} THEN m.error END
                     RETURNING m.id, m.xmax = 0 AS added
                     """, ct)
                .ConfigureAwait(false) ?? throw new InvalidOperationException("The insert of a message answered no row.");
            outcomes[i] = new EnqueuedMessage(written.Id,
                written.Added ? EnqueueOutcome.Added : keeps ? EnqueueOutcome.Kept : EnqueueOutcome.Replaced);
        }

        return outcomes;
    }

    /// <inheritdoc />
    public async ValueTask<bool> BringForwardAsync(string name, string key, DateTimeOffset dueAt, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(key);
        IReadOnlyCollection<string> names = catalog.Find(name) is { } queue ? [queue.Name, .. queue.Aliases] : [name];
        return await session.ExecuteAsync(
                   $"""
                    UPDATE elarion_queue_messages SET due_on_utc = least(due_on_utc, {dueAt})
                    WHERE key = {key} AND name = ANY({SqlArray.Of(names)}) AND state IN ('waiting', 'blocked')
                    """, ct)
               .ConfigureAwait(false) > 0;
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
                $"UPDATE elarion_queue_messages SET due_on_utc = {dueAt} WHERE id = {id} AND state IN ('waiting', 'blocked')", ct)
            .ConfigureAwait(false);
        return moved > 0 ? MessageChange.Made : await WhyNotAsync(id, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<MessageChange> RetryAsync(Guid id, CancellationToken ct = default) {
        // One that gave its place up goes behind the messages of its key that wait; one that kept it is still the first.
        var retried = 0;
        var alone = await TryUniqueAsync(async token => retried = await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_queue_messages SET state = 'waiting', due_on_utc = {time.GetUtcNow()}, attempt = 0, losses = 0,
                         order_no = CASE WHEN order_no < 0 THEN {MessageOrder.AskForPlace} ELSE order_no END
                     WHERE id = {id} AND state = 'dead'
                     """, token)
                .ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        if (!alone) return MessageChange.AnotherWaits;

        return retried > 0 ? MessageChange.Made : await WhyNotAsync(id, ct).ConfigureAwait(false);
    }

    // Under a savepoint of the caller's transaction, so a newer message that waits leaves it usable: false then.
    private async ValueTask<bool> TryUniqueAsync(Func<CancellationToken, Task> write, CancellationToken ct) {
        const string savepoint = "elarion_queue_unique";
        var transaction = session.CurrentTransaction;
        if (transaction is not null) await transaction.SaveAsync(savepoint, ct).ConfigureAwait(false);
        try {
            await write(ct).ConfigureAwait(false);
        }
        catch (DbException ex) when (IsUniqueViolation(ex)) {
            if (transaction is not null) await transaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        if (transaction is not null) await transaction.ReleaseAsync(savepoint, ct).ConfigureAwait(false);
        return true;
    }

    internal static bool IsUniqueViolation(Exception exception) {
        return exception is DbException { SqlState: "23505" };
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
            MessageStates.Blocked => MessageState.Blocked,
            MessageStates.Running => MessageState.Running,
            _ => MessageState.Dead
        };
    }
}

/// <summary><see cref="IQueue{T}"/> on the scope's SQL session.</summary>
internal sealed class SqlQueue<T>(SqlQueueStore store, QueueCatalog catalog, IElarionJsonSerialization json, TimeProvider time)
    : IQueue<T> where T : class {
    private static readonly EnqueueOptions Now = new();

    /// <inheritdoc />
    public ValueTask<EnqueuedMessage> EnqueueAsync(T message, CancellationToken ct = default) {
        return EnqueueAsync(message, Now, ct);
    }

    /// <inheritdoc />
    public ValueTask<EnqueuedMessage> EnqueueAsync(T message, EnqueueOptions options, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(options);
        var queue = catalog.For(typeof(T));
        return store.EnqueueAsync(new StoredMessage {
            Id = Guid.CreateVersion7(), Name = queue.Name, Body = queue.Serialize!(message, json.Options), DueAt = options.DueAt,
            Key = queue.KeyOf?.Invoke(message), InOrder = queue.InOrder, ContinueAfterFailure = queue.ContinueAfterFailure,
            OneWaiting = queue.OneWaiting
        }, ct);
    }

    /// <inheritdoc />
    public ValueTask EnqueueManyAsync(IReadOnlyCollection<T> messages, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(messages);
        var queue = catalog.For(typeof(T));
        return store.EnqueueManyAsync(queue,
            [.. messages.Select(message => (queue.Serialize!(message, json.Options), queue.KeyOf?.Invoke(message)))], ct);
    }

    /// <inheritdoc />
    public ValueTask<bool> BringForwardAsync(MessageKey key, DateTimeOffset? dueAt = null, CancellationToken ct = default) {
        var queue = catalog.For(typeof(T));
        if (queue.KeyOf is null)
            throw new InvalidOperationException($"The queue '{queue.Name}' has no key; name a member with [Queue(…, Key = nameof(…))].");

        // As the generated key: the queue's name, then the value.
        return store.BringForwardAsync(queue.Name, $"{queue.Name}:{key.Text}", dueAt ?? time.GetUtcNow(), ct);
    }
}
