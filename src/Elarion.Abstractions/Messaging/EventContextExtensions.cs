namespace Elarion.Abstractions.Messaging;

/// <summary>Converts an <see cref="IEventContext"/> to its strongly typed form.</summary>
public static class EventContextExtensions {
    /// <summary>
    /// Returns <paramref name="context"/> as an <see cref="IEventContext{TEvent}"/>: the context itself when the bus
    /// created it typed, otherwise a typed view over it. A bus that knows the event type only at runtime — the durable one
    /// delivering a stored event — creates an untyped context, and the generated consumer registration calls this
    /// for a consumer that declares an <see cref="IEventContext{TEvent}"/> parameter, so no bus needs reflection to
    /// build a typed context.
    /// </summary>
    /// <typeparam name="TEvent">The event type the consumer handles.</typeparam>
    /// <param name="context">The context of the delivery.</param>
    /// <returns>The typed context.</returns>
    /// <exception cref="InvalidCastException">The context's message is not a <typeparamref name="TEvent"/>.</exception>
    public static IEventContext<TEvent> AsTyped<TEvent>(this IEventContext context) {
        ArgumentNullException.ThrowIfNull(context);
        return context as IEventContext<TEvent> ?? new TypedEventContext<TEvent>(context, (TEvent)context.Message);
    }

    private sealed class TypedEventContext<TEvent>(IEventContext inner, TEvent message) : IEventContext<TEvent> {
        public TEvent Message { get; } = message;

        public Guid CorrelationId => inner.CorrelationId;

        public Guid? MessageId => inner.MessageId;

        public EventPlane Plane => inner.Plane;

        object IEventContext.Message => inner.Message;
    }
}
