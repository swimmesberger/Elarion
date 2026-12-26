using System.Net.WebSockets;
using Elarion.Abstractions.Connections;
using Microsoft.Extensions.Logging;

namespace Elarion.Connections.AspNetCore;

/// <summary>
/// The one owner of a WebSocket connection's end (ADR-0268), the counterpart of the TCP adapter's. Every initiator — the
/// sink, a stopping host, a failing codec, the client's own close — goes through <see cref="TryClose"/>, so the first one
/// decides how the connection ended. From then on no send is admitted and no message reaches the codec, the close frame
/// goes out behind the sends admitted before, and a deadline forces the socket down whatever the client does.
/// </summary>
/// <remarks>
/// The pending receive is never cancelled to end a connection: cancelling a receive aborts the socket, and with it the
/// close frame. The runner stops waiting for the receive instead, and lets it end with the client's close frame or with
/// the deadline.
/// </remarks>
internal sealed class WebSocketConnectionLifetime : IDisposable {
    private const WebSocketCloseStatus ReplacedStatus = (WebSocketCloseStatus)4001;
    private const WebSocketCloseStatus ServiceRestartStatus = (WebSocketCloseStatus)1012;

    private readonly Lock _gate = new();
    private readonly WebSocket _socket;
    private readonly TimeSpan _closeTimeout;
    private readonly int _maxPendingSends;
    private readonly SendDeadline _sendDeadline;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _sendTurn = new(1, 1);
    private readonly CancellationTokenSource _connectionCts = new();
    private readonly TaskCompletionSource _closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _codecIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pendingSends;
    private Task _closeFrame = Task.CompletedTask;
    private ITimer? _deadline;
    private ClientConnectionEnd? _end;
    private bool _codecBusy;
    private bool _disposed;

    public WebSocketConnectionLifetime(
        WebSocket socket, TimeSpan closeTimeout, int maxPendingSends, TimeSpan sendTimeout, TimeProvider timeProvider,
        ILogger logger) {
        _socket = socket;
        _closeTimeout = closeTimeout;
        _timeProvider = timeProvider;
        _logger = logger;
        _maxPendingSends = maxPendingSends;
        _sendDeadline = new SendDeadline(sendTimeout, timeProvider, OnSendExpired);
    }

    /// <summary>The token of the codec, the observers and the handshake: cancelled when the link is lost or when the
    /// close timeout has passed, not when a close begins.</summary>
    public CancellationToken ConnectionToken => _connectionCts.Token;

    /// <summary>Completes when the connection begins to close, whoever caused it.</summary>
    public Task Closing => _closing.Task;

    /// <summary>How the connection ended, or <see langword="null"/> while it is open.</summary>
    public ClientConnectionEnd? End {
        get {
            lock (_gate) {
                return _end;
            }
        }
    }

    /// <summary>Ends the connection from the server's side.</summary>
    public void Close(ClientConnectionCloseReason reason) {
        var (status, text) = reason switch {
            ClientConnectionCloseReason.Replaced => (ReplacedStatus, "replaced"),
            ClientConnectionCloseReason.Revoked => (WebSocketCloseStatus.PolicyViolation, "revoked"),
            ClientConnectionCloseReason.ServerStopping => (ServiceRestartStatus, "server-stopping"),
            _ => (WebSocketCloseStatus.NormalClosure, "closing")
        };
        TryClose(ClientConnectionEnd.ByServer(reason), status, text);
    }

    /// <summary>Begins the end; <see langword="false"/> when it had begun, and the earlier cause stays.</summary>
    public bool TryClose(ClientConnectionEnd end, WebSocketCloseStatus status, string text) {
        Task turn;
        lock (_gate) {
            if (_disposed || _end is not null) return false;

            _end = end;
            if (!_codecBusy) _codecIdle.TrySetResult();
            StartDeadlineLocked();
            // Queued under the lock that admits sends: behind every send admitted before, before none refused after.
            turn = _sendTurn.WaitAsync(CancellationToken.None);
        }

        _closeFrame = SendCloseFrameAsync(turn, status, text);
        _closing.TrySetResult();
        return true;
    }

    /// <summary>The link is gone without a close frame. What still runs is told, and gets the close timeout to end.</summary>
    public void OnLinkLost() {
        lock (_gate) {
            if (_disposed) return;

            StartDeadlineLocked();
        }

        CancelConnectionToken();
    }

    /// <summary>Claims the codec for one inbound call; <see langword="false"/> once the connection closes.</summary>
    public bool TryEnterCodec() {
        lock (_gate) {
            if (_end is not null) return false;

            _codecBusy = true;
            return true;
        }
    }

    /// <summary>The inbound call returned.</summary>
    public void LeaveCodec() {
        lock (_gate) {
            _codecBusy = false;
            if (_end is not null) _codecIdle.TrySetResult();
        }
    }

    /// <summary>Waits, once the connection closes, until the codec is idle, the admitted sends have settled and the close
    /// frame is out or has failed. The deadline bounds it for a codec that honors its token.</summary>
    public async Task WaitForQuietAsync() {
        await _closing.Task;
        await _codecIdle.Task;
        await _closeFrame;
    }

    /// <summary>Sends one message, in turn. The order of the calls is the order on the wire.</summary>
    public async ValueTask SendAsync(
        string connectionId, ReadOnlyMemory<byte> payload, WebSocketMessageType type, CancellationToken ct) {
        Task turn;
        lock (_gate) {
            if (_end is not null || _socket.State != WebSocketState.Open)
                throw new ClientConnectionClosedException(connectionId);

            if (_pendingSends >= _maxPendingSends)
                throw new ClientConnectionSendQueueFullException(connectionId, _maxPendingSends);

            _pendingSends++;
            turn = _sendTurn.WaitAsync(ct);
        }

        try {
            await turn;
            await SendInTurnAsync(connectionId, payload, type, ct);
        }
        finally {
            lock (_gate) {
                _pendingSends--;
            }
        }
    }

    private async ValueTask SendInTurnAsync(
        string connectionId, ReadOnlyMemory<byte> payload, WebSocketMessageType type, CancellationToken ct) {
        try {
            var send = _socket.SendAsync(payload, type, true, ct);
            if (send.IsCompleted) {
                await send;
                return;
            }

            _sendDeadline.Start();
            try {
                await send;
            }
            finally {
                _sendDeadline.Stop();
            }

            // Kestrel completes a write that waited when its connection is aborted, as if the client had taken it.
            if (_socket.State == WebSocketState.Aborted)
                throw new ClientConnectionClosedException(connectionId,
                    (Exception?)_sendDeadline.Failure
                    ?? new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // A cancelled WebSocket send leaves the socket in an indeterminate state — abort it so the receive loop
            // tears the connection down instead of framing garbage.
            _socket.Abort();
            throw;
        }
        catch (Exception failure) when (failure is WebSocketException or ObjectDisposedException
                                            or OperationCanceledException) {
            // Without the caller's cancellation an OperationCanceledException is how an aborted socket ends a send.
            throw new ClientConnectionClosedException(connectionId, _sendDeadline.Failure ?? failure);
        }
        finally {
            _sendTurn.Release();
        }
    }

    public void Dispose() {
        lock (_gate) {
            _disposed = true;
            _deadline?.Dispose();
        }

        _sendDeadline.Dispose();
        _connectionCts.Dispose();
    }

    // Never throws: a close frame to a dying socket is best effort, the deadline ends the connection regardless.
    private async Task SendCloseFrameAsync(Task turn, WebSocketCloseStatus status, string text) {
        await turn;
        try {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _socket.CloseOutputAsync(status, text, CancellationToken.None);
        }
        catch (Exception failure) {
            _logger.LogDebug(failure, "The close frame {Status} could not be sent.", (int)status);
        }
        finally {
            _sendTurn.Release();
        }
    }

    private void StartDeadlineLocked() {
        _deadline ??= _timeProvider.CreateTimer(
            static state => ((WebSocketConnectionLifetime)state!).ForceDown(), this, _closeTimeout,
            Timeout.InfiniteTimeSpan);
    }

    // A part of the frame may be on the wire, so nothing else can be said on this socket, a close frame included.
    private void OnSendExpired() {
        TryClose(ClientConnectionEnd.Failed(_sendDeadline.Failure!), WebSocketCloseStatus.EndpointUnavailable, "");
        ForceDown();
    }

    // The socket first: the token's callbacks are the application's and may take their time.
    private void ForceDown() {
        _socket.Abort();
        CancelConnectionToken();
    }

    private void CancelConnectionToken() {
        try {
            _connectionCts.Cancel();
        }
        catch (ObjectDisposedException) {
            // The runner finished first — the connection is already down.
        }
        catch (AggregateException failure) {
            // A callback the application registered threw. On a timer's thread that would end the process.
            _logger.LogWarning(failure, "A cancellation callback of a closing connection failed.");
        }
    }
}
