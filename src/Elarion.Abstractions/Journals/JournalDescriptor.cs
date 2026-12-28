using System.Text.Json;
using Elarion.Abstractions.Queues;

namespace Elarion.Abstractions.Journals;

/// <summary>
/// A journal (ADR-0275): the generator registers one for each type with <see cref="JournalAttribute"/>, and a layer registers
/// its own.
/// </summary>
public sealed record JournalDescriptor {
    /// <summary>The name its entries are stored under.</summary>
    public required string Name { get; init; }

    /// <summary>How many days entries are kept; the configuration may say otherwise.</summary>
    public int KeepDays { get; init; } = JournalAttribute.DefaultKeepDays;

    /// <summary>The type <see cref="IJournal{T}"/> appends to; <see langword="null"/> for a layer's journal.</summary>
    public Type? JournalType { get; init; }

    /// <summary>The key of an entry of <see cref="JournalType"/>, or <see langword="null"/> for a journal without one.</summary>
    public Func<object, string>? KeyOf { get; init; }

    /// <summary>The types of its entries; none for a layer that reads the text itself.</summary>
    public IReadOnlyList<JournalEntryType> Entries { get; init; } = [];
}

/// <summary>One type of a journal's entries.</summary>
public sealed record JournalEntryType {
    /// <summary>The name its entries are stored under.</summary>
    public required string Name { get; init; }

    /// <summary>Former names it reads too.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>The type.</summary>
    public required Type Type { get; init; }

    /// <summary>Writes an entry.</summary>
    public required Func<object, JsonSerializerOptions, string> Serialize { get; init; }

    /// <summary>Reads an entry.</summary>
    public required Func<string, JsonSerializerOptions, object> Deserialize { get; init; }
}

/// <summary>
/// A consumer of a journal (ADR-0275): the generator registers one for each handler with
/// <see cref="ConsumeJournalAttribute"/>, and a layer registers its own.
/// </summary>
public sealed record JournalConsumerDescriptor {
    /// <summary>What the name of a consumer's private queue starts with; the consumer's name follows.</summary>
    public const string PrivateQueuePrefix = "journal:";

    /// <summary>The name its position is stored under.</summary>
    public required string Name { get; init; }

    /// <summary>Former names, whose position it takes over (<see cref="ConsumeJournalAttribute.Aliases"/>).</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>The journal it reads.</summary>
    public required string Journal { get; init; }

    /// <summary>The names of the entries it gets, former ones too; every entry when it is <see langword="null"/>.</summary>
    public IReadOnlyList<string>? EntryNames { get; init; }

    /// <summary>Where it starts when the database does not know it.</summary>
    public JournalStart Start { get; init; }

    /// <summary>The most entries one call gets.</summary>
    public int BatchSize { get; init; } = 1;

    /// <summary>How many attempts of an entry may fail before it is dead.</summary>
    public int MaxAttempts { get; init; } = ConsumeQueueAttribute.DefaultMaxAttempts;

    /// <summary>
    /// The role whose holder alone may handle an entry (<see cref="Coordination.IRoleLease"/>), or <see langword="null"/> for
    /// an entry any node may handle. An entry for a role this node does not hold goes with the later ones of its key to the
    /// consumer's private queue, from which the holder takes them in order. It runs in a scope of the entry's tenant, once or
    /// more for an entry, and does no I/O.
    /// </summary>
    public Func<IServiceProvider, StoredEntry, string?>? RoleOf { get; init; }

    /// <summary>
    /// Makes the request the handler gets from the stored entries, in the run's scope. The journal moves the position in the
    /// transaction of the handler that receives this very instance.
    /// </summary>
    /// <remarks>
    /// It only reads. When it throws, this build cannot read an entry: it is called again for each entry alone, and those it
    /// throws for go with the later ones of their keys to the consumer's private queue, where they wait for a node that can read
    /// them (<see cref="Queues.QueueErrors.Unreadable"/>).
    /// </remarks>
    public required Func<IServiceProvider, IReadOnlyList<StoredEntry>, CancellationToken, ValueTask<object>> OpenAsync { get; init; }

    /// <summary>Sends the request to its handler and answers the handler's error, or <see langword="null"/>.</summary>
    public required Func<IServiceProvider, object, CancellationToken, ValueTask<AppError?>> DispatchAsync { get; init; }
}

/// <summary>
/// Consumers a layer knows only once the host is built, because it makes them from descriptors of its own; registered as an
/// enumerable singleton. A layer that knows them earlier registers each <see cref="JournalConsumerDescriptor"/>.
/// </summary>
public interface IJournalConsumerSource {
    /// <summary>The consumers, read once.</summary>
    IReadOnlyList<JournalConsumerDescriptor> Consumers { get; }
}
