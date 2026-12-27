namespace Elarion.Abstractions.Journals;

/// <summary>
/// Makes a type the base of a journal's entries (ADR-0275): <see cref="IJournal{T}"/> appends them, and every handler with
/// <see cref="ConsumeJournalAttribute"/> reads them in the order of their key, from a position of its own.
/// </summary>
/// <remarks>
/// The entries are the types of the same assembly that derive from it and carry <see cref="JournalEntryAttribute"/>. A type
/// that is not abstract is an entry itself, stored under the journal's name unless it carries the attribute too.
/// </remarks>
/// <example>
/// <code>
/// [Journal("orders", Key = nameof(OrderId), KeepDays = 90)]
/// public abstract record OrderEntry(Guid OrderId);
///
/// [JournalEntry("placed")] public sealed record OrderPlaced(Guid OrderId, decimal Total) : OrderEntry(OrderId);
/// [JournalEntry("paid")]   public sealed record OrderPaid(Guid OrderId) : OrderEntry(OrderId);
/// </code>
/// </example>
/// <param name="name">The name its entries are stored under. It outlives the type's name.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class JournalAttribute(string name) : Attribute {
    /// <summary>How many days entries are kept, unless the attribute or the configuration says otherwise.</summary>
    public const int DefaultKeepDays = 7;

    /// <summary>The name its entries are stored under.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// The member whose value is the entry's key, named with <see langword="nameof"/>: a non-nullable string, Guid, integral
    /// type or enum. Every consumer gets the entries of a key in the order in which their transactions committed. Without a
    /// key the entries have no order.
    /// </summary>
    /// <remarks>Appends of one key wait for each other until the transaction ends.</remarks>
    public string? Key { get; init; }

    /// <summary>
    /// How many days an entry is kept. It goes after that, once every consumer has read it, and after twice that time in any
    /// case.
    /// </summary>
    public int KeepDays { get; init; } = DefaultKeepDays;
}

/// <summary>
/// Names an entry type of the journal its base type is (<see cref="JournalAttribute"/>), or an integration event without a
/// journal of its own, which the durable bus stores under this name instead of the type's full name.
/// </summary>
/// <param name="name">The name its entries are stored under in the journal. It outlives the type's name.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class JournalEntryAttribute(string name) : Attribute {
    /// <summary>The name its entries are stored under in the journal.</summary>
    public string Name { get; } = name;

    /// <summary>Former names, whose stored entries this type still reads.</summary>
    public string[] Aliases { get; init; } = [];
}

/// <summary>
/// Makes a handler of a journal's entries, an <c>IHandler&lt;T&gt;</c> or an <c>IHandler&lt;Batch&lt;T&gt;&gt;</c>, a consumer
/// with a position of its own (ADR-0275). <c>T</c> is the journal's type, or one of its entry types to get only those.
/// </summary>
/// <remarks>
/// The position moves in the handler's transaction, so an entry takes effect once. One that fails holds up its key and no
/// other: it moves with the later entries of the key to a private queue of the consumer, <c>journal:{name}</c>, which tries it
/// again and keeps it when it is dead.
/// <para>
/// On a public method of an <c>[Actor]</c> that takes one entry, the entries go to the actor whose key is the journal's, one
/// after the other in their order. The actor's turn is no part of the transaction that moves the position, so a crash
/// between them runs the turn again.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [ConsumeJournal("order-state", Start = JournalStart.Beginning)]
/// public sealed class OrderState(ISqlSession db) : IHandler&lt;Batch&lt;OrderEntry&gt;&gt; { … }
/// </code>
/// </example>
/// <param name="name">
/// The name its position is stored under, unique in the application. A consumer with a new name is a new consumer, unless
/// <see cref="Aliases"/> has its former one.
/// </param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false)]
public sealed class ConsumeJournalAttribute(string name) : Attribute {
    /// <summary>The name its position is stored under.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// The names it had before. The first host that knows the new name takes the position over, and hosts with the former one
    /// stop reading. Keep a former name until no failed entry waits under it.
    /// </summary>
    public string[] Aliases { get; init; } = [];

    /// <summary>Where the consumer starts when the database does not know it yet.</summary>
    public JournalStart Start { get; init; }

    /// <summary>The most entries one call of a <c>Batch&lt;T&gt;</c>'s handler gets. A handler of the plain entry always gets one.</summary>
    public int BatchSize { get; init; } = Queues.ConsumeQueueAttribute.DefaultBatchSize;

    /// <summary>How many attempts of an entry may fail before it is dead.</summary>
    public int MaxAttempts { get; init; } = Queues.ConsumeQueueAttribute.DefaultMaxAttempts;
}

/// <summary>Where a consumer of a journal starts.</summary>
public enum JournalStart {
    /// <summary>
    /// With what is appended from now on. For a new consumer that is when the first host that knows it starts or appends, and
    /// the place is stored then.
    /// </summary>
    End,

    /// <summary>With the oldest entry the journal still keeps.</summary>
    Beginning
}
