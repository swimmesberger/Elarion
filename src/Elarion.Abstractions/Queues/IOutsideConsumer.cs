using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Queues;

/// <summary>
/// Says that the consumer of a queue's message is outside the application (ADR-0291): a print server, an agent at the edge, a build
/// machine. The message has no handler; the application's own operations give it out and take the reports with
/// <see cref="IOutsideConsumer{T}"/>.
/// </summary>
/// <example>
/// <code>
/// [Queue("labels.print", Key = nameof(PrinterId), InOrder = true, Expires = "1h")]
/// [ConsumedOutside(MaxAttempts = 3)]
/// public sealed record PrintLabel(string PrinterId, Guid LabelId);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ConsumedOutsideAttribute : Attribute {
    /// <summary>How many attempts of a message may fail before it is dead.</summary>
    public int MaxAttempts { get; init; } = ConsumeQueueAttribute.DefaultMaxAttempts;

    /// <summary>
    /// Whether a message can be taken again when its consumer did not report in time. Otherwise it ends as
    /// <see cref="MessageOutcome.WorkerLost"/>, for work that must not be done twice. One that was lost three times ends so too.
    /// </summary>
    public bool RunsAgainWhenLost { get; init; } = true;
}

/// <summary>
/// Gives the messages of a queue to a consumer outside the application, and takes its reports (ADR-0291). The operations the
/// application offers to that consumer call it, after they checked who asks.
/// </summary>
/// <remarks>
/// <para>
/// Every call runs on the scope's SQL session, so what the operation writes with an outcome commits together with the end of the
/// message. Inside a tenant it reaches the messages of that tenant only.
/// </para>
/// <para>
/// The consumer has a message for a time. When that is over and nobody reported, the message can be taken again, by anybody. So the
/// consumer must cope with getting the same id twice, and asks for more time (<see cref="ExtendAsync"/>) while it is still at work.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // In the operation the print server calls for work.
/// var taken = await labels.TakeAsync(printer, new TakeOptions { Key = printer, For = TimeSpan.FromMinutes(5) }, ct);
///
/// // In the operation it reports to.
/// await db.ExecuteAsync($"UPDATE labels SET printed_at = now() WHERE id = {labelId}", ct);
/// return await labels.CompleteAsync(messageId, printer, ct);
/// </code>
/// </example>
/// <typeparam name="T">The message, a class with <see cref="QueueAttribute"/> and <see cref="ConsumedOutsideAttribute"/>.</typeparam>
[UsesCapability(ElarionCapability.Queues)]
public interface IOutsideConsumer<T> where T : class {
    /// <summary>
    /// Gives due messages to <paramref name="takenBy"/>, in the order in which a handler would get them. Nobody else gets one until
    /// its time is over. It gives only what was not given out: what the consumer already has is in <see cref="ListTakenAsync"/>.
    /// </summary>
    /// <remarks>
    /// It gives none while the queue is paused, and never waits for another transaction: while one sends to a key or takes from it,
    /// the answer may leave the messages of the key out. The next call finds them.
    /// </remarks>
    /// <param name="takenBy">Who takes them: a name the application chooses, the same in every later call about them.</param>
    /// <param name="options">How many, of which key, and for how long; one message of any key for five minutes without them.</param>
    /// <param name="ct">A token to cancel the call.</param>
    ValueTask<IReadOnlyList<TakenMessage<T>>> TakeAsync(string takenBy, TakeOptions? options = null, CancellationToken ct = default);

    /// <summary>
    /// What <paramref name="takenBy"/> has taken and not reported, the one taken first in front: for a consumer that started again.
    /// It counts no attempt.
    /// </summary>
    /// <param name="takenBy">Who took them.</param>
    /// <param name="key">Only the messages of this key.</param>
    /// <param name="ct">A token to cancel the call.</param>
    ValueTask<IReadOnlyList<TakenMessage<T>>> ListTakenAsync(string takenBy, MessageKey? key = null, CancellationToken ct = default);

    /// <summary>Lets <paramref name="takenBy"/> keep the message until <paramref name="time"/> from now.</summary>
    /// <returns>
    /// The error <see cref="QueueErrors.NotTaken"/> when it does not have the message, and <see cref="QueueErrors.Cancelled"/> when
    /// someone cancelled it: the consumer stops then.
    /// </returns>
    ValueTask<Result> ExtendAsync(Guid id, string takenBy, TimeSpan time, CancellationToken ct = default);

    /// <summary>Ends the message as done.</summary>
    /// <returns>
    /// The error <see cref="QueueErrors.NotTaken"/> when <paramref name="takenBy"/> does not have the message; nothing changed then. A
    /// report after the time is over still counts as long as the queue has not taken the message back.
    /// </returns>
    ValueTask<Result> CompleteAsync(Guid id, string takenBy, CancellationToken ct = default);

    /// <summary>
    /// Does with the message what the queue does when a handler answers <paramref name="error"/>: it waits for its next attempt, is
    /// postponed (<see cref="AppError.RetryAfter(TimeSpan, string, bool)"/>), or is dead.
    /// </summary>
    /// <returns>As <see cref="CompleteAsync"/>.</returns>
    ValueTask<Result> FailAsync(Guid id, string takenBy, AppError error, CancellationToken ct = default);
}

/// <summary>How messages are taken.</summary>
public sealed record TakeOptions {
    /// <summary>Only messages of this key; of any when it is <see langword="null"/>.</summary>
    public MessageKey? Key { get; init; }

    /// <summary>The most messages one call takes. Each one ends by itself.</summary>
    public int Max { get; init; } = 1;

    /// <summary>For how long they are taken.</summary>
    public TimeSpan For { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>A message a consumer outside the application has taken.</summary>
/// <typeparam name="T">The message.</typeparam>
public sealed record TakenMessage<T> where T : class {
    /// <summary>Its id, with which the consumer reports.</summary>
    public required Guid Id { get; init; }

    /// <summary>The message.</summary>
    public required T Message { get; init; }

    /// <summary>Which attempt this is, starting at 1.</summary>
    public required int Attempt { get; init; }

    /// <summary>The W3C trace parent of the send, which the consumer continues, or <see langword="null"/>.</summary>
    public string? TraceParent { get; init; }

    /// <summary>Until when it is taken.</summary>
    public required DateTimeOffset TakenUntil { get; init; }
}

/// <summary>A message a consumer outside the application has taken, as a layer gets it (<see cref="IQueueStore.TakeAsync"/>).</summary>
public sealed record TakenMessage {
    /// <summary>Its id, with which the consumer reports.</summary>
    public required Guid Id { get; init; }

    /// <summary>The name it is stored under.</summary>
    public required string Name { get; init; }

    /// <summary>Its key as it is stored, or <see langword="null"/>.</summary>
    public string? Key { get; init; }

    /// <summary>What the layer wrote.</summary>
    public required string Body { get; init; }

    /// <summary>Which attempt this is, starting at 1.</summary>
    public required int Attempt { get; init; }

    /// <summary>The W3C trace parent of the send, which the consumer continues, or <see langword="null"/>.</summary>
    public string? TraceParent { get; init; }

    /// <summary>Until when it is taken.</summary>
    public required DateTimeOffset TakenUntil { get; init; }

    /// <summary>Whether someone cancelled it since.</summary>
    public bool CancelRequested { get; init; }
}
