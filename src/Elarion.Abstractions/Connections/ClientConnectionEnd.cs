namespace Elarion.Abstractions.Connections;

/// <summary>
/// How a connection ended, told to the codec and to every <see cref="IClientConnectionObserver"/>: this server ended it
/// (<see cref="CloseReason"/>), it failed (<see cref="Failure"/>), or the client closed it (neither). The first cause
/// wins; what goes wrong while a connection is already closing does not change it.
/// </summary>
public sealed record ClientConnectionEnd {
    private ClientConnectionEnd() {
    }

    /// <summary>The client closed the connection in an orderly way.</summary>
    public static ClientConnectionEnd ByClient { get; } = new();

    /// <summary>Why this server ended the connection; <see langword="null"/> when it did not.</summary>
    public ClientConnectionCloseReason? CloseReason { get; private init; }

    /// <summary>What the connection failed with: a codec that threw, a message over the size cap, a lost link;
    /// <see langword="null"/> when nothing failed.</summary>
    public Exception? Failure { get; private init; }

    /// <summary>This server ended the connection.</summary>
    /// <param name="reason">Why.</param>
    public static ClientConnectionEnd ByServer(ClientConnectionCloseReason reason) {
        return new ClientConnectionEnd { CloseReason = reason };
    }

    /// <summary>The connection failed.</summary>
    /// <param name="failure">What it failed with.</param>
    public static ClientConnectionEnd Failed(Exception failure) {
        ArgumentNullException.ThrowIfNull(failure);
        return new ClientConnectionEnd { Failure = failure };
    }
}
