namespace Elarion.Schema.Contracts;

/// <summary>What was found where in a contract, before anything judges it.</summary>
internal sealed record ContractFinding {
    public required ContractChangeKind Kind { get; init; }

    public required ContractPosition Position { get; init; }

    public ContractTraits Traits { get; init; }

    /// <summary>The part of the contract as a text names it: <c>the request</c>, <c>the answer</c>, <c>the stored command</c>.</summary>
    public string Place { get; init; } = "";

    /// <summary>The member in that part, such as <c>items[].dueDate</c>; empty for the whole part.</summary>
    public string Path { get; init; } = "";

    /// <summary>What the text names besides the member: a value, a limit, two types. Empty when it needs none.</summary>
    public string Detail { get; init; } = "";

    /// <summary>What keeps a contract that is gone, or a former name of it, where its kind has a way of its own.</summary>
    public string? KeepName { get; init; }

    /// <summary>What to do instead of changing a shape an outsider uses, where it is no HTTP API, which gets a new version.</summary>
    public string? NewVersion { get; init; }

    public ContractLevel Level => ContractRules.Judge(Kind, Position, Traits);
}

/// <summary>A contract as a person names it: its kind (<c>Operation</c>), its name, and the module it belongs to.</summary>
internal sealed record ContractIdentity(string Kind, string Name, string? Module = null) {
    /// <summary>The name with the kind before it, <c>journal-entry:orders/placed</c>, for a name two kinds have.</summary>
    public string Qualified => $"{Kind.Replace("'", "", StringComparison.Ordinal).Replace(' ', '-').ToLowerInvariant()}:{Name}";
}

/// <summary>One change of a released contract that is a note or a break.</summary>
internal sealed record ContractChange(ContractIdentity Contract, ContractFinding Finding) {
    public ContractLevel Level => Finding.Level;
}
