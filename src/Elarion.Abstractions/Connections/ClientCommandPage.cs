namespace Elarion.Abstractions.Connections;

/// <summary>Which commands of a principal to read.</summary>
public sealed record ClientCommandQuery {
    /// <summary>The largest <see cref="Limit"/>.</summary>
    public const int MaxLimit = 500;

    /// <summary>The <see cref="ClientCommandPage.Next"/> of the page before.</summary>
    public long? Before { get; init; }

    /// <summary>How many commands a page has.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>A page of the commands of a principal, the newest first.</summary>
public sealed record ClientCommandPage {
    /// <summary>The commands.</summary>
    public required IReadOnlyList<SentClientCommand> Items { get; init; }

    /// <summary>The <see cref="ClientCommandQuery.Before"/> of the next page; null on the last one.</summary>
    public long? Next { get; init; }
}
