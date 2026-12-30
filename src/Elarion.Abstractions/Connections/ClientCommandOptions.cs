namespace Elarion.Abstractions.Connections;

/// <summary>What one call of <see cref="IClientCommands.SendAsync"/> says differently from the declaration.</summary>
public sealed record ClientCommandOptions {
    /// <summary>Instead of <see cref="ClientCommandAttribute.Expires"/>.</summary>
    public TimeSpan? Expires { get; init; }
}
