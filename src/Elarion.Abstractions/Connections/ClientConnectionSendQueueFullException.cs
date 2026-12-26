namespace Elarion.Abstractions.Connections;

/// <summary>
/// Thrown by a send when as many sends as the endpoint's <c>MaxPendingSends</c> are already waiting for the client, the
/// one in progress included. Nothing of the message was queued or written and the connection stays healthy; the caller
/// decides whether to retry, to drop the message or to close. Admitted sends are never dropped silently.
/// </summary>
public sealed class ClientConnectionSendQueueFullException(string connectionId, int capacity)
    : Exception(
        $"Connection '{connectionId}' has {capacity} outbound sends pending — the send was rejected, not queued.") {
    /// <summary>The id of the saturated connection.</summary>
    public string ConnectionId { get; } = connectionId;

    /// <summary>The configured capacity that was used up.</summary>
    public int Capacity { get; } = capacity;
}
