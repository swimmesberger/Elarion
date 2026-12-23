using System.Diagnostics;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;

namespace Elarion.Jobs;

/// <summary>
/// The deliveries of integration events as jobs (spec 0104, ADR-0232): one job per consumer, whose command is the
/// published event with its message id, so each consumer is run, retried, kept and shown on its own by the rules of every
/// job.
/// </summary>
/// <remarks>
/// Built once from the registered <see cref="EventSubscriptionDescriptor"/>s. The jobs follow the default retry policy, are
/// kept in the store the event was published in, and wait in the queue <see cref="Queue"/>.
/// </remarks>
internal sealed class EventJobs : IJobDescriptorSource {
    /// <summary>The queue of the deliveries.</summary>
    public const string Queue = "events";

    /// <summary>How many deliveries a node runs at once unless the options of the queue say otherwise.</summary>
    public const int DefaultPerNode = 10;

    private static readonly EventConsumerJob[] None = [];

    private readonly Dictionary<Type, EventConsumerJob[]> _byEvent;

    public EventJobs(IEnumerable<EventSubscriptionDescriptor> subscriptions) {
        ArgumentNullException.ThrowIfNull(subscriptions);
        var consumers = subscriptions.Distinct()
            .Where(static subscription => subscription is { Plane: EventPlane.Integration, InvokeAsync: not null })
            .Select(static subscription => new EventConsumerJob(subscription, JobOf(subscription)))
            .ToList();
        _byEvent = consumers.GroupBy(static consumer => consumer.Subscription.EventType)
            .ToDictionary(static group => group.Key, static group => group.ToArray());
        Descriptors = [.. consumers.Select(static consumer => consumer.Job)];
    }

    /// <inheritdoc />
    public IReadOnlyList<JobDescriptor> Descriptors { get; }

    /// <summary>The consumers of <paramref name="eventType"/>, none for an event nobody here consumes.</summary>
    public EventConsumerJob[] ConsumersOf(Type eventType) {
        return _byEvent.TryGetValue(eventType, out var consumers) ? consumers : None;
    }

    private static JobDescriptor JobOf(EventSubscriptionDescriptor subscription) {
        var consumer = subscription.ConsumerType ?? subscription.ServiceType;
        if (string.IsNullOrWhiteSpace(subscription.Name))
            throw new InvalidOperationException(
                $"The consumer '{consumer.FullName}' of the integration event '{subscription.EventType.FullName}' has no "
                + "name its deliveries could be stored under. The build names every [ConsumeEvent]; set "
                + $"{nameof(EventSubscriptionDescriptor)}.{nameof(EventSubscriptionDescriptor.Name)} on one written by hand.");

        var eventType = subscription.EventType;
        return new JobDescriptor {
            Name = subscription.Name,
            Aliases = subscription.Aliases,
            Module = subscription.Module ?? "(none)",
            HandlerType = consumer,
            CommandType = typeof(EventDelivery),
            EventType = eventType,
            Queue = Queue,
            RunsInTransaction = subscription.RunsInTransaction,
            Serialize = (command, json) => ((EventDelivery)command).Serialize(eventType, json),
            Deserialize = (stored, json) => EventDelivery.Deserialize(stored, eventType, json),
            DispatchAsync = (services, command, ct) => DeliverAsync(subscription, consumer.Name, services, (EventDelivery)command, ct)
        };
    }

    // An error the consumer answered is the job's, whose kind says whether trying again can help; what it threw is told as
    // for any job.
    private static async ValueTask<AppError?> DeliverAsync(EventSubscriptionDescriptor subscription, string consumer,
        IServiceProvider services, EventDelivery delivery, CancellationToken ct) {
        var started = Stopwatch.GetTimestamp();
        AppError? error = null;
        var outcome = "exception";
        // A consumer in the handler form has no event context: it reads the message's id where an operation reads the key
        // its caller sent, to pass it on to a system that recognises a repeated call.
        (services.GetService(typeof(IIdempotencyKeySeed)) as IIdempotencyKeySeed)?.Seed(delivery.MessageId.ToString("N"));
        try {
            await subscription.InvokeAsync!(services, delivery.Event, new EventDeliveryContext(delivery), ct)
                .ConfigureAwait(false);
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
                EventTelemetry.RecordConsumer(subscription.EventType.Name, consumer, outcome, Stopwatch.GetElapsedTime(started));
        }

        return error;
    }
}

/// <summary>A consumer of an integration event and the job that delivers the event to it.</summary>
internal sealed record EventConsumerJob(EventSubscriptionDescriptor Subscription, JobDescriptor Job);

/// <summary>
/// The context of a delivery. It is untyped: the worker knows the event's type only at runtime, and a consumer that
/// declares an <see cref="IEventContext{TEvent}"/> gets the typed view the generated registration takes
/// (<see cref="EventContextExtensions.AsTyped{TEvent}"/>).
/// </summary>
internal sealed class EventDeliveryContext(EventDelivery delivery) : IEventContext {
    /// <inheritdoc />
    public object Message => delivery.Event;

    /// <inheritdoc />
    public Guid CorrelationId => delivery.CorrelationId;

    /// <inheritdoc />
    public Guid? MessageId => delivery.MessageId;

    /// <inheritdoc />
    public EventPlane Plane => EventPlane.Integration;
}
