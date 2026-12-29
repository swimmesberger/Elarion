namespace Elarion.Abstractions.Queues;

/// <summary>The codes of the errors the queue itself gives a message.</summary>
public static class QueueErrors {
    /// <summary>The handler asked to wait longer than the message may be postponed in all.</summary>
    public const string PostponedTooLong = "queue.postponed_too_long";

    /// <summary>The call was cut off: its worker died, lost its lease or stopped.</summary>
    public const string Lost = "queue.lost";

    /// <summary>The handler threw.</summary>
    public const string Exception = "queue.exception";

    /// <summary>
    /// No node could read the stored message for an hour: a member it needs is missing or has another shape. Until then it waits,
    /// and uses up no attempt, because a node of another build may read it (ADR-0315). A handler of a single message that cannot read
    /// what the message is about answers it for the same effect, as the alarm of a durable object does.
    /// </summary>
    public const string Unreadable = "queue.unreadable";

    /// <summary>The message did not begin before its expiry (<see cref="QueueAttribute.Expires"/>).</summary>
    public const string Expired = "queue.expired";

    /// <summary>
    /// The message is not taken by the consumer that names it: it never was, it ended, or its time was over and the queue took it
    /// back (<see cref="IOutsideConsumer{T}"/>).
    /// </summary>
    public const string NotTaken = "queue.not_taken";

    /// <summary>Someone cancelled the message while a consumer outside the application had it, so it gets no more time.</summary>
    public const string Cancelled = "queue.cancelled";
}
