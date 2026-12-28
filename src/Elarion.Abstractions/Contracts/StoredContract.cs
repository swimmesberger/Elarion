namespace Elarion.Abstractions.Contracts;

/// <summary>One name a store keeps rows under, and what such a row holds (<see cref="IStoredContracts"/>).</summary>
public sealed record StoredContract {
    /// <summary>
    /// What is stored: one of <see cref="StoredContractKinds"/>, or a word of your own for a store of your own, such as
    /// <c>drafts</c>: letters and digits, the first a small letter.
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>The name in the row.</summary>
    public required string Name { get; init; }

    /// <summary>Former names whose rows this build still reads.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>The module that declares it, when the store knows.</summary>
    public string? Module { get; init; }

    /// <summary>
    /// The type the payload is read as, with the application's JSON options. <see langword="null"/> when the name is all there is,
    /// as for the position of a consumer.
    /// </summary>
    public Type? PayloadType { get; init; }

    /// <summary>The type of what a client command brings back, when it names one.</summary>
    public Type? ResultType { get; init; }

    /// <summary>
    /// Whether the payload goes through a handler, which refuses it when it breaks a validation rule of its type. A stricter rule
    /// then breaks a stored row.
    /// </summary>
    public bool IsHandled { get; init; }
}
