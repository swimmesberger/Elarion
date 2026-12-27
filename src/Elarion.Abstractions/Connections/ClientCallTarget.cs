namespace Elarion.Abstractions.Connections;

/// <summary>Which connection a client call goes to: the one with an id, or one of a principal.</summary>
public sealed record ClientCallTarget {
    private ClientCallTarget() { }

    /// <summary>The connection's id, or <see langword="null"/> when the target is a principal.</summary>
    public string? ConnectionId { get; private init; }

    /// <summary>The principal's id, or <see langword="null"/> when the target is a connection.</summary>
    public string? PrincipalId { get; private init; }

    /// <summary>
    /// The connection with this <see cref="ClientConnection.ConnectionId"/>, for example the one the request being handled
    /// came over.
    /// </summary>
    /// <param name="connectionId">The connection's id.</param>
    public static ClientCallTarget Connection(string connectionId) {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        return new ClientCallTarget { ConnectionId = connectionId };
    }

    /// <summary>
    /// One connection of the principal with this <see cref="ClientConnection.PrincipalId"/>. With several connections exactly
    /// one is asked, and which one is not promised: where it matters, name the connection.
    /// </summary>
    /// <param name="principalId">The principal's id: a user's, or a device's.</param>
    public static ClientCallTarget Principal(string principalId) {
        ArgumentException.ThrowIfNullOrEmpty(principalId);
        return new ClientCallTarget { PrincipalId = principalId };
    }
}
