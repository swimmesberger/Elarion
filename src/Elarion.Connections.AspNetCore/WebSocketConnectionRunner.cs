using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using Elarion.Abstractions.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Connections.AspNetCore;

/// <summary>
/// One WebSocket connection from the upgrade request to its teardown: session, accept, handshake, registration, receive
/// loop, and the ordered end that <see cref="WebSocketConnectionLifetime"/> decides.
/// </summary>
internal static class WebSocketConnectionRunner {
    // A stopping host is soon replaced or restarted; the client is asked to wait a moment, not to give up.
    private const int StoppingRetryAfterSeconds = 5;

    public static async Task<IResult> RunAsync(
        HttpContext context, WebSocketConnectionHandler handler, ElarionConnectionSocketOptions options,
        CancellationToken ct) {
        var services = context.RequestServices;
        var stopping = services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        if (stopping.IsCancellationRequested) {
            context.Response.Headers.RetryAfter = StoppingRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var registry = services.GetRequiredService<IClientConnectionRegistry>();
        var timeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System;
        var logger = services.GetService<ILoggerFactory>()
                         ?.CreateLogger(typeof(WebSocketConnectionRunner).Namespace + ".ConnectionSocket")
                     ?? NullLogger.Instance;

        string? subprotocol = null;
        if (options.Subprotocols.Count > 0) {
            subprotocol = SelectSubprotocol(options.Subprotocols, context.WebSockets.WebSocketRequestedProtocols);
            if (subprotocol is null) return Results.BadRequest();
        }

        // The per-connection session (the binding-config lookup point): created from the upgrade request
        // before the socket is accepted, which is the last moment a client can be told why it is refused.
        var admission = await handler.CreateSessionAsync(context, ct);
        if (admission.Session is not { } session) return Refuse(context, admission);

        var overrides = session.Settings;
        var closeTimeout = overrides?.CloseTimeout ?? options.CloseTimeout;
        var keepAliveTimeout = overrides?.KeepAliveTimeout ?? options.KeepAliveTimeout;
        var maxPendingSends = overrides?.MaxPendingSends ?? options.MaxPendingSends;
        var sendTimeout = overrides?.SendTimeout ?? options.SendTimeout;
        ElarionConnectionSocketOptions.ValidateBounds(closeTimeout, keepAliveTimeout, maxPendingSends, sendTimeout);

        // A host that asks for answers gets an interval that is known here, because it says how long a client may be gone.
        var keepAliveInterval = overrides?.KeepAliveInterval ?? options.KeepAliveInterval
            ?? (keepAliveTimeout is null ? null : ElarionConnectionSocketOptions.KeepAliveIntervalWithTimeout);
        using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext {
            SubProtocol = subprotocol,
            KeepAliveInterval = keepAliveInterval,
            KeepAliveTimeout = keepAliveTimeout
        });
        using var reader = new WebSocketMessageReader(
            socket, overrides?.MaxMessageBytes ?? options.MaxMessageBytes,
            overrides?.ReceiveBufferBytes ?? options.ReceiveBufferBytes);
        using var lifetime = new WebSocketConnectionLifetime(
            socket, closeTimeout, maxPendingSends, sendTimeout, timeProvider, logger);
        // Registered per connection rather than kept in a set: a host that stops while the handshake runs is covered,
        // and so is one that stopped since the check above, because the callback then runs at once.
        using var onStopping = stopping.UnsafeRegister(
            static state => ((WebSocketConnectionLifetime)state!).Close(ClientConnectionCloseReason.ServerStopping),
            lifetime);
        using var onAborted = ct.UnsafeRegister(
            static state => ((WebSocketConnectionLifetime)state!).OnLinkLost(), lifetime);

        var ticket = await AuthenticateAsync(
            new WebSocketHandshakeContext(context, socket, reader), session, lifetime, overrides?.HandshakeTimeout ?? options.HandshakeTimeout);
        if (ticket is null || lifetime.End is not null) {
            lifetime.TryClose(ClientConnectionEnd.ByServer(ClientConnectionCloseReason.Requested),
                WebSocketCloseStatus.PolicyViolation, "unauthorized");
            await lifetime.WaitForQuietAsync();
            return Results.Empty;
        }

        var identity = new ClientConnection {
            ConnectionId = Guid.CreateVersion7().ToString("N"),
            Transport = overrides?.Transport ?? "websocket",
            Principal = ticket.Principal,
            PrincipalId = ticket.PrincipalId,
            Metadata = ticket.Metadata,
            RemoteAddress = context.Connection.RemoteIpAddress,
            ConnectedAt = timeProvider.GetUtcNow()
        };
        // The kernel-wide invoke default (per-call ClientInvokeOptions.Timeout still wins per call).
        var connectionDefaults = services.GetService<ElarionConnectionsOptions>() ?? new ElarionConnectionsOptions();
        var connection = new WebSocketClientConnection(
            identity, lifetime, connectionDefaults.DefaultInvokeTimeout, subprotocol, timeProvider,
            // Without an interval no ping is sent, and an open connection says nothing about its client.
            keepAliveTimeout is { } answer && keepAliveInterval is { } interval && interval > TimeSpan.Zero ? interval + answer : null);
        connection.AttachProtocol(session.CreateProtocol(connection));

        var registration = new ClientConnectionRegistration {
            // The options object stands for the endpoint: each mapping has its own.
            SinglePerPrincipalScope = options.SingleConnectionPerPrincipal ? options : null,
            CloseTimeout = closeTimeout
        };
        await ServeAsync(
            connection, registration, socket, reader, lifetime, registry, overrides?.IdleTimeout ?? options.IdleTimeout, logger, ct);
        return Results.Empty;
    }

    // The server's order decides: its list says which version it prefers to speak.
    private static string? SelectSubprotocol(IList<string> spoken, IList<string> offered) {
        foreach (var protocol in spoken)
            if (offered.Contains(protocol, StringComparer.Ordinal))
                return protocol;

        return null;
    }

    private static IResult Refuse(HttpContext context, WebSocketConnectionAdmission admission) {
        if (admission.Status == 0)
            throw new InvalidOperationException(
                "CreateSessionAsync returned neither a session nor a refusal. Return the session, or WebSocketConnectionAdmission.Refuse(status).");

        if (admission.RetryAfter is { } wait)
            context.Response.Headers.RetryAfter =
                ((long)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

        return Results.StatusCode(admission.Status);
    }

    // Null when the client is not let in; the lifetime then knows the status unless the session just said no.
    private static async Task<ClientConnectionTicket?> AuthenticateAsync(
        WebSocketHandshakeContext handshake, WebSocketConnectionSession session, WebSocketConnectionLifetime lifetime,
        TimeSpan timeout) {
        try {
            // The handshake is deadline-bounded: an accepted client that never authenticates must not hold
            // a slot forever.
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ConnectionToken);
            handshakeCts.CancelAfter(timeout);
            return await session.AuthenticateAsync(handshake, handshakeCts.Token);
        }
        catch (OperationCanceledException failure) {
            // Lost link or handshake deadline — either way nothing was registered. Cancelling a pending WebSocket
            // receive aborts the socket, so the close frame is best-effort: the peer may observe a reset instead;
            // the slot is freed regardless.
            lifetime.TryClose(ClientConnectionEnd.Failed(failure),
                WebSocketCloseStatus.PolicyViolation, "handshake timeout");
        }
        catch (WebSocketMessageTooLargeException failure) {
            lifetime.TryClose(ClientConnectionEnd.Failed(failure),
                WebSocketCloseStatus.MessageTooBig, "message too large");
        }
        catch (WebSocketException) {
            // The client vanished mid-handshake, or the socket was closed under it because the host stops — nothing
            // was registered, nothing to clean up.
        }

        return null;
    }

    private static async Task ServeAsync(
        WebSocketClientConnection connection, ClientConnectionRegistration registration, WebSocket socket,
        WebSocketMessageReader reader, WebSocketConnectionLifetime lifetime, IClientConnectionRegistry registry, TimeSpan? idleTimeout,
        ILogger logger, CancellationToken ct) {
        var connectionId = connection.Connection.ConnectionId;
        var receiving = Task.CompletedTask;
        var ownsRegistration = false;
        try {
            try {
                await registry.RegisterAsync(connection, registration, lifetime.ConnectionToken);
                ownsRegistration = true;
            }
            catch {
                // Observer cancellation can throw after the registry mutation. A duplicate-id failure,
                // however, belongs to another sink and must never unregister that live connection.
                ownsRegistration = registry.TryGet(connectionId, out var registered)
                                   && ReferenceEquals(registered, connection);
                throw;
            }

            // Critical codec setup is intentionally after registration (ordinary observers can see the
            // link) but before the first frame. Unlike observers it is awaited and fatal on failure.
            await connection.Protocol.OnOpenedAsync(connection.Connection, lifetime.ConnectionToken);
            receiving = ReceiveLoopAsync(connection, reader, lifetime, idleTimeout);
            await Task.WhenAny(receiving, lifetime.Closing);
            if (receiving.IsCompleted) {
                await receiving;
                lifetime.TryClose(ClientConnectionEnd.ByClient, WebSocketCloseStatus.NormalClosure, "closing");
            }
        }
        catch (WebSocketMessageTooLargeException failure) {
            lifetime.TryClose(ClientConnectionEnd.Failed(failure),
                WebSocketCloseStatus.MessageTooBig, "message too large");
        }
        catch (Exception failure) when (failure is WebSocketException
                                        || (failure is OperationCanceledException && ct.IsCancellationRequested)) {
            // Abrupt client death — a normal end of a long-lived socket.
            lifetime.TryClose(ClientConnectionEnd.Failed(failure), WebSocketCloseStatus.EndpointUnavailable, "lost");
        }
        catch (Exception failure) {
            if (lifetime.TryClose(ClientConnectionEnd.Failed(failure),
                    WebSocketCloseStatus.InternalServerError, "protocol failure"))
                logger.LogWarning(failure,
                    "Connection {ConnectionId} codec failed; closing the connection.", connectionId);
            else
                logger.LogDebug(failure, "Connection {ConnectionId} codec failed while closing.", connectionId);
        }

        await lifetime.WaitForQuietAsync();
        if (ownsRegistration) {
            // Before the client has answered the close: whether it ever does must not decide how long the application
            // takes a gone client for present. The codec learns of the end before the observers do — its pending
            // invokes and conversation waiters must fault, not hang.
            var end = lifetime.End!;
            await NotifyClosedSafelyAsync(connection, end, logger);
            await registry.UnregisterAsync(connectionId, end, CancellationToken.None);
        }

        await FinishSocketAsync(socket, reader, receiving, connectionId, logger);
    }

    // Reads until the client's own close frame, so the server's is not lost to a reset over unread data. The deadline
    // aborts the socket under a client that does not answer.
    private static async Task FinishSocketAsync(
        WebSocket socket, WebSocketMessageReader reader, Task receiving, string connectionId, ILogger logger) {
        try {
            await receiving;
        }
        catch (Exception failure) {
            // Either it decided how the connection ended and was reported there, or it came after that.
            logger.LogDebug(failure, "Connection {ConnectionId} ended its receive loop with a failure.", connectionId);
        }

        try {
            // A failed idle call leaves its read in flight, and a socket and its buffer take one read at a time.
            await reader.PendingRead;
            if (socket.State == WebSocketState.CloseSent) await reader.DiscardToCloseAsync();
        }
        catch (Exception failure) when (failure is WebSocketException or WebSocketMessageTooLargeException
                                            or OperationCanceledException or ObjectDisposedException) {
            logger.LogDebug("Connection {ConnectionId} was forced down: the client did not answer the close.",
                connectionId);
        }
    }

    // Failure-isolated: a throwing OnClosedAsync must never break teardown/unregistration.
    private static async ValueTask NotifyClosedSafelyAsync(
        WebSocketClientConnection connection, ClientConnectionEnd end, ILogger logger) {
        try {
            await connection.Protocol.OnClosedAsync(connection.Connection, end, CancellationToken.None);
        }
        catch (Exception failure) {
            logger.LogWarning(failure, "Connection {ConnectionId} codec OnClosedAsync failed.",
                connection.Connection.ConnectionId);
        }
    }

    // Returns on the client's close frame, and on the first message that arrives once the connection closes.
    private static async Task ReceiveLoopAsync(
        WebSocketClientConnection connection, WebSocketMessageReader reader, WebSocketConnectionLifetime lifetime,
        TimeSpan? idleTimeout) {
        while (true) {
            var message = idleTimeout is { } window
                ? await ReadWithIdleAsync(connection, reader, lifetime, window)
                : await reader.ReadAsync(CancellationToken.None);
            if (message is null || !lifetime.TryEnterCodec()) return;

            connection.Heard();
            try {
                if (message.Value.Type == WebSocketMessageType.Text)
                    await connection.Protocol.OnTextAsync(
                        Encoding.UTF8.GetString(message.Value.Payload.Span), lifetime.ConnectionToken);
                else
                    await connection.Protocol.OnBinaryAsync(message.Value.Payload, lifetime.ConnectionToken);
            }
            finally {
                lifetime.LeaveCodec();
            }
        }
    }

    // The idle race only engages when the read actually goes async — synchronous completions pay for no
    // timer or Task materialization. The pending read is never abandoned (a second concurrent receive on
    // one socket is invalid); idle ticks fire per elapsed window until data arrives.
    private static async ValueTask<WebSocketInboundMessage?> ReadWithIdleAsync(
        WebSocketClientConnection connection, WebSocketMessageReader reader, WebSocketConnectionLifetime lifetime,
        TimeSpan window) {
        var read = reader.ReadAsync(CancellationToken.None);
        if (read.IsCompletedSuccessfully) return read.Result;

        // If OnIdleAsync throws (documented dead-link detection) this loop ends while the read is still in flight;
        // the teardown awaits it before it touches the socket or gives the buffer back.
        var pending = read.AsTask();
        reader.PendingRead = pending;
        while (true) {
            using var delayCts = new CancellationTokenSource();
            var winner = await Task.WhenAny(pending, Task.Delay(window, delayCts.Token));
            if (winner == pending) {
                await delayCts.CancelAsync();
                return await pending;
            }

            // A closing connection has no idle window; only its last read is left.
            if (!lifetime.TryEnterCodec()) return await pending;

            try {
                await connection.Protocol.OnIdleAsync(lifetime.ConnectionToken);
            }
            finally {
                lifetime.LeaveCodec();
            }
        }
    }
}
