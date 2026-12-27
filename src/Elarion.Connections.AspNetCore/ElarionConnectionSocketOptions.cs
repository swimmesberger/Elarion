using System.Buffers;
using Elarion.Abstractions.Connections;

namespace Elarion.Connections.AspNetCore;

/// <summary>Per-endpoint tuning for <c>MapElarionConnectionSocket</c>.</summary>
public sealed class ElarionConnectionSocketOptions {
    /// <summary>The ping interval of an endpoint that asks for answers and names no interval.</summary>
    internal static readonly TimeSpan KeepAliveIntervalWithTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The default receive chunk size (8 KiB).</summary>
    public const int DefaultReceiveBufferBytes = 8 * 1024;

    /// <summary>
    /// The per-connection receive chunk size (default <see cref="DefaultReceiveBufferBytes"/>), retained
    /// for the connection's lifetime — size it down for fleets of small-frame clients, up for
    /// known-large-frame device links (fewer receive calls per message).
    /// </summary>
    public int ReceiveBufferBytes { get; set; } = DefaultReceiveBufferBytes;

    /// <summary>
    /// The maximum reassembled message size (default 1 MiB) — enforced during the handshake and the receive
    /// loop; an oversized message closes the connection with <c>MessageTooBig</c>. Size it to the codec's
    /// largest legitimate frame, not to "large enough": bulk payloads belong in the staged-blob tier.
    /// </summary>
    public int MaxMessageBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// The transport-level keep-alive ping interval; <see langword="null"/> uses the server default, or 30 seconds when
    /// <see cref="KeepAliveTimeout"/> is set.
    /// Protocol-level keepalives (a device poll cadence) are the codec's business — see
    /// <see cref="IdleTimeout"/>.
    /// </summary>
    public TimeSpan? KeepAliveInterval { get; set; }

    /// <summary>
    /// When set, the codec's <c>OnIdleAsync</c> is called each time this window elapses with no inbound
    /// message — the hook for protocol-level keepalives (send the poll frame there) or dead-link detection
    /// (throw there to close). <see langword="null"/> (the default) never calls it.
    /// </summary>
    public TimeSpan? IdleTimeout { get; set; }

    /// <summary>
    /// How long the handshake may take before the socket is closed (default 10 s) — an accepted client
    /// that never authenticates must not hold a slot forever.
    /// </summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a connection may take to end once it closes (default 3 s): a message being handled may finish, admitted
    /// sends and the close frame go out, and the client may answer. What is left after that is cancelled and the socket
    /// is aborted. A host that stops waits at most this long for its connected clients.
    /// </summary>
    public TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long a client may leave a keep-alive ping unanswered before the connection ends with a failure;
    /// <see langword="null"/> (the default) does not ask for an answer. This is how the server notices a device whose
    /// power was cut: at the latest one <see cref="KeepAliveInterval"/> and this time later. A client answers pings
    /// without code of its own.
    /// </summary>
    public TimeSpan? KeepAliveTimeout { get; set; }

    /// <summary>
    /// The outbound sends admitted per connection at once, the one in progress included (default 256). A further one
    /// fails at once with <see cref="ClientConnectionSendQueueFullException"/> and nothing of it is queued, so a client
    /// that does not read costs a bounded number of waiting sends.
    /// </summary>
    public int MaxPendingSends { get; set; } = 256;

    /// <summary>
    /// How long the client may take to accept one send (default 30 s) before the connection ends with a
    /// <see cref="TimeoutException"/>; <see cref="Timeout.InfiniteTimeSpan"/> waits as long as TCP does. Time spent queued
    /// behind other sends does not count.
    /// </summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The subprotocols this endpoint speaks (<c>Sec-WebSocket-Protocol</c>), the preferred one first; empty (the
    /// default) negotiates none. The first one the client offers is selected, and a client that offers none of them is
    /// refused with <c>400</c> before <see cref="WebSocketConnectionHandler.CreateSessionAsync"/> runs. Names are
    /// compared case-sensitively. The session and the codec read the result from <c>Subprotocol</c>.
    /// </summary>
    public IList<string> Subprotocols { get; } = [];

    /// <summary>
    /// Whether a principal has at most one connection on this endpoint of this node (default <see langword="false"/>): a
    /// new one ends the older one as <c>Replaced</c>, status <c>4001</c>, before it is registered. For devices, whose
    /// older connection is nearly always a dead one the server has not noticed; a person has several tabs.
    /// </summary>
    public bool SingleConnectionPerPrincipal { get; set; }

    internal void Validate() {
        ValidateBounds(CloseTimeout, KeepAliveTimeout, MaxPendingSends, SendTimeout);
        foreach (var protocol in Subprotocols)
            // A name with a comma or a space would never match what a client can offer.
            if (string.IsNullOrEmpty(protocol) || protocol.AsSpan().ContainsAnyExcept(HttpTokenCharacters))
                throw new ArgumentException(
                    $"'{protocol}' is no WebSocket subprotocol name: letters, digits and !#$%&'*+-.^_`|~ are allowed.",
                    nameof(Subprotocols));
    }

    private static readonly SearchValues<char> HttpTokenCharacters = SearchValues.Create(
        "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    internal static void ValidateBounds(
        TimeSpan closeTimeout, TimeSpan? keepAliveTimeout, int maxPendingSends, TimeSpan sendTimeout) {
        // Infinite is refused as well: the timeout is what makes the end certain.
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(closeTimeout, TimeSpan.Zero, nameof(CloseTimeout));
        if (keepAliveTimeout is { } answer)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(answer, TimeSpan.Zero, nameof(KeepAliveTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxPendingSends, 0, nameof(MaxPendingSends));
        SendDeadline.Validate(sendTimeout, nameof(SendTimeout));
    }
}
