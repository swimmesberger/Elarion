using Elarion.Abstractions.Connections;
using System.Net;

namespace Elarion.Connections.Tcp;

/// <summary>Shared tuning for TCP connection endpoints (listener and dialer).</summary>
public class ElarionTcpConnectionOptions {
    /// <summary>The default initial size of the per-connection receive/accumulation buffer (8 KiB).</summary>
    public const int DefaultReadBufferBytes = 8 * 1024;

    /// <summary>The default initial size of the per-connection send frame buffer (4 KiB).</summary>
    public const int DefaultSendBufferBytes = 4 * 1024;

    /// <summary>The framing that turns the byte stream into messages — required. Ship-with:
    /// <see cref="LengthPrefixedTcpFramer"/> and <see cref="DelimitedTcpFramer"/>.</summary>
    public TcpMessageFramer? Framer { get; set; }

    /// <summary>
    /// The initial size of the per-connection receive buffer (default
    /// <see cref="DefaultReadBufferBytes"/>). It grows on demand up to <see cref="MaxInboundFrameBytes"/> and is
    /// <b>retained for the connection's lifetime</b> — size it down for fleets of small-telegram devices
    /// (memory footprint), up to the largest expected frame for known-large protocols (skips regrowth
    /// copies). Must be positive and no larger than <see cref="MaxInboundFrameBytes"/>.
    /// </summary>
    public int InitialReadBufferBytes { get; set; } = DefaultReadBufferBytes;

    /// <summary>
    /// The initial size of the per-connection pooled send frame buffer (default
    /// <see cref="DefaultSendBufferBytes"/>). It grows on demand up to <see cref="MaxOutboundFrameBytes"/>
    /// for a large frame and is trimmed back afterwards — the connection never retains the largest frame
    /// it ever sent. Size it to the typical frame so steady-state sends skip regrowth. Must be positive
    /// and no larger than <see cref="MaxOutboundFrameBytes"/>.
    /// </summary>
    public int InitialSendBufferBytes { get; set; } = DefaultSendBufferBytes;

    /// <summary>
    /// The maximum total unconsumed framed wire bytes for one inbound message (prefix/header/body/trailer
    /// included; default 1 MiB). The receive buffer and every stream read are hard-capped at this value.
    /// Bulk payloads belong in the staged-blob tier, not a frame.
    /// </summary>
    public int MaxInboundFrameBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// The maximum total framed wire bytes for one outbound message (prefix/header/body/trailer included;
    /// default 1 MiB). Stage 1 checks the completed frame before writing it; it does not yet bound the
    /// temporary framing buffer's allocation mechanics.
    /// </summary>
    public int MaxOutboundFrameBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// The maximum outbound sends admitted per connection at once — queued plus in-progress (default 256).
    /// At capacity a send fails deterministically with <see cref="ClientConnectionSendQueueFullException"/> before any
    /// frame memory is allocated; admitted conversation/RPC frames are never silently dropped. This bounds
    /// the waiter population a slow or stalled peer can accumulate.
    /// </summary>
    public int MaxPendingSends { get; set; } = 256;

    /// <summary>
    /// How long the peer may take to accept one physical write (default 30 s) before the connection ends with a
    /// <see cref="TimeoutException"/>; <see cref="Timeout.InfiniteTimeSpan"/> waits as long as TCP does. Time spent queued
    /// behind other sends does not count.
    /// </summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a closing connection may take: the message being handled finishes and the admitted outbound sends drain
    /// before the codec's token is cancelled and the raw transport is force-aborted (default 5 s). It counts from the
    /// call that closes the connection, and endpoint shutdown waits no longer for graceful teardown.
    /// Shutdown never abandons a connection task: after this grace period stragglers are aborted and then
    /// awaited to completion.
    /// </summary>
    public TimeSpan ShutdownGracePeriod { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether a principal has at most one connection on this endpoint of this node (default <see langword="false"/>): a
    /// new one ends the older one as <c>Replaced</c> before it is registered. The older connection of a device is nearly
    /// always a dead one the server has not noticed.
    /// </summary>
    public bool SingleConnectionPerPrincipal { get; set; }

    /// <summary>
    /// Optional TLS upgrade policy. Listener endpoints require <see cref="TcpServerTlsOptions"/>; dialers
    /// require <see cref="TcpClientTlsOptions"/>. TLS completes before framing and framed authentication, and
    /// a configured endpoint never falls back to plaintext after TLS failure.
    /// </summary>
    public TcpTlsOptions? Tls { get; set; }

    /// <summary>See the WebSocket adapter's equivalent: when set, the codec's <c>OnIdleAsync</c> fires per
    /// elapsed window without inbound traffic — the protocol-keepalive/dead-link hook.</summary>
    public TimeSpan? IdleTimeout { get; set; }

    /// <summary>How long the handshake may take before the socket is dropped (default 10 s) — an accepted
    /// client that never authenticates must not hold a slot forever.</summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Disables Nagle's algorithm on the connection's socket (default <see langword="true"/>): small
    /// telegrams leave immediately instead of being coalesced — Nagle interacting with delayed ACKs can
    /// stall serial request/reply device protocols by tens of milliseconds per exchange. Set
    /// <see langword="false"/> only for one-way bulk streams where packet count matters more than latency.
    /// </summary>
    public bool NoDelay { get; set; } = true;

    /// <summary>The transport tag stamped on connections (default <c>"tcp"</c>) — bounded telemetry
    /// vocabulary, never a behavioral switch.</summary>
    public string Transport { get; set; } = "tcp";
}

/// <summary>Options for a listening endpoint (devices dial in).</summary>
public sealed class ElarionTcpListenerOptions : ElarionTcpConnectionOptions {
    /// <summary>Where to listen — required. Port 0 binds dynamically; observe the bound endpoint via
    /// <see cref="OnListening"/>.</summary>
    public IPEndPoint? ListenEndPoint { get; set; }

    /// <summary>Called once with the actually bound endpoint after the listener starts (dynamic-port
    /// discovery for tests and self-registration).</summary>
    public Action<IPEndPoint>? OnListening { get; set; }

    /// <summary>
    /// Caps the live connections (handshaking included) on this endpoint; <see langword="null"/> (the
    /// default) is unbounded. At the cap, newly accepted sockets are closed immediately — the listener
    /// keeps accepting so a connect flood is shed without wedging the endpoint. The count-side complement
    /// to <see cref="ElarionTcpConnectionOptions.HandshakeTimeout"/>, which bounds how long a
    /// pre-authentication slot may be held, not how many exist.
    /// </summary>
    public int? MaxConcurrentConnections { get; set; }
}

/// <summary>Options for a dial-out endpoint (the gateway initiates the connection to the device).</summary>
public sealed class ElarionTcpDialerOptions : ElarionTcpConnectionOptions {
    /// <summary>The remote host to dial — required.</summary>
    public string? Host { get; set; }

    /// <summary>The remote port to dial — required.</summary>
    public int Port { get; set; }

    /// <summary>The first-retry delay of the jittered exponential reconnect backoff (default 1 s).</summary>
    public TimeSpan ReconnectMinDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The backoff ceiling (default 30 s).</summary>
    public TimeSpan ReconnectMaxDelay { get; set; } = TimeSpan.FromSeconds(30);
}
