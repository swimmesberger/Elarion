using System.Buffers;
using System.Text;
using Elarion.Abstractions.Connections;

namespace Elarion.Connections.Tcp;

/// <summary>
/// One live TCP connection: the adapter's <see cref="IClientConnectionSink"/>. The raw send legs
/// (<see cref="SendTextAsync"/>/<see cref="SendBinaryAsync"/>) go through the connection's bounded FIFO
/// outbound writer — safe from any thread, actor turn, or observer; a completed send means the complete
/// frame was physically written to the stream. The neutral sink members delegate to the connection's
/// codec, identical to every other adapter.
/// </summary>
public sealed class TcpClientConnection : IClientConnectionSink {
    private readonly TcpOutboundWriter _writer;
    private readonly TcpConnectionLifetime _lifetime;
    private readonly TimeSpan? _defaultInvokeTimeout;
    private readonly TimeProvider _timeProvider;
    private long _heardTicks;
    private IClientConnectionProtocol? _protocol;

    internal TcpClientConnection(
        ClientConnection connection, TcpOutboundWriter writer, TcpConnectionLifetime lifetime,
        TimeSpan? defaultInvokeTimeout, TimeProvider timeProvider) {
        ConnectionState = new ClientConnectionState(connection);
        _writer = writer;
        _lifetime = lifetime;
        _defaultInvokeTimeout = defaultInvokeTimeout;
        _timeProvider = timeProvider;
        _heardTicks = connection.ConnectedAt.UtcTicks;
    }

    /// <inheritdoc />
    public ClientConnectionState ConnectionState { get; }

    /// <inheritdoc />
    public ClientConnection Connection => ConnectionState.Current;

    /// <inheritdoc />
    public DateTimeOffset LastHeardAt => new(Volatile.Read(ref _heardTicks), TimeSpan.Zero);

    internal void Heard() {
        Volatile.Write(ref _heardTicks, _timeProvider.GetUtcNow().UtcTicks);
    }

    internal void AttachProtocol(IClientConnectionProtocol protocol) {
        _protocol = protocol;
    }

    internal IClientConnectionProtocol Protocol =>
        _protocol ?? throw new InvalidOperationException("The connection's protocol is not attached yet.");

    /// <summary>Sends one framed UTF-8 text message (write-side sugar over <see cref="SendBinaryAsync"/>);
    /// at-most-once, faults with <see cref="ClientConnectionClosedException"/> when the link is gone.</summary>
    public ValueTask SendTextAsync(string message, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        return SendBinaryAsync(Encoding.UTF8.GetBytes(message), ct);
    }

    /// <summary>
    /// Sends one message through the endpoint's framer via the connection's bounded FIFO writer. The send
    /// completes only after the complete frame was written to the stream. Faults with
    /// <see cref="ClientConnectionClosedException"/> when the link is gone,
    /// <see cref="TcpOutboundFrameTooLargeException"/> when framing exceeds
    /// <see cref="ElarionTcpConnectionOptions.MaxOutboundFrameBytes"/> (rejected before any byte is
    /// written; the connection stays open), or <see cref="ClientConnectionSendQueueFullException"/> when
    /// <see cref="ElarionTcpConnectionOptions.MaxPendingSends"/> sends are already admitted (deterministic
    /// saturation — nothing was queued). Cancellation before the frame reaches the stream withdraws it;
    /// cancellation during the physical write aborts the connection, because a partial frame may have
    /// corrupted stream boundaries.
    /// </summary>
    public ValueTask SendBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) {
        return _writer.SendAsync(message, ct);
    }

    /// <summary>
    /// The writer-based send (ADR-0066): <paramref name="serialize"/> writes the payload directly into the
    /// framed outbound buffer, so no per-message payload buffer is materialized — the low-allocation
    /// counterpart of <see cref="SendBinaryAsync(ReadOnlyMemory{byte}, CancellationToken)"/> with identical
    /// admission, backpressure (<see cref="ElarionTcpConnectionOptions.MaxPendingSends"/>), oversize, and
    /// completed-send semantics.
    /// </summary>
    /// <remarks>
    /// The callback runs synchronously exactly once and must not capture the writer beyond the call — on the
    /// uncontended path it writes into the connection's shared frame buffer between the framer's
    /// prologue/epilogue. <typeparamref name="TState"/> carries the caller's state without a closure
    /// allocation. A throwing callback (or a payload the framer rejects) faults only this send; the
    /// connection stays open.
    /// </remarks>
    /// <typeparam name="TState">Caller state handed to <paramref name="serialize"/> unchanged.</typeparam>
    /// <param name="state">The state <paramref name="serialize"/> receives.</param>
    /// <param name="serialize">Writes the complete payload onto the supplied writer, synchronously.</param>
    /// <param name="ct">A cancellation token; see the memory-based overload for its withdrawal semantics.</param>
    public ValueTask SendBinaryAsync<TState>(
        TState state, Action<TState, IBufferWriter<byte>> serialize, CancellationToken ct = default) {
        return _writer.SendAsync(state, serialize, ct);
    }

    /// <inheritdoc />
    /// <remarks>The peer sees the stream end, never the reason: a byte stream has no place for it, so a codec that wants
    /// to say more sends its own farewell first. What has not ended after
    /// <see cref="ElarionTcpConnectionOptions.ShutdownGracePeriod"/> is cut off.</remarks>
    public ValueTask CloseAsync(
        ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested, CancellationToken ct = default) {
        _lifetime.RequestGracefulClose(reason);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default)
        where TPayload : class {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(payload);
        return Protocol.SendAsync(name, payload, ct);
    }

    /// <inheritdoc />
    public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        string name, TRequest request, ClientInvokeOptions? options = null, CancellationToken ct = default)
        where TRequest : class {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(request);
        return Protocol.InvokeAsync<TRequest, TResponse>(
            name, request, options.WithDefaultTimeout(_defaultInvokeTimeout), ct);
    }
}
