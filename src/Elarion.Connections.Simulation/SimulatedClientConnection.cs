using System.Collections.ObjectModel;
using System.Net;
using System.Security.Claims;
using System.Threading.Channels;
using Elarion.Abstractions.Connections;
using Elarion.Connections;

namespace Elarion.Connections.Simulation;

/// <summary>
/// An in-memory <see cref="IClientConnectionSink"/> double — no socket, no adapter: register it with the
/// real registry to drive twin, observer, presence, and bridge logic deterministically. Outbound
/// <see cref="SendAsync"/> calls land on <see cref="Sent"/> (await the next one); <see cref="InvokeAsync"/>
/// answers through <see cref="InvokeResponder"/>; <see cref="CloseAsync"/> makes further sends fault with
/// <see cref="ClientConnectionClosedException"/> — the teardown behavior production code must survive.
/// </summary>
/// <remarks>
/// This works because the kernel contracts never assume a socket (synthetic connections are first-class,
/// ADR-0053) — the same property production proxy taps rely on. Codec-level tests belong on a real
/// adapter instead (loopback TCP via <see cref="TcpSimulatorClient"/>, or Kestrel + <c>ClientWebSocket</c>).
/// </remarks>
public sealed class SimulatedClientConnection : IClientConnectionSink {
    private readonly Channel<SentMessage> _sent = Channel.CreateUnbounded<SentMessage>();
    private readonly Lock _gate = new();
    private ClientConnectionCloseReason? _closeReason;

    /// <summary>Creates the double; every argument is optional with test-friendly defaults.</summary>
    /// <param name="principalId">The registry index key (device id / user id).</param>
    /// <param name="transport">The transport tag (default <c>"test"</c>).</param>
    /// <param name="connectionId">Explicit id (e.g. to provoke duplicate registration); default a fresh v7.</param>
    /// <param name="principal">The connect-time principal; default an authenticated test identity.</param>
    /// <param name="metadata">Adapter-style metadata.</param>
    /// <param name="remoteAddress">The client's network address; none by default.</param>
    public SimulatedClientConnection(
        string? principalId = null,
        string transport = "test",
        string? connectionId = null,
        ClaimsPrincipal? principal = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        IPAddress? remoteAddress = null) {
        ConnectionState = new ClientConnectionState(new ClientConnection {
            ConnectionId = connectionId ?? Guid.CreateVersion7().ToString("N"),
            Transport = transport,
            Principal = principal ?? new ClaimsPrincipal(new ClaimsIdentity("test")),
            PrincipalId = principalId,
            RemoteAddress = remoteAddress,
            ConnectedAt = DateTimeOffset.UtcNow,
            Metadata = metadata ?? ReadOnlyDictionary<string, string>.Empty
        });
        LastHeardAt = Connection.ConnectedAt;
    }

    /// <inheritdoc />
    public ClientConnectionState ConnectionState { get; }

    /// <inheritdoc />
    public ClientConnection Connection => ConnectionState.Current;

    /// <inheritdoc />
    /// <remarks>The time the double was made, until a test sets another.</remarks>
    public DateTimeOffset LastHeardAt { get; set; }

    /// <summary>Everything sent through the neutral sink, in order; completes when closed.</summary>
    public ChannelReader<SentMessage> Sent => _sent.Reader;

    /// <summary>
    /// Answers <see cref="InvokeAsync"/>: receives (name, request), returns the response object (it must be
    /// assignable to the invocation's <c>TResponse</c>). Unset invocations fail loud with
    /// <see cref="NotSupportedException"/>, mirroring the codec seam's defaults. It also answers the client calls of the
    /// code under test; throw a <see cref="ClientCallException"/> to refuse one, and return <c>Unit.Value</c> for one
    /// without a result.
    /// </summary>
    public Func<string, object, ValueTask<object>>? InvokeResponder { get; set; }

    /// <summary>
    /// The invoke timeout the double applies when a call carries no per-call
    /// <see cref="ClientInvokeOptions.Timeout"/> — the same layering real adapters get from
    /// <c>ElarionConnectionsOptions.DefaultInvokeTimeout</c>, initialized to the same shipped value so a
    /// responder that never answers faults with <see cref="TimeoutException"/> instead of hanging the
    /// test. Set <see langword="null"/> for unbounded.
    /// </summary>
    public TimeSpan? DefaultInvokeTimeout { get; set; } = new ElarionConnectionsOptions().DefaultInvokeTimeout;

    /// <summary>The reason of the first <see cref="CloseAsync"/>; <see langword="null"/> while it is open.</summary>
    public ClientConnectionCloseReason? CloseReason {
        get {
            lock (_gate) {
                return _closeReason;
            }
        }
    }

    /// <summary>Whether <see cref="CloseAsync"/> was called.</summary>
    public bool IsClosed => CloseReason is not null;

    /// <summary>Ends the simulated connection: further sends and invokes fault, <see cref="Sent"/> completes, and
    /// <see cref="CloseReason"/> keeps the first reason. Unregistering from the registry, so that observers hear of it,
    /// stays the test's explicit step.</summary>
    /// <inheritdoc />
    public ValueTask CloseAsync(
        ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested, CancellationToken ct = default) {
        lock (_gate) {
            // Under the lock of SendAsync, so a send is either captured or refused, never lost between the two.
            if (_closeReason is null) {
                _closeReason = reason;
                _sent.Writer.TryComplete();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default)
        where TPayload : class {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(payload);
        var connection = Connection;
        lock (_gate) {
            ThrowIfClosed(connection);
            _sent.Writer.TryWrite(new SentMessage(name, payload));
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        string name, TRequest request, ClientInvokeOptions? options = null, CancellationToken ct = default)
        where TRequest : class {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(request);
        var connection = Connection;
        ThrowIfClosed(connection);
        if (InvokeResponder is not { } responder)
            throw new NotSupportedException(
                "Set SimulatedClientConnection.InvokeResponder to answer InvokeAsync in this test.");

        // The same timeout layering real adapters apply: per-call wins, else the default bounds the wait,
        // else the caller's token is the only bound.
        var timeout = options?.Timeout ?? DefaultInvokeTimeout;
        if (options?.BeforeSend is { } beforeSend) await beforeSend(ct);
        var reply = responder(name, request).AsTask();
        var response = timeout is { } window
            ? await reply.WaitAsync(window, ct)
            : await reply.WaitAsync(ct);
        return (TResponse)response;
    }

    private void ThrowIfClosed(ClientConnection connection) {
        if (IsClosed) throw new ClientConnectionClosedException(connection.ConnectionId);
    }

    /// <summary>One captured outbound send.</summary>
    public readonly record struct SentMessage(string Name, object Payload);
}
