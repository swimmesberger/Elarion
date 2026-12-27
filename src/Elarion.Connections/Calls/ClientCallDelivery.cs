using System.Collections.Concurrent;
using System.Text.Json;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Connections;

/// <summary>Brings a client call to a connection of this node and says what became of it (spec 0133).</summary>
/// <remarks>
/// It ends a call itself when the time is over or the connection has gone, so a codec that forgets either cannot hold a
/// caller. It observes the registry for the second.
/// </remarks>
internal sealed class ClientCallDelivery(
    IServiceProvider services,
    ClientCallCatalog catalog,
    IElarionJsonSerialization json,
    TimeProvider? timeProvider = null,
    ILogger<ClientCallDelivery>? logger = null) : IClientCallReceiver, IClientConnectionObserver {
    private readonly ILogger<ClientCallDelivery> _logger = logger ?? NullLogger<ClientCallDelivery>.Instance;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // The calls that are out, with the id of their connection. There are few: somebody waits for each.
    private readonly ConcurrentDictionary<CancellationTokenSource, string> _out = new();

    // Not a constructor parameter: the registry asks for its observers, and this is one.
    private IClientConnectionRegistry Registry => services.GetRequiredService<IClientConnectionRegistry>();

    /// <summary>
    /// Asks the connection of this node the target names. A connection that is not ready or has no calls is passed over, and
    /// at most one is asked.
    /// </summary>
    /// <param name="target">The connection to ask.</param>
    /// <param name="declared">The call's declaration.</param>
    /// <param name="call">The call's arguments.</param>
    /// <param name="timeout">How long it may take, the waits of the codec included.</param>
    /// <param name="beforeSend">What <see cref="ClientInvokeOptions.BeforeSend"/> has.</param>
    /// <param name="cancellationToken">The caller's; the only one whose cancellation throws.</param>
    public async ValueTask<ClientCallReply> DeliverAsync(ClientCallTarget target, ClientCallDescriptor declared, object call,
        TimeSpan timeout, Func<CancellationToken, ValueTask>? beforeSend, CancellationToken cancellationToken) {
        var started = _time.GetTimestamp();
        var reply = new ClientCallReply(ClientCallOutcome.NotConnected) { PassedOver = true };
        foreach (var connection in Find(target)) {
            var left = timeout - _time.GetElapsedTime(started);
            if (left <= TimeSpan.Zero) return new ClientCallReply(ClientCallOutcome.Busy);

            var asked = await AskAsync(connection, declared, call, left, beforeSend, cancellationToken)
                .ConfigureAwait(false);
            if (!asked.PassedOver) return asked;
            if (asked.Outcome == ClientCallOutcome.Unsupported) reply = asked;
        }

        return reply;
    }

    /// <inheritdoc />
    public bool Holds(ClientCallTarget target) {
        ArgumentNullException.ThrowIfNull(target);
        return Find(target).Any();
    }

    /// <inheritdoc />
    public async ValueTask<ClientCallAnswer> ReceiveAsync(ClientCallRequest request,
        Func<CancellationToken, ValueTask> beforeSend, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(beforeSend);
        if (catalog.Find(request.Name) is not { } declared) {
            _logger.LogWarning(
                "The client call {ClientCall} of another node is not declared on this one, which has the connection. Do both "
                + "nodes run the same version, with the same modules switched on?", request.Name);
            return new ClientCallAnswer { Outcome = ClientCallOutcome.Unsupported };
        }

        object call;
        try {
            call = JsonSerializer.Deserialize(request.Arguments, json.GetTypeInfo(declared.CallType))
                   ?? throw new JsonException();
        }
        catch (JsonException) {
            _logger.LogWarning(
                "The arguments of the client call {ClientCall} from another node do not fit its declaration on this one.",
                request.Name);
            return new ClientCallAnswer { Outcome = ClientCallOutcome.Unsupported };
        }

        var reply = await DeliverAsync(request.Target, declared, call, request.Timeout, beforeSend, cancellationToken)
            .ConfigureAwait(false);
        return new ClientCallAnswer {
            Outcome = reply.Outcome, Error = reply.Error,
            Result = reply.Result is null or Unit ? null : JsonSerializer.Serialize(reply.Result, json.GetTypeInfo(declared.ResultType))
        };
    }

    /// <inheritdoc />
    public ValueTask OnConnectedAsync(IClientConnectionSink connection, CancellationToken ct = default) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask OnDisconnectedAsync(ClientConnection connection, ClientConnectionEnd end,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(connection);
        foreach (var (ended, connectionId) in _out)
            if (connectionId == connection.ConnectionId)
                ended.Cancel();

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask OnIdentityPromotedAsync(ClientConnection previous, ClientConnection current,
        CancellationToken ct = default) {
        return ValueTask.CompletedTask;
    }

    private IEnumerable<IClientConnectionSink> Find(ClientCallTarget target) {
        if (target.ConnectionId is { } id) return Registry.TryGet(id, out var connection) ? [connection] : [];

        return Registry.GetForPrincipal(target.PrincipalId!).OrderByDescending(static sink => sink.Connection.ConnectedAt);
    }

    private async ValueTask<ClientCallReply> AskAsync(IClientConnectionSink connection,
        ClientCallDescriptor declared, object call, TimeSpan left, Func<CancellationToken, ValueTask>? beforeSend,
        CancellationToken cancellationToken) {
        var connectionId = connection.Connection.ConnectionId;
        // Not disposed: the end of the connection can cancel it at any time, and it holds no timer.
        var ended = new CancellationTokenSource();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ended.Token);
        _out[ended] = connectionId;
        Task<object?>? asked = null;
        try {
            // Its end is told once, and that can have been before the line above.
            if (!Registry.TryGet(connectionId, out _)) return new ClientCallReply(ClientCallOutcome.NotConnected) { PassedOver = true };

            var options = new ClientInvokeOptions { Timeout = ClientCallLimits.Within(left), BeforeSend = beforeSend };
            asked = declared.InvokeAsync(connection, call, options, stop.Token).AsTask();
            var result = await asked.WaitAsync(left, _time, stop.Token).ConfigureAwait(false);
            return Check(declared, result);
        }
        catch (ClientCallException refused) {
            return refused.Reason switch {
                ClientCallFailureReason.NotReady => new ClientCallReply(ClientCallOutcome.NotConnected) { PassedOver = true },
                ClientCallFailureReason.Busy => new ClientCallReply(ClientCallOutcome.Busy),
                ClientCallFailureReason.Unknown => new ClientCallReply(ClientCallOutcome.Unsupported),
                _ => new ClientCallReply(ClientCallOutcome.Failed) { Error = ClientCallLimits.Cut(refused.Message) }
            };
        }
        catch (NotSupportedException) when (asked is { IsFaulted: true }) {
            return new ClientCallReply(ClientCallOutcome.Unsupported) { PassedOver = true };
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) {
            // Whatever the codec made of it, the caller has gone.
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException
                                            or ClientConnectionClosedException) {
            return new ClientCallReply(ClientCallOutcome.NoAnswer);
        }
        catch (Exception failure) {
            // Not its message, which can quote the answer.
            _logger.LogWarning(
                "The client call {ClientCall} got no usable answer: {Exception}{StackTrace}", declared.Name,
                failure.GetType().FullName, Environment.NewLine + failure.StackTrace);
            return new ClientCallReply(ClientCallOutcome.NoAnswer);
        }
        finally {
            _out.TryRemove(ended, out _);
            // Whoever waited has gone: a call the codec still holds back is not to be sent any more.
            await stop.CancelAsync().ConfigureAwait(false);
            _ = asked?.ContinueWith(static task => task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    // The answer's own rules (FR-011). A codec may use any encoding, so the size is that of the JSON the answer would be.
    private ClientCallReply Check(ClientCallDescriptor declared, object? result) {
        if (declared.ResultType == typeof(Unit)) return new ClientCallReply(ClientCallOutcome.Answered) { Result = Unit.Value };

        if (result is null) {
            _logger.LogWarning("The client call {ClientCall} was answered without a result.", declared.Name);
            return new ClientCallReply(ClientCallOutcome.NoAnswer);
        }

        var size = JsonSerializer.SerializeToUtf8Bytes(result, json.GetTypeInfo(declared.ResultType)).Length;
        if (size <= ClientCallLimits.MaxBytes) return new ClientCallReply(ClientCallOutcome.Answered) { Result = result };

        _logger.LogWarning("The answer to the client call {ClientCall} has {Size} bytes of JSON, more than the {Limit} allowed.",
            declared.Name, size, ClientCallLimits.MaxBytes);
        return new ClientCallReply(ClientCallOutcome.NoAnswer);
    }
}
