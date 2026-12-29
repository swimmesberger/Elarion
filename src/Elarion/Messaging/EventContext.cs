using System.ComponentModel;
using Elarion.Abstractions.Messaging;

namespace Elarion.Messaging;

/// <summary>
/// The runtime <see cref="IEventContext{TEvent}"/> instance created per publish. A single context
/// is shared by every consumer of one dispatch, so consumers may declare either the non-generic
/// <see cref="IEventContext"/> or the strongly typed <see cref="IEventContext{TEvent}"/>. For the framework's buses.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class EventContext<TEvent>(TEvent message, Guid correlationId, EventPlane plane, Guid? messageId = null)
    : IEventContext<TEvent> {
    /// <inheritdoc />
    public TEvent Message { get; } = message;

    /// <inheritdoc />
    public Guid CorrelationId { get; } = correlationId;

    /// <inheritdoc />
    /// <remarks>
    /// Null on the domain plane, which dispatches inline and has no message. The integration bus in memory assigns one per publish,
    /// so consumers and the inbox see the same stable id as with the durable bus.
    /// </remarks>
    public Guid? MessageId { get; } = messageId;

    /// <inheritdoc />
    public EventPlane Plane { get; } = plane;

    object IEventContext.Message => Message!;
}
