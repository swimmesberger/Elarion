namespace Elarion.Abstractions.Contracts;

/// <summary>What a store holds under one name (<see cref="IStoredContracts.CheckAsync"/>).</summary>
public sealed record StoredContractRows {
    /// <summary>The kind of the contract, one of <see cref="StoredContractKinds"/> or the application's own.</summary>
    public required string Kind { get; init; }

    /// <summary>The name as the rows have it: a present one, a former one, or one this build does not know.</summary>
    public required string Name { get; init; }

    /// <summary>How many rows a build still has to read. Rows that are answered one by one, as failures are, count as none.</summary>
    public long Open { get; init; }

    /// <summary>How many rows are only history. They keep a former name in use, and stop no deployment.</summary>
    public long Ended { get; init; }

    /// <summary>
    /// What reading a row threw, or what <see cref="UnreadablePayloadException.Check"/> answered. The command says of it which type and
    /// which member it was, and never prints a message that may quote what is stored.
    /// </summary>
    public Exception? Error { get; init; }

    /// <summary>Why this build cannot go on with a row it can read, in a sentence without anything of its content.</summary>
    public string? Problem { get; init; }

    /// <summary>Which row it is, for a failure: its id or its key.</summary>
    public string? Row { get; init; }
}
