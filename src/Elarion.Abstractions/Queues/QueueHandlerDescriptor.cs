using System.Text.Json;

namespace Elarion.Abstractions.Queues;

/// <summary>
/// The consumer of a message name (ADR-0275, point 11): the generator registers one per handler of a queue, and a layer
/// registers its own.
/// </summary>
public sealed record QueueHandlerDescriptor {
    /// <summary>The name of the messages it handles.</summary>
    public required string Name { get; init; }

    /// <summary>Former names it handles too.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>
    /// The queues its messages may wait in, the first one unless the message names another; its <see cref="Name"/> when it is
    /// empty. Several names of single messages may share a queue, and with it the queue's limits, priority and pause.
    /// </summary>
    public IReadOnlyList<string> Queues { get; init; } = [];

    /// <summary>
    /// How many calls of its queue run at once on a node beside the places all queues share, or <see langword="null"/> when
    /// it takes one of those. For work that must not wait for the long work of others.
    /// </summary>
    public int? OwnPlaces { get; init; }

    /// <summary>The most messages one call gets.</summary>
    public int BatchSize { get; init; } = 1;

    /// <summary>How many attempts of a message may fail before it is dead. One that was lost with its worker did not fail.</summary>
    public int MaxAttempts { get; init; } = ConsumeQueueAttribute.DefaultMaxAttempts;

    /// <summary>
    /// How long a message waits after so many failed attempts, starting at 1; the delay all queues share when it is
    /// <see langword="null"/>.
    /// </summary>
    public Func<int, TimeSpan>? RetryDelay { get; init; }

    /// <summary>
    /// How long a message may be postponed in all (<see cref="AppError.RetryAfter(TimeSpan, string, bool)"/>) before it is
    /// dead with <see cref="QueueErrors.PostponedTooLong"/>; <see langword="null"/> for no limit.
    /// </summary>
    public TimeSpan? MaxPostponed { get; init; }

    /// <summary>
    /// Whether a message runs again when its call was cut off, by a crash or the end of the host. Otherwise it ends as
    /// <see cref="MessageOutcome.WorkerLost"/>, for work that must not be done twice.
    /// </summary>
    public bool RunsAgainWhenLost { get; init; } = true;

    /// <summary>
    /// Whether a dead message stays until someone sends it again or takes it out. A layer whose own record says how the
    /// message ended says no; one in order then never holds its key back.
    /// </summary>
    public bool KeepDead { get; init; } = true;

    /// <summary>Whether its messages have a key without an order, so the claim looks at what runs.</summary>
    public bool ExclusiveKeys { get; init; }

    /// <summary>The key of a message of <see cref="MessageType"/>, or <see langword="null"/> for a queue without one.</summary>
    public Func<object, string>? KeyOf { get; init; }

    /// <summary>Whether the messages of a key run in order.</summary>
    public bool InOrder { get; init; }

    /// <summary>Whether the later messages of a key in order go on after a dead one.</summary>
    public bool ContinueAfterFailure { get; init; }

    /// <summary>Whether one message of a key waits at most.</summary>
    public OneWaiting OneWaiting { get; init; }

    /// <summary>
    /// How long after it was sent a message of <see cref="MessageType"/> may still begin, unless its send says otherwise; it never
    /// expires when it is <see langword="null"/>.
    /// </summary>
    public TimeSpan? Expires { get; init; }

    /// <summary>
    /// Whether the consumer is outside the application: a device, a print server, a build machine. No worker claims its messages;
    /// the application gives them out and takes the reports (<see cref="IOutsideConsumer{T}"/>, or
    /// <see cref="IQueueStore.TakeAsync"/> for a layer). It then has no <see cref="OpenAsync"/> and no <see cref="DispatchAsync"/>,
    /// and shares no queue with a handler.
    /// </summary>
    public bool Outside { get; init; }

    /// <summary>
    /// The name whose dead messages it handles, each as a message of its own (<see cref="DeadMessage{T}"/>), or
    /// <see langword="null"/>. A layer learns of a death by <see cref="EndedAsync"/>.
    /// </summary>
    public string? DeadOf { get; init; }

    /// <summary>The type <see cref="IQueue{T}"/> sends under the name; <see langword="null"/> for a layer's.</summary>
    public Type? MessageType { get; init; }

    /// <summary>Writes a message of <see cref="MessageType"/>; <see langword="null"/> for a layer's.</summary>
    public Func<object, JsonSerializerOptions, string>? Serialize { get; init; }

    /// <summary>
    /// Reads a message of <see cref="MessageType"/> for a consumer <see cref="Outside"/>; <see langword="null"/> for a handler, whose
    /// messages <see cref="OpenAsync"/> reads, and for a layer's.
    /// </summary>
    public Func<string, JsonSerializerOptions, object>? Deserialize { get; init; }

    /// <summary>
    /// Makes the request the handler gets from the stored messages, in the run's scope. The queue ends the messages in
    /// the transaction of the handler that receives this very instance. Required, unless the consumer is <see cref="Outside"/>.
    /// </summary>
    /// <remarks>
    /// It only reads. When it throws, this build cannot read the message: it waits for a node that can, no attempt is used up,
    /// and after an hour it is dead (<see cref="QueueErrors.Unreadable"/>). It is called again for each message of a batch it threw
    /// for, to find the ones that cannot be read.
    /// </remarks>
    public Func<IServiceProvider, IReadOnlyList<StoredMessage>, CancellationToken, ValueTask<object>>? OpenAsync { get; init; }

    /// <summary>
    /// Sends the request to its handler and answers the handler's error, or <see langword="null"/>. Required, unless the consumer
    /// is <see cref="Outside"/>.
    /// </summary>
    public Func<IServiceProvider, object, CancellationToken, ValueTask<AppError?>>? DispatchAsync { get; init; }

    /// <summary>
    /// Called for every end of a message, in the transaction that ends it, also when no handler saw the end. It writes on
    /// the scope's SQL session only.
    /// </summary>
    public Func<IServiceProvider, MessageEnd, CancellationToken, ValueTask>? EndedAsync { get; init; }

    /// <summary>
    /// Called when a message waits again because its handler failed or asked to wait, in the transaction that says so. As
    /// with <see cref="EndedAsync"/>, it writes on the scope's SQL session only.
    /// </summary>
    public Func<IServiceProvider, MessageWait, CancellationToken, ValueTask>? WaitsAgainAsync { get; init; }
}

/// <summary>
/// Consumers a layer knows only once the host is built, because it makes them from descriptors of its own; registered as an
/// enumerable singleton. A layer that knows them earlier registers each <see cref="QueueHandlerDescriptor"/>.
/// </summary>
public interface IQueueHandlerSource {
    /// <summary>The consumers, read once.</summary>
    IReadOnlyList<QueueHandlerDescriptor> Handlers { get; }

    /// <summary>
    /// What the messages are named after, for a layer whose contracts wait as messages, so that <c>contracts check</c> tells of the
    /// contract and not of the message. <see langword="null"/>, the default, for a layer whose messages are its own affair.
    /// </summary>
    StoredMessageNames? MessageNames => null;
}

/// <summary>How a layer names its messages: the prefix, and then the name of a contract.</summary>
public sealed record StoredMessageNames {
    /// <summary>The kind of the contracts, one of <see cref="Contracts.StoredContractKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>What the names of the messages start with.</summary>
    public required string Prefix { get; init; }
}
