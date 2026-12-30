using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Coordination;
using Elarion.Sql;
using Elarion.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Connections.PostgreSql;

/// <summary>
/// Brings client calls to the connections of other nodes (ADR-0282): the caller writes a row and tells every node, the node
/// that has the connection takes the row, asks, and writes the answer. Nothing says where a connection is, so nothing can be
/// wrong about it after a crash.
/// </summary>
/// <remarks>
/// <para>
/// A hint says to look at the row now, and can be lost (ADR-0225). So the caller reads the row by itself as well, and repeats
/// the hint each time it finds it untaken; a node that listens again after a break looks for the untaken rows.
/// </para>
/// <para>
/// The node with the connection has a little less time than the caller, so that it can say how the call ended: only the codec
/// knows whether it was sent. A row that was taken and has no outcome when the caller's time is over means that this node has
/// gone, and then nobody knows.
/// </para>
/// </remarks>
internal sealed class PostgreSqlClientCallRelay(
    ISqlOwnStoreDatabase database,
    INodeHints hints,
    IClientCallReceiver receiver,
    ILogger<PostgreSqlClientCallRelay> logger,
    TimeProvider? timeProvider = null) : BackgroundService, IClientCallRelay, INodeHintListener {
    /// <summary>The channel of the hints.</summary>
    internal const string Channel = "elarion_client_calls";

    /// <summary>
    /// How long a node may take a call after it was made. Nobody has the client when nobody took it by then, and the caller
    /// is to hear that within two seconds.
    /// </summary>
    internal static readonly TimeSpan Window = TimeSpan.FromMilliseconds(1700);

    /// <summary>How long a node waits before it tries a connection again that was not ready.</summary>
    internal static readonly TimeSpan NotReadyDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>How often what a killed node left behind is deleted.</summary>
    internal static readonly TimeSpan CleanUpInterval = TimeSpan.FromMinutes(5);

    private const int MaxTargetLength = 2000;

    private static readonly TimeSpan LeftOverAfter = TimeSpan.FromMinutes(1);

    // When the caller reads the row without having been told to, after it was written; then every second.
    private static readonly TimeSpan[] Reads = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), Window];

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _waiting = new();
    // The calls this node tries again in a moment, so that it leaves them to the others until then.
    private readonly ConcurrentDictionary<Guid, bool> _notReady = new();
    private readonly ConcurrentDictionary<Task, bool> _asking = new();
    private readonly CancellationTokenSource _stopping = new();
    private int _listens;

    /// <summary>How often this node began to listen, for the tests that wait for it.</summary>
    internal int Listens => Volatile.Read(ref _listens);

    /// <inheritdoc />
    public async ValueTask<ClientCallAnswer> RelayAsync(ClientCallRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        // On a host of one node nobody else can have the client.
        if (!hints.ReachesOtherNodes) return new ClientCallAnswer { Outcome = ClientCallOutcome.NotConnected };

        // Text no connection has, which the database or the hint would refuse: an id can come from a request.
        var target = request.Target.ConnectionId ?? request.Target.PrincipalId!;
        if (target.Length > MaxTargetLength || target.Contains('\0', StringComparison.Ordinal))
            return new ClientCallAnswer { Outcome = ClientCallOutcome.NotConnected };

        var id = Guid.CreateVersion7();
        var hint = HintOf(id, request.Target.ConnectionId, request.Target.PrincipalId);
        var answered = new SemaphoreSlim(0);
        _waiting[id] = answered;
        var started = _time.GetTimestamp();
        try {
            // A failure here reaches the caller as any statement's does: nothing was sent.
            await RunAsync(session => session.RunAsync(ClientCallStatements.Insert(id, request.Target.ConnectionId,
                request.Target.PrincipalId, request.Name, request.Arguments, request.Timeout), cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            hints.Send(Channel, hint);
            return await WaitAsync(id, hint, request.Timeout, started, answered, cancellationToken).ConfigureAwait(false);
        }
        finally {
            _waiting.TryRemove(id, out _);
            // Also when the caller has gone: without the row nobody sends the call any more.
            await ForgetAsync(id).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Received(string name) {
        if (!TryRead(name, out var id, out var target)) return;

        if (target is null) {
            if (_waiting.TryGetValue(id, out var answered)) answered.Release();
        }
        else if (!_notReady.ContainsKey(id) && receiver.Holds(target)) {
            Ask(id, TimeSpan.Zero);
        }
    }

    /// <inheritdoc />
    public void Listening() {
        // The first time there is nothing it can have missed, and the table may not be there yet.
        if (Interlocked.Increment(ref _listens) == 1) return;

        Track(async () => {
            var open = await RunAsync(session => session.RunAsync(ClientCallStatements.Open(Window), _stopping.Token),
                _stopping.Token).ConfigureAwait(false);
            foreach (var call in open)
                if (receiver.Holds(TargetOf(call.ConnectionId, call.PrincipalId)))
                    Ask(call.Id, TimeSpan.Zero);
        });
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!hints.ReachesOtherNodes) return;

        await using var listening = hints.Listen(Channel, this);
        using var timer = new PeriodicTimer(CleanUpInterval, _time);
        try {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                await CleanUpAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stops.
        }
        catch (Exception failure) when (stoppingToken.IsCancellationRequested) {
            // The same, whatever the database makes of that. The host would throw it from its stop.
            logger.LogDebug(failure, "Deleting left-over client calls failed while the host stopped.");
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken) {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await _stopping.CancelAsync().ConfigureAwait(false);
        // What was asked still says how it ended, and does not wait for the client any more.
        await Task.WhenAll(_asking.Keys).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Deletes the rows whose caller and whose node have both gone.</summary>
    internal async Task CleanUpAsync(CancellationToken cancellationToken) {
        try {
            await RunAsync(session => session.RunAsync(ClientCallStatements.DeleteLeftOver(LeftOverAfter), cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested) {
            logger.LogWarning(failure, "Deleting left-over client calls failed; it is tried again.");
        }
    }

    // The caller's side.

    private async ValueTask<ClientCallAnswer> WaitAsync(Guid id, string hint, TimeSpan timeout, long started,
        SemaphoreSlim answered, CancellationToken cancellationToken) {
        for (var read = 0;; read++) {
            var next = read < Reads.Length ? Reads[read] : TimeSpan.FromSeconds(read - Reads.Length + 2);
            var wait = (next < timeout ? next : timeout) - _time.GetElapsedTime(started);
            if (wait > TimeSpan.Zero && await SignalledAsync(answered, wait, cancellationToken).ConfigureAwait(false)) read--;

            var elapsed = _time.GetElapsedTime(started);
            var over = elapsed >= timeout;
            SentClientCall? call;
            try {
                call = await RunAsync(session => session.RunAsync(ClientCallStatements.Read(id), cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                if (call is { Outcome: null, Taken: false } && (over || elapsed >= Window)) {
                    if (await RunAsync(session => session.RunAsync(ClientCallStatements.DeleteUntaken(id), cancellationToken),
                            cancellationToken).ConfigureAwait(false) > 0)
                        return new ClientCallAnswer { Outcome = ClientCallOutcome.NotConnected };

                    // Somebody took it in this moment.
                    call = call with { Taken = true };
                }
            }
            catch (Exception failure) when (failure is DbException or TimeoutException && !cancellationToken.IsCancellationRequested) {
                logger.LogWarning(failure, "Reading the client call {CallId} failed.", id);
                if (over) return new ClientCallAnswer { Outcome = ClientCallOutcome.NoAnswer };
                continue;
            }

            switch (call) {
                case { Outcome: { } outcome }:
                    return new ClientCallAnswer { Outcome = (ClientCallOutcome)outcome, Result = call.Result, Error = call.Error };
                case null or { Taken: true } when over || call is null:
                    // The node that took it has gone, or the database lost the row in a crash.
                    return new ClientCallAnswer { Outcome = ClientCallOutcome.NoAnswer };
                case { Taken: false }:
                    hints.Send(Channel, hint);
                    break;
            }
        }
    }

    private async ValueTask<bool> SignalledAsync(SemaphoreSlim answered, TimeSpan wait, CancellationToken cancellationToken) {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signal = answered.WaitAsync(stop.Token);
        try {
            await signal.WaitAsync(wait, _time, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) {
            await stop.CancelAsync().ConfigureAwait(false);
            // A signal that came just now is not lost: the row is read after this anyway.
            await signal.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return false;
        }
    }

    private async ValueTask ForgetAsync(Guid id) {
        // Not the caller's token, which can be the reason for this.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try {
            await RunAsync(session => session.RunAsync(ClientCallStatements.Delete(id), limit.Token), limit.Token)
                .ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is DbException or TimeoutException or OperationCanceledException) {
            logger.LogWarning(failure, "Deleting the client call {CallId} failed; the clean-up does it.", id);
        }
    }

    // The side of the node with the connection.

    private void Ask(Guid id, TimeSpan delay) {
        Track(async () => {
            if (delay > TimeSpan.Zero) {
                await Task.Delay(delay, _time, _stopping.Token).ConfigureAwait(false);
                _notReady.TryRemove(id, out _);
            }

            await AskAsync(id).ConfigureAwait(false);
        });
    }

    private async Task AskAsync(Guid id) {
        var taken = await RunAsync(session => session.RunAsync(ClientCallStatements.Take(id, Window), _stopping.Token),
            _stopping.Token).ConfigureAwait(false);
        if (taken is null) return;

        var left = TimeSpan.FromSeconds(taken.SecondsLeft);
        // The rest is for the way back.
        var time = left - TimeSpan.FromTicks(Math.Min(left.Ticks / 10, TimeSpan.TicksPerMillisecond * 250));
        ClientCallAnswer answer;
        try {
            answer = await receiver.ReceiveAsync(new ClientCallRequest {
                Target = TargetOf(taken.ConnectionId, taken.PrincipalId), Name = taken.Name, Arguments = taken.Arguments,
                Timeout = time
            }, token => ThrowIfGoneAsync(id, token), _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) {
            answer = new ClientCallAnswer { Outcome = ClientCallOutcome.NoAnswer };
        }

        // The connection was not ready: another node may have one that is, and this one may be in a moment.
        if (answer.Outcome == ClientCallOutcome.NotConnected) {
            _notReady[id] = true;
            var givenBack = false;
            try {
                givenBack = await RunAsync(session => session.RunAsync(ClientCallStatements.GiveBack(id, Window - NotReadyDelay)))
                    .ConfigureAwait(false) > 0;
            }
            finally {
                if (!givenBack) _notReady.TryRemove(id, out _);
            }

            if (givenBack) {
                hints.Send(Channel, HintOf(id, taken.ConnectionId, taken.PrincipalId));
                Ask(id, NotReadyDelay);
                return;
            }
        }

        // A NUL is no character of a PostgreSQL text.
        var written = await RunAsync(session => session.RunAsync(ClientCallStatements.Answer(id, (short)answer.Outcome,
            answer.Result, answer.Error?.Replace("\0", string.Empty, StringComparison.Ordinal)))).ConfigureAwait(false);
        if (written > 0) hints.Send(Channel, id.ToString("N"));
    }

    private async ValueTask ThrowIfGoneAsync(Guid id, CancellationToken cancellationToken) {
        if (await RunAsync(session => session.RunAsync(ClientCallStatements.CountWaiting(id), cancellationToken), cancellationToken)
                .ConfigureAwait(false) == 0)
            throw new OperationCanceledException("The caller of the client call has gone.");
    }

    private void Track(Func<Task> work) {
        var task = OwnFlow.Start(() => Task.Run(async () => {
            try {
                await work().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) {
                // The host stops.
            }
            catch (Exception failure) {
                // The caller hears it by its own reads: not taken, or taken and never answered.
                logger.LogWarning(failure, "Bringing a client call of another node to its connection failed.");
            }
        }));
        _asking[task] = true;
        _ = task.ContinueWith(static (done, asking) => ((ConcurrentDictionary<Task, bool>)asking!).TryRemove(done, out _), _asking,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // Each statement commits by itself, on a connection it holds no longer than that.
    private async ValueTask<T> RunAsync<T>(Func<ISqlOwnedSession, Task<T>> run, CancellationToken cancellationToken = default) {
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        return await run(session).ConfigureAwait(false);
    }

    private async ValueTask RunAsync(Func<ISqlOwnedSession, Task> run, CancellationToken cancellationToken) {
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await run(session).ConfigureAwait(false);
    }

    // The hint of a call is "id c target" or "id p target", so that a node without the connection asks no database; the hint
    // of an answer is "id".

    private static string HintOf(Guid id, string? connectionId, string? principalId) {
        return string.Create(CultureInfo.InvariantCulture,
            $"{id:N} {(connectionId is null ? 'p' : 'c')} {connectionId ?? principalId}");
    }

    private static bool TryRead(string hint, out Guid id, out ClientCallTarget? target) {
        const int idLength = 32;
        target = null;
        id = default;
        if (hint.Length < idLength || !Guid.TryParseExact(hint.AsSpan(0, idLength), "N", out id)) return false;
        if (hint.Length == idLength) return true;
        if (hint.Length < idLength + 4) return false;

        var value = hint[(idLength + 3)..];
        target = hint[idLength + 1] == 'c' ? ClientCallTarget.Connection(value) : ClientCallTarget.Principal(value);
        return true;
    }

    private static ClientCallTarget TargetOf(string? connectionId, string? principalId) {
        return connectionId is not null ? ClientCallTarget.Connection(connectionId) : ClientCallTarget.Principal(principalId!);
    }
}
