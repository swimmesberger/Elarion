namespace Elarion.Abstractions.Queues;

/// <summary>Sends the messages of one queue (ADR-0268).</summary>
/// <remarks>
/// A message is written on the scope's SQL session, so it commits or rolls back with the caller's other writes.
/// </remarks>
/// <typeparam name="T">The message, a class with <see cref="QueueAttribute"/>.</typeparam>
public interface IQueue<in T> where T : class {
    /// <summary>Sends <paramref name="message"/>, due now.</summary>
    /// <returns>The message's id.</returns>
    ValueTask<Guid> EnqueueAsync(T message, CancellationToken ct = default);

    /// <summary>Sends <paramref name="message"/> as <paramref name="options"/> say.</summary>
    /// <returns>The message's id.</returns>
    ValueTask<Guid> EnqueueAsync(T message, EnqueueOptions options, CancellationToken ct = default);

    /// <summary>Sends many messages in one statement, due in their order.</summary>
    ValueTask EnqueueManyAsync(IReadOnlyCollection<T> messages, CancellationToken ct = default);
}

/// <summary>How one message is sent.</summary>
public sealed record EnqueueOptions {
    /// <summary>When the message is due; now when it is <see langword="null"/>.</summary>
    public DateTimeOffset? DueAt { get; init; }
}
