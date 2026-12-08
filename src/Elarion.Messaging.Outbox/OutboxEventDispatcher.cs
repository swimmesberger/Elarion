using System.Diagnostics;
using System.Text.Json;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Messaging.Outbox;

/// <summary>The result of attempting one persisted target-group delivery.</summary>
internal enum OutboxDispatchOutcome {
    /// <summary>Every consumer in the target group ran to completion.</summary>
    Delivered,

    /// <summary>
    /// The delivery could not be dispatched and never will be — its consumer selection and event type do not resolve
    /// to compatible registered consumers, or its payload deserialized to <see langword="null"/>. Retrying would
    /// only spin, so the delivery worker parks it for inspection rather than retrying it.
    /// </summary>
    Unresolvable
}

/// <summary>
/// Resolves and invokes the integration-event consumers for a persisted <see cref="OutboxMessage"/> without runtime
/// type discovery beyond constructing the typed event context.
/// </summary>
/// <remarks>
/// Built once as a singleton from the registered <see cref="EventSubscriptionDescriptor"/>s. The event type is
/// resolved from the targeted consumer descriptors. A delivery whose consumer selection and event type do not resolve
/// to compatible descriptors — or whose payload deserializes to <see langword="null"/> — is
/// <see cref="OutboxDispatchOutcome.Unresolvable"/>: it can never be delivered (an event-type rename or dropped
/// consumer would otherwise silently discard every in-flight event), so it is logged at <see cref="LogLevel.Error"/>
/// and parked for inspection by the delivery worker rather than being silently finalized as delivered.
/// </remarks>
internal sealed class OutboxEventDispatcher {
    private readonly ILogger<OutboxEventDispatcher> _logger;
    private readonly JsonSerializerOptions _serializerOptions;
    private readonly OutboxConsumerCatalog _consumerCatalog;

    /// <summary>Builds the integration-event consumer index from the registered descriptors.</summary>
    public OutboxEventDispatcher(
        OutboxConsumerCatalog consumerCatalog,
        OutboxOptions options,
        IElarionJsonSerialization jsonSerialization,
        ILogger<OutboxEventDispatcher> logger) {
        ArgumentNullException.ThrowIfNull(consumerCatalog);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(jsonSerialization);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _serializerOptions = options.SerializerOptions ?? jsonSerialization.Options;
        _consumerCatalog = consumerCatalog;
    }

    /// <summary>
    /// Deserializes the envelope once and invokes its ordered consumer group.
    /// </summary>
    /// <returns>
    /// <see cref="OutboxDispatchOutcome.Delivered"/> when the consumers ran; <see cref="OutboxDispatchOutcome.Unresolvable"/>
    /// when the consumer selection and event type resolve to no compatible descriptor or the payload deserializes to
    /// <see langword="null"/> — both logged at <see cref="LogLevel.Error"/> because a retry can never resolve them.
    /// </returns>
    public async ValueTask<OutboxDispatchOutcome> DispatchAsync(
        IServiceProvider serviceProvider,
        OutboxMessage message,
        CancellationToken ct) {
        EventSubscriptionDescriptor[] consumers;
        Type eventType;
        if (message.ConsumerIdsJson is null) {
            if (!_consumerCatalog.TryGetConsumerArray(message.EventType, out consumers)
                || consumers.Length == 0) {
                _logger.LogError(
                    "Outbox delivery group {GroupId} for message {MessageId} has no registered consumers for event type '{EventType}'; parking it for inspection.",
                    message.Id,
                    message.MessageId,
                    message.EventType);
                return OutboxDispatchOutcome.Unresolvable;
            }

            eventType = consumers[0].EventType;
        }
        else {
            string[] consumerIds;
            try {
                consumerIds = OutboxConsumerIds.Deserialize(message.ConsumerIdsJson);
            }
            catch (JsonException ex) {
                _logger.LogError(
                    ex,
                    "Outbox delivery group {GroupId} for message {MessageId} has malformed consumer identities; parking it for inspection.",
                    message.Id,
                    message.MessageId);
                return OutboxDispatchOutcome.Unresolvable;
            }

            if (consumerIds.Length == 0) {
                _logger.LogError(
                    "Outbox delivery group {GroupId} for message {MessageId} targets no consumers; parking it for inspection.",
                    message.Id,
                    message.MessageId);
                return OutboxDispatchOutcome.Unresolvable;
            }

            consumers = new EventSubscriptionDescriptor[consumerIds.Length];
            Type? resolvedEventType = null;
            for (var index = 0; index < consumerIds.Length; index++) {
                var consumerId = consumerIds[index];
                if (!_consumerCatalog.TryGetConsumer(consumerId, out var descriptor)
                    || descriptor.EventType.FullName != message.EventType) {
                    _logger.LogError(
                        "Outbox delivery group {GroupId} for message {MessageId} targets unknown consumer '{ConsumerId}' or an incompatible event type '{EventType}'; parking it for inspection.",
                        message.Id,
                        message.MessageId,
                        consumerId,
                        message.EventType);
                    return OutboxDispatchOutcome.Unresolvable;
                }

                resolvedEventType ??= descriptor.EventType;
                consumers[index] = descriptor;
            }

            eventType = resolvedEventType!;
        }

        var instance = JsonSerializer.Deserialize(message.Payload, _serializerOptions.GetTypeInfo(eventType));
        if (instance is null) {
            _logger.LogError(
                "Outbox message {MessageId} of type '{EventType}' deserialized to null; parking its target group for inspection.",
                message.MessageId,
                message.EventType);
            return OutboxDispatchOutcome.Unresolvable;
        }

        // Seed the logical message id as the delivery scope's idempotency key: the inbox decorator on handler-form
        // consumers (ADR-0022) claims it per (consumer, message), and it is stable across redeliveries — unlike
        // the correlation id, which is a tracing identifier. Soft-resolved so a host without idempotency wiring
        // simply delivers un-deduped, as before the inbox existed.
        serviceProvider.GetService<IIdempotencyKeySeed>()?.Seed(message.MessageId.ToString("N"));

        var context = new OutboxEventContext(instance, message.CorrelationId, message.MessageId);
        foreach (var descriptor in consumers) {
            var startTimestamp = Stopwatch.GetTimestamp();
            try {
                // The consumer runs as its own module's code (ADR-0172); the dispatch around it runs as the application.
                using (ModuleCode.EnterIfTracked(serviceProvider, descriptor.ServiceType))
                    await descriptor.InvokeAsync!(serviceProvider, instance, context, ct).ConfigureAwait(false);
                EventTelemetry.RecordConsumer(
                    eventType.Name, descriptor.ServiceType.Name, "ok",
                    Stopwatch.GetElapsedTime(startTimestamp));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                EventTelemetry.RecordConsumer(
                    eventType.Name, descriptor.ServiceType.Name, "exception",
                    Stopwatch.GetElapsedTime(startTimestamp));
                throw;
            }
        }

        return OutboxDispatchOutcome.Delivered;
    }
}

/// <summary>
/// The delivery-tier <see cref="IEventContext"/> of an outbox-delivered integration event. It is untyped: the worker
/// knows the event type only at runtime, and a consumer that declares an <see cref="IEventContext{TEvent}"/> parameter
/// receives the typed view the generated registration takes (<see cref="EventContextExtensions.AsTyped{TEvent}"/>).
/// </summary>
internal sealed class OutboxEventContext(object message, Guid correlationId, Guid messageId) : IEventContext {
    public object Message { get; } = message;

    public Guid CorrelationId { get; } = correlationId;

    public Guid? MessageId { get; } = messageId;

    public EventPlane Plane => EventPlane.Integration;
}
