namespace Elarion.Connections.AspNetCore;

/// <summary>
/// Per-connection overrides of the endpoint's options, returned by
/// <see cref="WebSocketConnectionSession.Settings"/> — every property is optional and
/// <see langword="null"/> inherits the endpoint value. This is how one route serves connection tiers with
/// different limits, keepalive cadences, or transport tags (e.g. device families distinguished by route
/// value, query, or header): resolve the binding configuration from the upgrade request and return its
/// settings. WebSocket frames messages natively, so unlike the TCP sibling there is no framer to choose.
/// </summary>
public sealed record WebSocketConnectionSettings {
    /// <summary>This connection's message size cap.</summary>
    public int? MaxMessageBytes { get; init; }

    /// <summary>This connection's receive chunk size.</summary>
    public int? ReceiveBufferBytes { get; init; }

    /// <summary>This connection's idle window for the codec's <c>OnIdleAsync</c>.</summary>
    public TimeSpan? IdleTimeout { get; init; }

    /// <summary>This connection's transport-level keep-alive ping interval.</summary>
    public TimeSpan? KeepAliveInterval { get; init; }

    /// <summary>This connection's handshake deadline.</summary>
    public TimeSpan? HandshakeTimeout { get; init; }

    /// <summary>This connection's limit on how long its end may take.</summary>
    public TimeSpan? CloseTimeout { get; init; }

    /// <summary>This connection's limit on how long a ping may stay unanswered.</summary>
    public TimeSpan? KeepAliveTimeout { get; init; }

    /// <summary>This connection's bounded outbound send capacity, the send in progress included.</summary>
    public int? MaxPendingSends { get; init; }

    /// <summary>This connection's limit on how long one send may take.</summary>
    public TimeSpan? SendTimeout { get; init; }

    /// <summary>This connection's transport tag — keep it a <b>bounded</b> vocabulary (a tier or
    /// protocol-family name, never a device id).</summary>
    public string? Transport { get; init; }
}
