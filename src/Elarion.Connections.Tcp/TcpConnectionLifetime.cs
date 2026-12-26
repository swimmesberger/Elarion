using Elarion.Abstractions.Connections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Connections.Tcp;

/// <summary>
/// The one owner of a TCP connection's close transition: <c>Open → Closing → Closed</c>. Every close
/// initiator — peer EOF, explicit <see cref="TcpClientConnection.CloseAsync"/>, host/endpoint shutdown,
/// TLS/framing/codec/write failures, endpoint reconfiguration — funnels through
/// <see cref="TryBeginClose"/>, so the first cause wins and receive cancellation, writer drain/abort,
/// raw-transport disposal, and terminal completion each happen exactly once regardless of how many
/// initiators race.
/// </summary>
internal sealed class TcpConnectionLifetime : IDisposable {
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _receiveCts = new();
    private readonly CancellationTokenSource _connectionCts = new();
    private readonly CancellationTokenRegistration _hostStopping;
    private TimeSpan _gracePeriod;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly IDisposable _transport;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TcpOutboundWriter? _writer;
    private ClientConnectionEnd? _end;
    private ITimer? _deadline;
    private bool _forced;
    private bool _transportDisposed;
    private bool _disposed;

    /// <param name="transport">The raw transport an abort disposes.</param>
    /// <param name="gracePeriod">How long the end may take before it is forced.</param>
    /// <param name="timeProvider">The clock of the grace period.</param>
    /// <param name="logger">Where a failing cancellation callback of the application is reported.</param>
    /// <param name="hostToken">Fires when the host or the endpoint stops, which ends the connection as
    /// <see cref="ClientConnectionCloseReason.ServerStopping"/>.</param>
    public TcpConnectionLifetime(
        IDisposable transport, TimeSpan gracePeriod, TimeProvider timeProvider, ILogger? logger = null,
        CancellationToken hostToken = default) {
        _transport = transport;
        _gracePeriod = gracePeriod;
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger.Instance;
        _hostStopping = hostToken.UnsafeRegister(
            static state => ((TcpConnectionLifetime)state!).RequestGracefulClose(
                ClientConnectionCloseReason.ServerStopping), this);
    }

    /// <summary>Cancelled when close begins — the token of the reads. A TCP read is safe to give up: nothing the peer
    /// sends after that is wanted.</summary>
    public CancellationToken ReceiveToken => _receiveCts.Token;

    /// <summary>The token of the codec and the observers: cancelled when the connection is forced down or its grace
    /// period has passed, so a message being handled at the close may finish.</summary>
    public CancellationToken ConnectionToken => _connectionCts.Token;

    /// <summary>Resolves when the runner has fully torn the connection down (state <c>Closed</c>).</summary>
    public Task Completion => _completion.Task;

    public bool CloseRequested {
        get {
            lock (_gate) {
                return _end is not null;
            }
        }
    }

    /// <summary>How the connection ended, as the first initiator said; <see langword="null"/> while it is open.</summary>
    public ClientConnectionEnd? End {
        get {
            lock (_gate) {
                return _end;
            }
        }
    }

    /// <summary>Whether the close was forced (raw transport aborted) rather than drained gracefully.</summary>
    public bool WasForced {
        get {
            lock (_gate) {
                return _forced;
            }
        }
    }

    /// <summary>How long the end may take. The session of a connection may change it while the connection is open.</summary>
    public TimeSpan GracePeriod {
        get {
            lock (_gate) {
                return _gracePeriod;
            }
        }
        set {
            lock (_gate) {
                _gracePeriod = value;
            }
        }
    }

    /// <summary>Attaches the outbound writer once it exists (after the framed handshake).</summary>
    public void AttachWriter(TcpOutboundWriter writer) {
        _writer = writer;
    }

    /// <summary>Records the first cause, stops the reads and starts the grace period. Later calls are no-ops, so
    /// competing initiators cannot overwrite the cause.</summary>
    public bool TryBeginClose(ClientConnectionEnd end) {
        lock (_gate) {
            if (_disposed || _end is not null) return false;

            _end = end;
            _deadline = _timeProvider.CreateTimer(
                static state => ((TcpConnectionLifetime)state!).ForceDown(), this, _gracePeriod,
                Timeout.InfiniteTimeSpan);
        }

        Cancel(_receiveCts);
        return true;
    }

    /// <summary>
    /// Requests a graceful close: no new outbound sends are admitted, already-admitted sends drain, the
    /// receive loop stops, and the runner performs the once-only teardown (codec close, unregister,
    /// disposal). What has not ended after the grace period is forced down. Idempotent.
    /// </summary>
    public void RequestGracefulClose(ClientConnectionCloseReason reason) {
        TryBeginClose(ClientConnectionEnd.ByServer(reason));
        _writer?.BeginGracefulClose();
    }

    /// <summary>The connection failed: it ends with <paramref name="failure"/>, unless it was already closing, and is
    /// forced down.</summary>
    public void Abort(Exception failure) {
        TryBeginClose(ClientConnectionEnd.Failed(failure));
        ForceDown();
    }

    /// <summary>
    /// Forces a closing connection down: pending sends fault, the raw transport is disposed so blocked reads and
    /// writes fail immediately, the codec's token is cancelled, and the runner completes its teardown. Idempotent.
    /// </summary>
    public void ForceDown() {
        Exception? failure;
        lock (_gate) {
            if (_disposed || _forced) return;

            _forced = true;
            failure = _end?.Failure;
        }

        // The transport before the codec's token: its callbacks are the application's and may take their time.
        _writer?.Abort(failure);
        DisposeTransport();
        Cancel(_receiveCts);
        Cancel(_connectionCts);
    }

    /// <summary>Disposes the raw transport exactly once (also the normal end-of-runner disposal path).</summary>
    public void DisposeTransport() {
        lock (_gate) {
            if (_transportDisposed) return;

            _transportDisposed = true;
        }

        try {
            _transport.Dispose();
        }
        catch (Exception) {
            // Disposing a dying socket is best-effort; teardown continues regardless.
        }
    }

    /// <summary>Marks the terminal state: teardown finished, the runner is about to return.</summary>
    public void MarkClosed() {
        _completion.TrySetResult();
    }

    private void Cancel(CancellationTokenSource source) {
        try {
            source.Cancel();
        }
        catch (ObjectDisposedException) {
            // A late initiator raced runner completion — the connection is already down.
        }
        catch (AggregateException failure) {
            // A callback the application registered threw. On a timer's thread that would end the process.
            _logger.LogWarning(failure, "A cancellation callback of a closing connection failed.");
        }
    }

    public void Dispose() {
        _hostStopping.Dispose();
        lock (_gate) {
            _disposed = true;
            _deadline?.Dispose();
        }

        _receiveCts.Dispose();
        _connectionCts.Dispose();
    }
}
