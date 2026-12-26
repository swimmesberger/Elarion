using System.Collections;

namespace Elarion.Abstractions.Queues;

/// <summary>Messages of one queue that a handler takes in one call and, by default, in one transaction (ADR-0275).</summary>
/// <remarks>
/// When the call fails, its transaction rolls back and the messages run again in halves, until the message that fails
/// stands alone. <see cref="Fail"/> is for a handler whose effect lies in another system, which cannot be rolled back.
/// </remarks>
/// <typeparam name="T">The message.</typeparam>
public sealed class Batch<T> : IReadOnlyList<T>, IMessageBatch where T : class {
    private readonly IReadOnlyList<T> _messages;
    private readonly IReadOnlyList<Guid> _ids;
    private Dictionary<int, AppError>? _failures;

    /// <summary>Makes a batch of <paramref name="messages"/> with the ids <paramref name="ids"/>.</summary>
    /// <exception cref="ArgumentException">The two have different lengths.</exception>
    public Batch(IReadOnlyList<T> messages, IReadOnlyList<Guid> ids) {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(ids);
        if (messages.Count != ids.Count) throw new ArgumentException("A batch has one id per message.", nameof(ids));

        _messages = messages;
        _ids = ids;
    }

    /// <summary>Makes a batch with new ids, for a test.</summary>
    public Batch(params T[] messages) : this(messages, [.. messages.Select(static _ => Guid.CreateVersion7())]) { }

    /// <inheritdoc />
    public T this[int index] => _messages[index];

    /// <inheritdoc />
    public int Count => _messages.Count;

    /// <inheritdoc />
    public IReadOnlyDictionary<int, AppError> Failures => _failures ?? (IReadOnlyDictionary<int, AppError>)EmptyFailures;

    private static readonly Dictionary<int, AppError> EmptyFailures = [];

    /// <summary>The id of the message at <paramref name="index"/>, the same in every attempt.</summary>
    public Guid IdOf(int index) {
        return _ids[index];
    }

    /// <summary>
    /// Fails the message at <paramref name="index"/> alone, by the rules an error of a handler has; the others are done
    /// when the handler succeeds.
    /// </summary>
    public void Fail(int index, AppError error) {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        (_failures ??= [])[index] = error;
    }

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator() {
        return _messages.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() {
        return GetEnumerator();
    }

    void IMessageBatch.ClearFailures() {
        _failures = null;
    }
}

/// <summary>What a queue reads of a batch, whatever its message.</summary>
public interface IMessageBatch {
    /// <summary>The messages the handler failed alone, by index.</summary>
    IReadOnlyDictionary<int, AppError> Failures { get; }

    /// <summary>Forgets the failures, when the handler's transaction runs again.</summary>
    void ClearFailures();
}
