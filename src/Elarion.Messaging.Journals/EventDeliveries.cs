using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;

namespace Elarion.Messaging.Journals;

/// <summary>
/// The consumers of integration events as handlers of the queue <see cref="Queue"/> (spec 0127): the queue runs, retries and
/// keeps each delivery by its own rules, and a handler's transaction ends it.
/// </summary>
internal sealed class EventDeliveries(EventCatalog events, IElarionJsonSerialization json) : IQueueHandlerSource {
    /// <summary>The queue of the deliveries.</summary>
    public const string Queue = "events";

    /// <summary>What the names of the messages start with; the consumer's name follows.</summary>
    public const string Prefix = "event:";

    // Beside the places of the other queues, so an event does not wait for a long message.
    private const int OwnPlaces = 10;

    /// <inheritdoc />
    public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; } = [
        .. events.Consumers.Select(consumer => new QueueHandlerDescriptor {
            Name = NameOf(consumer.Subscription.Name),
            Aliases = [.. consumer.Subscription.Aliases.Select(NameOf)],
            Queues = [Queue],
            OwnPlaces = OwnPlaces,
            OpenAsync = (_, messages, _) => new ValueTask<object>(EventDelivery.Read(messages[0].Body, consumer.Event, json.Options)),
            DispatchAsync = (services, request, ct) => DeliverAsync(services, consumer, (EventDelivery)request, ct)
        })
    ];

    /// <inheritdoc />
    public StoredMessageNames? MessageNames { get; } = new() { Kind = StoredContractKinds.Consumers, Prefix = Prefix };

    public static string NameOf(string consumer) {
        return Prefix + consumer;
    }

    private static async ValueTask<AppError?> DeliverAsync(IServiceProvider services, EventConsumer consumer, EventDelivery delivery,
        CancellationToken ct) {
        var started = Stopwatch.GetTimestamp();
        AppError? error = null;
        var outcome = "exception";
        // A handler reads the message's id also where an operation reads the key its caller sent, to pass it on to a system
        // that recognises a repeated call.
        if ((services.GetService(typeof(IMessageContext)) as IMessageContext)?.MessageId is { } id)
            (services.GetService(typeof(IIdempotencyKeySeed)) as IIdempotencyKeySeed)?.Seed(id.ToString("N"));
        try {
            await consumer.Subscription.InvokeAsync!(services, delivery.Event, delivery, ct).ConfigureAwait(false);
            outcome = "ok";
        }
        catch (EventConsumerFailedException failed) {
            error = failed.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Stopped, which says nothing about the consumer: no invocation is counted.
            outcome = "";
            throw;
        }
        finally {
            if (outcome.Length > 0)
                EventTelemetry.RecordConsumer(consumer.Subscription.EventType.Name, consumer.TypeName, outcome, Stopwatch.GetElapsedTime(started));
        }

        return error;
    }
}
