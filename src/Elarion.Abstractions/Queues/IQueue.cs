using System.Globalization;
using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Queues;

/// <summary>Sends the messages of one queue (ADR-0275).</summary>
/// <remarks>
/// A message is written on the scope's SQL session, so it commits or rolls back with the caller's other writes.
/// </remarks>
/// <typeparam name="T">The message, a class with <see cref="QueueAttribute"/>.</typeparam>
[UsesCapability(ElarionCapability.Queues)]
public interface IQueue<in T> where T : class {
    /// <summary>Sends <paramref name="message"/>, due now.</summary>
    /// <returns>The id of the message that waits now, and what became of the send.</returns>
    ValueTask<EnqueuedMessage> EnqueueAsync(T message, CancellationToken ct = default);

    /// <summary>Sends <paramref name="message"/> as <paramref name="options"/> say.</summary>
    /// <returns>The id of the message that waits now, and what became of the send.</returns>
    /// <exception cref="ArgumentException">
    /// The message would expire before it is due, or has a role though its consumer is outside the application.
    /// </exception>
    ValueTask<EnqueuedMessage> EnqueueAsync(T message, EnqueueOptions options, CancellationToken ct = default);

    /// <summary>Sends many messages in one statement, due in their order.</summary>
    ValueTask EnqueueManyAsync(IReadOnlyCollection<T> messages, CancellationToken ct = default);

    /// <summary>
    /// Makes the waiting messages of <paramref name="key"/> due at <paramref name="dueAt"/>, or now. One that is due
    /// earlier stays as it is, so nobody's request is ever put off.
    /// </summary>
    /// <remarks>
    /// It finds no message that already runs. Where a change must be seen by a run that starts after it, send a message
    /// under <see cref="OneWaiting"/> instead.
    /// </remarks>
    /// <param name="key">The value of the member <see cref="QueueAttribute.Key"/> names.</param>
    /// <param name="dueAt">When it is due; now when it is <see langword="null"/>.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>Whether a message of the key waits.</returns>
    /// <exception cref="InvalidOperationException">The queue has no key.</exception>
    ValueTask<bool> BringForwardAsync(MessageKey key, DateTimeOffset? dueAt = null, CancellationToken ct = default);
}

/// <summary>What a send wrote.</summary>
/// <param name="Id">The id of the message that waits: the new one's, or the one that already waited.</param>
/// <param name="Outcome">Whether it was added, or a waiting one was kept or replaced (<see cref="OneWaiting"/>).</param>
public readonly record struct EnqueuedMessage(Guid Id, EnqueueOutcome Outcome);

/// <summary>What became of a send.</summary>
public enum EnqueueOutcome {
    /// <summary>A message was added.</summary>
    Added,

    /// <summary>One already waited and stays (<see cref="OneWaiting.Keep"/>).</summary>
    Kept,

    /// <summary>One already waited and was replaced (<see cref="OneWaiting.Replace"/>).</summary>
    Replaced,

    /// <summary>One already waited and the new one was merged into it (<see cref="IQueueStore.MergeAsync"/>).</summary>
    Merged
}

/// <summary>The value of a message's key: a string, a Guid, or an integral value.</summary>
public readonly record struct MessageKey {
    private MessageKey(string text) {
        Text = text;
    }

    /// <summary>The text the key is stored as, after the name of its queue.</summary>
    public string Text { get; }

    /// <summary>The key of a string member.</summary>
    public static implicit operator MessageKey(string value) {
        ArgumentException.ThrowIfNullOrEmpty(value);
        return new MessageKey(value);
    }

    /// <summary>The key of a Guid member.</summary>
    public static implicit operator MessageKey(Guid value) {
        return new MessageKey(value.ToString("D"));
    }

    /// <summary>The key of an integral member, or of an enum by its underlying value.</summary>
    public static implicit operator MessageKey(long value) {
        return new MessageKey(value.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The key of an unsigned integral member.</summary>
    public static implicit operator MessageKey(ulong value) {
        return new MessageKey(value.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>How one message is sent.</summary>
public sealed record EnqueueOptions {
    /// <summary>When the message is due; now when it is <see langword="null"/>.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>The role whose holder alone may handle the message (<see cref="Coordination.IRoleLease"/>), or <see langword="null"/>.</summary>
    public string? Role { get; init; }

    /// <summary>
    /// Until when the message may begin, later than <see cref="DueAt"/>; what <see cref="QueueAttribute.Expires"/> says when it is
    /// <see langword="null"/>.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}
