namespace Elarion.Abstractions.Queues;

/// <summary>
/// Makes a type the message of a queue (ADR-0275): <see cref="IQueue{T}"/> sends it, and the one handler of it, an
/// <c>IHandler&lt;T&gt;</c> or an <c>IHandler&lt;Batch&lt;T&gt;&gt;</c>, consumes it, or with
/// <see cref="ConsumedOutsideAttribute"/> a program outside the application.
/// </summary>
/// <example>
/// <code>
/// [Queue("mail.send")]
/// public sealed record SendMail(string To, string Text);
///
/// [Queue("media.make-thumbnail", Key = nameof(ImageId), InOrder = true)]
/// public sealed record MakeThumbnail(Guid ImageId, int Width);
/// </code>
/// </example>
/// <param name="name">The name its messages are stored under. It outlives the type's name.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class QueueAttribute(string name) : Attribute {
    /// <summary>The name its messages are stored under.</summary>
    public string Name { get; } = name;

    /// <summary>Former names, whose stored messages this type still reads.</summary>
    public string[] Aliases { get; init; } = [];

    /// <summary>
    /// The member whose value is the message's key, named with <see langword="nameof"/>: a non-nullable string, Guid,
    /// integral type or enum. Two messages of one key never run at the same time, on any node.
    /// </summary>
    public string? Key { get; init; }

    /// <summary>
    /// Whether the messages of a key are handled in the order in which their transactions committed. One that waits for its
    /// retry holds the later ones back, and a dead one does until it is sent again or cancelled.
    /// </summary>
    public bool InOrder { get; init; }

    /// <summary>Whether the later messages of a key in order go on after one that is dead.</summary>
    public bool ContinueAfterFailure { get; init; }

    /// <summary>
    /// What a send does while another message of the key waits; of the queue, when it has no <see cref="Key"/>. A message
    /// that already runs is no waiting one: the new message runs after it.
    /// </summary>
    public OneWaiting OneWaiting { get; init; }

    /// <summary>
    /// How long after it was sent a message may still begin, as a time span (<c>"01:00:00"</c>) or a number with a unit
    /// (<c>"90s"</c>, <c>"15m"</c>, <c>"1h"</c>, <c>"7d"</c>). One that did not begin by then is taken out of the queue with the outcome
    /// <see cref="MessageOutcome.Expired"/>, and one that began in time is handled to its end. Without it a message never expires;
    /// <see cref="EnqueueOptions.ExpiresAt"/> says it for one message.
    /// </summary>
    public string? Expires { get; init; }
}

/// <summary>Whether at most one message of a key waits, and which one (ADR-0275, point 9).</summary>
public enum OneWaiting {
    /// <summary>Any number of messages of a key wait.</summary>
    No,

    /// <summary>The waiting message stays, due at the earlier of the two times.</summary>
    Keep,

    /// <summary>The new message takes the place of the waiting one, with its due time and all attempts.</summary>
    Replace
}

/// <summary>Tunes the handler of a queue's messages; a handler without it uses the defaults.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ConsumeQueueAttribute : Attribute {
    /// <summary>The attempts of a message before it is dead, unless the attribute says otherwise.</summary>
    public const int DefaultMaxAttempts = 10;

    /// <summary>The most messages one call of a <see cref="Batch{T}"/>'s handler gets, unless the attribute says otherwise.</summary>
    public const int DefaultBatchSize = 100;

    /// <summary>The most messages one call gets. A handler of the plain message always gets one.</summary>
    public int BatchSize { get; init; } = DefaultBatchSize;

    /// <summary>How many attempts of a message may fail before it is dead.</summary>
    public int MaxAttempts { get; init; } = DefaultMaxAttempts;
}
