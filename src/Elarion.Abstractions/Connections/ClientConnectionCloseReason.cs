namespace Elarion.Abstractions.Connections;

/// <summary>
/// Why the server ends a connection (ADR-0268). The set is closed so that observers and metrics can rely on it; an
/// adapter maps it to what its wire can say, a WebSocket to a close status.
/// </summary>
public enum ClientConnectionCloseReason {
    /// <summary>The application asked for the end and gave no other reason. WebSocket: <c>1000</c>.</summary>
    Requested,

    /// <summary>Another connection of the same principal took its place. The client should not reconnect by itself: two
    /// clients with one identity would otherwise throw each other out for ever. WebSocket: <c>4001</c>.</summary>
    Replaced,

    /// <summary>The credential or the permission behind the connection was withdrawn. WebSocket: <c>1008</c>.</summary>
    Revoked,

    /// <summary>The host, or the endpoint that holds the connection, stops. The client should come back.
    /// WebSocket: <c>1012</c>.</summary>
    ServerStopping
}
