using System.Net.WebSockets;
using System.Text;
using Elarion.Abstractions.Connections;

namespace Elarion.Connections.AspNetCore;

/// <summary>
/// One live WebSocket connection: the adapter's <see cref="IClientConnectionSink"/>. The raw send legs
/// (<see cref="SendTextAsync"/>/<see cref="SendBinaryAsync"/>, writes serialized — safe from any thread,
/// actor turn, or observer) are what proprietary codecs use directly; the neutral sink members delegate to
/// the connection's <see cref="IClientConnectionProtocol"/> so the wire encoding stays codec-owned.
/// </summary>
public sealed class WebSocketClientConnection : IClientConnectionSink {
    private readonly WebSocketConnectionLifetime _lifetime;
    private readonly TimeSpan? _defaultInvokeTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan? _silence;
    private long _heardTicks;
    private IClientConnectionProtocol? _protocol;

    // silence: for how long at most an open connection can have been without its client, the ping interval and the time a
    // ping may stay unanswered; null when no answer is asked for.
    internal WebSocketClientConnection(
        ClientConnection connection, WebSocketConnectionLifetime lifetime, TimeSpan? defaultInvokeTimeout,
        string? subprotocol, TimeProvider timeProvider, TimeSpan? silence) {
        ConnectionState = new ClientConnectionState(connection);
        _lifetime = lifetime;
        _defaultInvokeTimeout = defaultInvokeTimeout;
        Subprotocol = subprotocol;
        _timeProvider = timeProvider;
        _silence = silence;
        _heardTicks = connection.ConnectedAt.UtcTicks;
    }

    /// <summary>The subprotocol the client and <see cref="ElarionConnectionSocketOptions.Subprotocols"/> agreed on;
    /// <see langword="null"/> on an endpoint that names none.</summary>
    public string? Subprotocol { get; }

    /// <inheritdoc />
    public ClientConnectionState ConnectionState { get; }

    /// <inheritdoc />
    public ClientConnection Connection => ConnectionState.Current;

    /// <inheritdoc />
    public DateTimeOffset LastHeardAt {
        get {
            var heard = Volatile.Read(ref _heardTicks);
            // Every ping older than this was answered, or the socket would have been aborted.
            if (_silence is { } silence && !_lifetime.Closing.IsCompleted)
                heard = Math.Max(heard, _timeProvider.GetUtcNow().UtcTicks - silence.Ticks);
            return new DateTimeOffset(heard, TimeSpan.Zero);
        }
    }

    internal void Heard() {
        Volatile.Write(ref _heardTicks, _timeProvider.GetUtcNow().UtcTicks);
    }

    internal void AttachProtocol(IClientConnectionProtocol protocol) {
        _protocol = protocol;
    }

    internal IClientConnectionProtocol Protocol =>
        _protocol ?? throw new InvalidOperationException("The connection's protocol is not attached yet.");

    /// <summary>Sends one text frame; at-most-once, faults with
    /// <see cref="ClientConnectionClosedException"/> when the socket is gone or closing, and with
    /// <see cref="ClientConnectionSendQueueFullException"/> when
    /// <see cref="ElarionConnectionSocketOptions.MaxPendingSends"/> sends already wait for the client.</summary>
    public ValueTask SendTextAsync(string message, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        return _lifetime.SendAsync(
            Connection.ConnectionId, Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, ct);
    }

    /// <summary>Sends one binary frame; faults as <see cref="SendTextAsync"/> does.</summary>
    public ValueTask SendBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) {
        return _lifetime.SendAsync(Connection.ConnectionId, message, WebSocketMessageType.Binary, ct);
    }

    /// <inheritdoc />
    /// <remarks>The client receives a close frame behind the sends admitted before: <c>1000</c> for
    /// <see cref="ClientConnectionCloseReason.Requested"/>, <c>4001</c> for
    /// <see cref="ClientConnectionCloseReason.Replaced"/>, <c>1008</c> for
    /// <see cref="ClientConnectionCloseReason.Revoked"/> and <c>1012</c> for
    /// <see cref="ClientConnectionCloseReason.ServerStopping"/>. A client that does not answer it is cut off after
    /// <see cref="ElarionConnectionSocketOptions.CloseTimeout"/>.</remarks>
    public ValueTask CloseAsync(
        ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested, CancellationToken ct = default) {
        _lifetime.Close(reason);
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
