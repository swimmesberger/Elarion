namespace Elarion.Abstractions.Connections;

/// <summary>
/// What the endpoint that holds a connection asks of the registry for it, handed over with
/// <see cref="IClientConnectionRegistry.RegisterAsync(IClientConnectionSink, ClientConnectionRegistration, CancellationToken)"/>.
/// The registry keeps it for the connection's lifetime, so a later promotion follows the same rules.
/// </summary>
public sealed record ClientConnectionRegistration {
    /// <summary>Nothing asked: any number of connections per principal.</summary>
    public static ClientConnectionRegistration Default { get; } = new();

    /// <summary>
    /// When set, the connection replaces every other one of the same principal that was registered with an equal scope:
    /// the older one ends as <see cref="ClientConnectionCloseReason.Replaced"/> and is unregistered before this one is
    /// registered (ADR-0268). An adapter passes an object that stands for the endpoint. Anonymous connections neither
    /// replace nor are replaced.
    /// </summary>
    public object? SinglePerPrincipalScope { get; init; }

    /// <summary>
    /// How long a successor waits for this connection to end by itself before the registry unregisters it under a codec
    /// that is still busy (default 3 s). An adapter passes its own close timeout.
    /// </summary>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(3);
}
