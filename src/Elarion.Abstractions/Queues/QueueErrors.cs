namespace Elarion.Abstractions.Queues;

/// <summary>The codes of the errors the queue itself gives a message.</summary>
public static class QueueErrors {
    /// <summary>The handler asked to wait longer than the message may be postponed in all.</summary>
    public const string PostponedTooLong = "queue.postponed_too_long";

    /// <summary>The call was cut off: its worker died, lost its lease or stopped.</summary>
    public const string Lost = "queue.lost";

    /// <summary>The handler threw.</summary>
    public const string Exception = "queue.exception";
}
