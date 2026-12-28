using Elarion.Abstractions;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.Logging;

namespace Elarion.Queues;

/// <summary><see cref="IOutsideConsumer{T}"/> on the scope's SQL session.</summary>
internal sealed class SqlOutsideConsumer<T>(SqlQueueStore store, QueueCatalog catalog, IElarionJsonSerialization json, IServiceProvider services,
    ILogger<SqlQueueStore> logger) : IOutsideConsumer<T> where T : class {
    // Messages this build cannot read are set aside and passed over; after so many in a row the answer is empty and the next call goes on.
    private const int UnreadableRounds = 10;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TakenMessage<T>>> TakeAsync(string takenBy, TakeOptions? options = null, CancellationToken ct = default) {
        var queue = Consumer();
        var take = options ?? new TakeOptions();
        if (take.Key is { } key) take = take with { Key = QueueKeys.Of(services, queue, key) };
        for (var round = 1;; round++) {
            var rows = await store.TakeRowsAsync(queue.Name, takenBy, take, ct).ConfigureAwait(false);
            var taken = await ReadAsync(queue, takenBy, rows, true, ct).ConfigureAwait(false);
            if (taken.Count > 0 || rows.Count == 0 || round == UnreadableRounds) return taken;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TakenMessage<T>>> ListTakenAsync(string takenBy, MessageKey? key = null, CancellationToken ct = default) {
        var queue = Consumer();
        var rows = await store.ListTakenRowsAsync(queue.Name, takenBy, key is { } value ? QueueKeys.Of(services, queue, value) : null, ct).ConfigureAwait(false);
        return await ReadAsync(queue, takenBy, rows, false, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<Result> ExtendAsync(Guid id, string takenBy, TimeSpan time, CancellationToken ct = default) {
        return store.ExtendAsync(Consumer(), id, takenBy, time, ct);
    }

    /// <inheritdoc />
    public ValueTask<Result> CompleteAsync(Guid id, string takenBy, CancellationToken ct = default) {
        return store.EndTakenAsync(Consumer(), id, takenBy, null, ct);
    }

    /// <inheritdoc />
    public ValueTask<Result> FailAsync(Guid id, string takenBy, AppError error, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(error);
        return store.EndTakenAsync(Consumer(), id, takenBy, error, ct);
    }

    // One this build cannot read waits for a node that can, as it does for a handler: thrown, it would come back with every call and
    // hold up the queue. In a list of what the consumer has, it stays the consumer's, who got it from such a node.
    private async ValueTask<List<TakenMessage<T>>> ReadAsync(QueueHandlerDescriptor queue, string takenBy, List<MessageRow> rows, bool setAside,
        CancellationToken ct) {
        var taken = new List<TakenMessage<T>>(rows.Count);
        foreach (var row in rows) {
            T message;
            try {
                message = (T)queue.Deserialize!(row.Body, json.Options);
            }
            catch (Exception ex) {
                var safe = UnreadablePayloadException.Of(ex, queue.MessageType, json.Options);
                MessageEndings.LogUnreadable(logger, row, safe.Message, safe, store.Now);
                if (setAside) await store.SetAsideTakenAsync(queue, row.Id, takenBy, MessageEndings.Unreadable(row, safe), ct).ConfigureAwait(false);
                continue;
            }

            taken.Add(new TakenMessage<T> {
                Id = row.Id, Message = message, Attempt = row.Attempt, TraceParent = row.TraceParent, TakenUntil = row.TakenUntil!.Value
            });
        }

        return taken;
    }

    private static QueueHandlerDescriptor Outside(QueueHandlerDescriptor queue) {
        return queue.Outside
            ? queue
            : throw new InvalidOperationException(
                $"The queue '{queue.Name}' has a handler in this application, so nobody outside takes its messages. Mark the message with "
                + "[ConsumedOutside] and remove the handler.");
    }

    private QueueHandlerDescriptor Consumer() {
        return Outside(catalog.For(typeof(T)));
    }
}
