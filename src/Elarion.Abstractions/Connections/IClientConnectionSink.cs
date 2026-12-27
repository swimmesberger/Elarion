namespace Elarion.Abstractions.Connections;

/// <summary>
/// The per-connection outbound port, implemented by the transport adapter: push a named payload to this one
/// client (<see cref="SendAsync"/>), or address it and await its answer (<see cref="InvokeAsync"/> —
/// server→client RPC). Framing, correlation, and encoding are adapter-owned; the seam defines only <i>what</i>
/// travels: a wire name plus a typed payload. <see cref="CloseAsync"/> ends the connection.
/// </summary>
/// <remarks>
/// <para>
/// The sink is deliberately <b>node-local</b>: you can only talk to a client you hold. <see cref="IClientCalls"/> asks a
/// client on whichever node it is. A conversation with a client held elsewhere composes from the shipped pieces (a
/// connection-owning single-homed actor plus the role-holder proxy), never from a foundation-level connection directory.
/// </para>
/// <para>
/// Server→client <b>facts</b> should not go through raw <see cref="SendAsync"/> — client events remain the
/// one semantic model for facts (topic catalog, subscribe-time authorization, cross-node fan-out), and a
/// connection adapter is just another delivery leg for them. The sink is for conversation-shaped traffic:
/// replies, adapter control frames, and RPC into the client.
/// </para>
/// <para>
/// Encoding is adapter-owned. JSON adapters serialize through the canonical accessor
/// (<c>IElarionJsonSerialization</c>), so payload types must be reachable from a registered
/// <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>; binary adapters encode the same
/// contracts in their own framing.
/// </para>
/// </remarks>
public interface IClientConnectionSink {
    /// <summary>
    /// The atomic snapshot source owned by this adapter connection. The registry publishes normalized and
    /// promoted snapshots through it; application code reads <see cref="ClientConnectionState.Current"/>.
    /// </summary>
    ClientConnectionState ConnectionState { get; }

    /// <summary>
    /// The current immutable connection snapshot. Capture this property once at an operation boundary.
    /// </summary>
    ClientConnection Connection => ConnectionState.Current;

    /// <summary>
    /// When the server last had a sign of the client (ADR-0270): the connection's beginning, its last inbound message, or,
    /// where the adapter ends a connection whose client leaves its pings unanswered, the latest time such an answer proves.
    /// </summary>
    /// <remarks>
    /// An open connection alone proves nothing: a client whose power was cut leaves it open for a long time. An adapter that
    /// cannot tell answers the last inbound message.
    /// </remarks>
    DateTimeOffset LastHeardAt { get; }

    /// <summary>
    /// Pushes <paramref name="payload"/> to the client as <paramref name="name"/>, fire-and-forget:
    /// <b>at-most-once</b>, no acknowledgement, no redelivery. If the client is gone the send may surface
    /// <see cref="ClientConnectionClosedException"/> or complete as a no-op, depending on when the adapter
    /// learns of the disconnect — callers must not treat completion as proof of delivery.
    /// </summary>
    /// <typeparam name="TPayload">The payload contract type.</typeparam>
    /// <param name="name">The client-side operation name (wire name; the client routes on it).</param>
    /// <param name="payload">The payload instance.</param>
    /// <param name="ct">A cancellation token observed while handing the frame to the transport.</param>
    ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default)
        where TPayload : class;

    /// <summary>
    /// Invokes <paramref name="name"/> on the client with <paramref name="request"/> and awaits its reply.
    /// Completes with the client's response, or faults with <see cref="ClientConnectionClosedException"/>
    /// (the connection ended first), <see cref="TimeoutException"/> (no reply within the effective
    /// timeout), or <see cref="OperationCanceledException"/> — <b>never silently</b>. The effective
    /// timeout layers: per-call <see cref="ClientInvokeOptions.Timeout"/> when set, else the adapter's
    /// configured default (<c>ElarionConnectionsOptions.DefaultInvokeTimeout</c>, 30 seconds out of the
    /// box), else unbounded (only when that default was explicitly configured to <see langword="null"/>).
    /// The invoke is at-most-once: a fault leaves unknown whether the client observed the call, so
    /// anything the client does in response must be safe to re-request.
    /// </summary>
    /// <typeparam name="TRequest">The request contract type.</typeparam>
    /// <typeparam name="TResponse">The expected response contract type.</typeparam>
    /// <param name="name">The client-side operation name (wire name).</param>
    /// <param name="request">The request payload.</param>
    /// <param name="options">Per-call options; <see langword="null"/> applies the adapter defaults — the
    /// call stays bounded by the configured default invoke timeout.</param>
    /// <param name="ct">A cancellation token; cancelling abandons the wait, not the client's execution.</param>
    ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        string name,
        TRequest request,
        ClientInvokeOptions? options = null,
        CancellationToken ct = default)
        where TRequest : class;

    /// <summary>
    /// Ends the connection and tells the codec and the observers why (ADR-0268). It does not ask the client: no further
    /// message reaches the codec, sends made after the call fault with <see cref="ClientConnectionClosedException"/>, and
    /// the transport is forced down when the adapter's close timeout has passed, whether the client answered or not.
    /// </summary>
    /// <remarks>
    /// The call returns without waiting for the end, so a codec may close its own connection while it handles a message
    /// and an observer may refuse a new arrival. A message being handled may finish until the close timeout, and sends
    /// admitted before the call still go out. A second call changes nothing: the first reason stays.
    /// </remarks>
    /// <param name="reason">Why; an adapter whose wire can carry it tells the client.</param>
    /// <param name="ct">Observed only by an adapter that has to wait to hand the request over; the shipped adapters do
    /// not, and close even when it is already cancelled.</param>
    ValueTask CloseAsync(
        ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested,
        CancellationToken ct = default);
}
