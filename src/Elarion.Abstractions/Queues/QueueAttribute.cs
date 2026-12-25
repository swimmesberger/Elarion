namespace Elarion.Abstractions.Queues;

/// <summary>
/// Makes a type the message of a queue (ADR-0268): <see cref="IQueue{T}"/> sends it, and the one handler of it, an
/// <c>IHandler&lt;T&gt;</c> or an <c>IHandler&lt;Batch&lt;T&gt;&gt;</c>, consumes it.
/// </summary>
/// <example>
/// <code>
/// [Queue("mail.send")]
/// public sealed record SendMail(string To, string Text);
/// </code>
/// </example>
/// <param name="name">The name its messages are stored under. It outlives the type's name.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class QueueAttribute(string name) : Attribute {
    /// <summary>The name its messages are stored under.</summary>
    public string Name { get; } = name;

    /// <summary>Former names, whose stored messages this type still reads.</summary>
    public string[] Aliases { get; init; } = [];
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

    /// <summary>How often a message is tried before it is dead.</summary>
    public int MaxAttempts { get; init; } = DefaultMaxAttempts;
}
