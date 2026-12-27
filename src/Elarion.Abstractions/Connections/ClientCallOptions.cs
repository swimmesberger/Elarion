namespace Elarion.Abstractions.Connections;

/// <summary>What one caller of a client call sets differently from its declaration.</summary>
public sealed record ClientCallOptions {
    /// <summary>
    /// How long the caller waits at most, every wait included, from one to 60 seconds; the declaration's
    /// <see cref="ClientCallAttribute.Timeout"/> when it is <see langword="null"/>.
    /// </summary>
    public TimeSpan? Timeout { get; init; }
}
