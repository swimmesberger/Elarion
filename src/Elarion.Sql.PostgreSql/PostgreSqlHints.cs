using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Elarion.Abstractions.Coordination;
using Elarion.Coordination;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// <see cref="INodeHints"/> between the nodes on one PostgreSQL database: <c>pg_notify</c> to send, <c>LISTEN</c> on one
/// connection per node to hear, both on the host's data source (under a store per tenant the catalog's). A host gets it with
/// <see cref="NodeHintsOptions.SeveralNodes"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sending.</b> The first text starts a send on a pooled connection; what comes while it is on its way waits, in its order and
/// without repeats, and goes with the next statement (<c>SELECT pg_notify($1, $2), pg_notify($3, $4)</c>, up to 50 at a time). So
/// a node has at most one send on its way. One that fails is tried again for a minute, in front of what came after it.
/// </para>
/// <para>
/// <b>Hearing.</b> The first <see cref="Listen"/> opens one connection. Its loop does everything that happens on it, one after the
/// other: <c>LISTEN</c> for a channel that is new, a <c>SELECT 1</c> for <see cref="CatchUpAsync"/>, whose answer comes behind every
/// notification sent before it, and the wait for the next notification. Whoever wants something of the loop interrupts the wait.
/// It counts as hearing once a text the node sent itself has arrived, which a pooler in transaction mode never delivers.
/// </para>
/// <para>
/// The work runs on pool threads, without the caller's execution context. Nothing it does throws to a caller.
/// </para>
/// </remarks>
internal sealed class PostgreSqlHints : INodeHints, ISqlTransactionHints, IAsyncDisposable, IDisposable {
    /// <summary>Where a node sends itself a text, to know that it hears.</summary>
    internal const string EchoChannel = "elarion_nodes";

    private const int MaxPerStatement = 50;
    internal const int MaxWaiting = 10_000;
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);

    private const string WhatIsLost =
        "Another node may answer from old cached results until they expire, and does not hear of a changed setting or of the client "
        + "events that were published meanwhile.";

    private readonly NpgsqlDataSource _dataSource;
    private readonly NpgsqlDataSource? _direct;
    private readonly string? _scope;
    private readonly PostgreSqlHintTimings _timings;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, string> _wireNames = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    // Set when the node stops: what waits is sent now or never. Then _stop ends everything.
    private readonly CancellationTokenSource _ending = new();
    private readonly CancellationTokenSource _stop = new();

    private readonly List<Waiting> _waiting = [];
    private readonly Dictionary<NodeHint, Waiting> _waitingByHint = [];
    // The texts whose commit is under way, so that CatchUpAsync can wait for them.
    private readonly ConcurrentDictionary<Task, bool> _underWay = new();
    private Task _sending = Task.CompletedTask;
    private bool _sendRunning;
    private bool _isFullSaid;
    private long _statements;
    private long _sent;

    private readonly List<Subscription> _subscriptions = [];
    private readonly HashSet<string> _listened = new(StringComparer.Ordinal);
    private CancellationTokenSource? _loopStop;
    private CancellationTokenSource _wake = new();
    private Question? _asked;
    private Task _listening = Task.CompletedTask;
    // Which time the node hears, counted from 1, or 0 while it does not: a subscription compares it with what it was told.
    private long _hearing;
    private long _hearings;
    private int _processId;
    private int _establishments;
    private bool _disposed;

    /// <param name="dataSource">The host's data source.</param>
    /// <param name="direct">Where to listen instead, or <see langword="null"/>. Disposed with this object.</param>
    /// <param name="scope">What keeps two applications in one database apart, or <see langword="null"/>.</param>
    /// <param name="timings">The timings.</param>
    /// <param name="logger">The logger.</param>
    public PostgreSqlHints(NpgsqlDataSource dataSource, NpgsqlDataSource? direct, string? scope, PostgreSqlHintTimings timings,
        ILogger<PostgreSqlHints> logger) {
        (_dataSource, _direct, _scope, _timings, _logger) = (dataSource, direct, scope, timings, logger);
        NodeHintTelemetry.Add(this);
    }

    /// <inheritdoc />
    public bool ReachesOtherNodes => true;

    /// <summary>Whether something of this node listens.</summary>
    internal bool ShouldHear {
        get {
            lock (_gate) return _subscriptions.Count > 0;
        }
    }

    /// <summary>Whether the node hears the others now.</summary>
    internal bool IsHearing {
        get {
            lock (_gate) return _hearing != 0;
        }
    }

    /// <summary>How many statements sent hints, for the tests that count them.</summary>
    internal long Statements => Interlocked.Read(ref _statements);

    /// <summary>How many hints were asked to be sent, for the tests that count them.</summary>
    internal long Sent => Interlocked.Read(ref _sent);

    /// <summary>The server process of the listening connection, 0 while there is none: a test cuts it off by it.</summary>
    internal int ListenerProcessId {
        get {
            lock (_gate) return _processId;
        }
    }

    /// <summary>How often the listening connection was established, for the tests that wait for it.</summary>
    internal int Establishments {
        get {
            lock (_gate) return _establishments;
        }
    }

    /// <inheritdoc />
    public void Send(string channel, string text) {
        NodeHint.Check(channel, text);
        Enqueue(channel, text);
    }

    /// <inheritdoc />
    public Task SendAsync(string channel, string text, Task<bool>? commit = null) {
        NodeHint.Check(channel, text);
        if (commit is null) return OutAsync(channel, text);

        var sending = FollowAsync(channel, text, commit);
        _underWay[sending] = true;
        _ = sending.ContinueWith(static (ended, underWay) => ((ConcurrentDictionary<Task, bool>)underWay!).TryRemove(ended, out _),
            _underWay, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return sending;
    }

    /// <inheritdoc />
    public bool IsCarriedBy(DbDataSource dataSource) {
        return ReferenceEquals(dataSource, _dataSource);
    }

    /// <inheritdoc />
    public async ValueTask SendAsync(DbTransaction transaction, IReadOnlyList<NodeHint> hints, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(hints);
        var connection = (NpgsqlConnection)transaction.Connection!;
        // The commit of a transaction with a hint waits its turn behind every other one on the server, and that is a lock wait: a
        // lock timeout of the transaction, meant for its rows, would fail it (FR-033). Nothing but the commit comes after this.
        var isFirst = true;
        foreach (var part in hints.Distinct().Chunk(MaxPerStatement)) {
            await using var command = new NpgsqlCommand { Connection = connection, Transaction = (NpgsqlTransaction)transaction };
            command.CommandText = Notify(command.Parameters, part, isFirst ? "SELECT set_config('lock_timeout', '0', true), " : "SELECT ");
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            isFirst = false;
        }

        Interlocked.Add(ref _sent, hints.Count);
    }

    /// <inheritdoc />
    public IAsyncDisposable Listen(string channel, INodeHintListener listener) {
        NodeHint.CheckChannel(channel);
        ArgumentNullException.ThrowIfNull(listener);
        var subscription = new Subscription(this, channel, WireName(channel), listener);
        CancellationTokenSource? wake = null;
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _subscriptions.Add(subscription);
            if (_loopStop is null) {
                _loopStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var (before, stop) = (_listening, _loopStop.Token);
                _listening = Start(async () => {
                    // After the loop of the listeners before: as it ends it takes back what a loop has noted, and that would be this one's.
                    await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    await ListenLoopAsync(stop).ConfigureAwait(false);
                });
            }
            else if (!_listened.Contains(subscription.WireName)) {
                wake = _wake;
            }
        }

        // Never under the lock: what the wait's end runs may want it.
        wake?.Cancel();
        subscription.Tell();
        return subscription;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CatchUpAsync(CancellationToken cancellationToken = default) {
        // Another command's commit that takes long is no reason not to hear what is out already.
        var isComplete = _underWay.IsEmpty
                         || await EndsAsync(Task.WhenAll(_underWay.Keys), _timings.CallerTimeout, cancellationToken).ConfigureAwait(false);

        Question asked;
        CancellationTokenSource? wake = null;
        lock (_gate) {
            // Nothing listens here, so there is nothing to have missed.
            if (_subscriptions.Count == 0) return isComplete;
            if (_hearing == 0) return false;

            // Never the question that is on its way: it may have passed the commit this caller is about.
            if (_asked is null) {
                _asked = new Question();
                wake = _wake;
            }

            asked = _asked;
        }

        wake?.Cancel();
        // The loop answers in time, and has said that the node does not hear when it answers no. The limit is for a loop that a
        // listener holds up.
        return await EndsAsync(asked.Answer, 2 * _timings.CallerTimeout, cancellationToken).ConfigureAwait(false)
               && await asked.Answer.ConfigureAwait(false) && isComplete;
    }

    private static async Task<bool> EndsAsync(Task task, TimeSpan limit, CancellationToken cancellationToken) {
        try {
            await task.WaitAsync(limit, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) {
            return false;
        }
    }

    /// <summary>Sends what waits for a moment longer, then stops sending and listening and waits for both to end.</summary>
    public async ValueTask DisposeAsync() {
        if (!End(out var sending, out var listening)) return;

        await _ending.CancelAsync().ConfigureAwait(false);
        await sending.WaitAsync(_timings.DrainFor).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _stop.CancelAsync().ConfigureAwait(false);
        // Both loops catch what they throw; the wait is for the connections to close.
        await EndAsync(Task.WhenAll(sending, listening)).ConfigureAwait(false);
        if (_direct is not null) await _direct.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>As <see cref="DisposeAsync"/>, but the connections close as the loops see it.</summary>
    public void Dispose() {
        if (!End(out var sending, out _)) return;

        _ending.Cancel();
        // Not Task.Wait, which would throw what the loop never does; the loop is on the pool and needs nothing of this thread.
        if (!sending.IsCompleted) ((IAsyncResult)sending).AsyncWaitHandle.WaitOne(_timings.DrainFor);
        _stop.Cancel();
        _direct?.Dispose();
    }

    private bool End(out Task sending, out Task listening) {
        lock (_gate) {
            (sending, listening) = (_sending, _listening);
            if (_disposed) return false;

            _disposed = true;
            _subscriptions.Clear();
        }

        NodeHintTelemetry.Remove(this);
        return true;
    }

    // The channel as the database knows it: two applications in schemas of their own do not hear each other (FR-031).
    private string WireName(string channel) {
        if (_scope is null) return channel;

        return _wireNames.GetOrAdd(channel, static (channel, scope) => {
            var name = channel + ":" + scope;
            if (Encoding.UTF8.GetByteCount(name) <= NodeHint.MaxChannelBytes) return name;

            var hash = NodeMark.Hash(name);
            var start = channel;
            while (Encoding.UTF8.GetByteCount(start) + 1 + hash.Length > NodeHint.MaxChannelBytes) start = start[..^1];
            return start + ":" + hash;
        }, _scope);
    }

    // On a pool thread, without the caller's execution context (its activity, its tenant): the loops outlive the call.
    private static Task Start(Func<Task> loop) {
        using (ExecutionContext.SuppressFlow()) return Task.Run(loop);
    }

    // Sending.

    private Waiting Enqueue(string channel, string text) {
        var waiting = Enqueue(channel, text, out var isFull, out var isSaid);
        if (!isFull) return waiting;

        NodeHintTelemetry.Dropped.Add(1);
        if (!isSaid)
            _logger.LogWarning(
                "{Count} hints wait to be sent, and the oldest are dropped for new ones: this node sends more than the database takes, or "
                + "the database is away. " + WhatIsLost, MaxWaiting);
        return waiting;
    }

    private Waiting Enqueue(string channel, string text, out bool isFull, out bool isSaid) {
        (isFull, isSaid) = (false, true);
        lock (_gate) {
            if (_disposed) return Waiting.Nowhere;

            _sent++;
            var hint = new NodeHint(channel, text);
            if (_waitingByHint.TryGetValue(hint, out var same)) {
                same.Since = Stopwatch.GetTimestamp();
                return same;
            }

            // More than that when a statement failed meanwhile and its hints wait again.
            if (_waiting.Count >= MaxWaiting) {
                // The oldest are the first that would be given up anyway. Said once until nothing waits any more.
                (isFull, isSaid, _isFullSaid) = (true, _isFullSaid, true);
                _waitingByHint.Remove(_waiting[0].Hint);
                _waiting[0].Out.TrySetResult(false);
                _waiting.RemoveAt(0);
            }

            var waiting = new Waiting(hint);
            _waiting.Add(waiting);
            _waitingByHint[hint] = waiting;
            if (!_sendRunning) {
                _sendRunning = true;
                _sending = Start(SendLoopAsync);
            }

            return waiting;
        }
    }

    private async Task FollowAsync(string channel, string text, Task<bool> commit) {
        if (await commit.ConfigureAwait(false)) await OutAsync(channel, text).ConfigureAwait(false);
    }

    private async Task OutAsync(string channel, string text) {
        try {
            if (await Enqueue(channel, text).Out.Task.WaitAsync(_timings.CallerTimeout).ConfigureAwait(false)) return;
        }
        catch (TimeoutException) {
            // It is tried again all the same.
        }

        // The other nodes hear it later or not at all. Whoever sent it goes on now, and must find this node as if it had (FR-001).
        TellReceived(WireName(channel), text);
    }

    private async Task SendLoopAsync() {
        var delay = _timings.InitialRetryDelay;
        while (true) {
            Waiting[] batch;
            lock (_gate) {
                if (_waiting.Count == 0 || _stop.IsCancellationRequested) {
                    foreach (var left in _waiting) left.Out.TrySetResult(false);
                    _waiting.Clear();
                    _waitingByHint.Clear();
                    (_sendRunning, _isFullSaid) = (false, false);
                    return;
                }

                batch = [.. _waiting.Take(MaxPerStatement)];
                _waiting.RemoveRange(0, batch.Length);
                // An equal text that comes from now on goes again: what it says may have happened after this one was sent.
                foreach (var waiting in batch) _waitingByHint.Remove(waiting.Hint);
            }

            try {
                await SendAsync(batch).ConfigureAwait(false);
                foreach (var waiting in batch) waiting.Out.TrySetResult(true);
                delay = _timings.InitialRetryDelay;
                continue;
            }
            catch (Exception failure) when (!_stop.IsCancellationRequested) {
                PutBack(batch, failure);
            }
            catch (Exception) {
                // Stopping: what was not sent is dropped.
                foreach (var waiting in batch) waiting.Out.TrySetResult(false);
                continue;
            }

            await PauseAsync(delay).ConfigureAwait(false);
            delay = delay * 2 > _timings.MaxRetryDelay ? _timings.MaxRetryDelay : delay * 2;
        }
    }

    private async Task SendAsync(Waiting[] batch) {
        await using var command = _dataSource.CreateCommand();
        command.CommandText = Notify(command.Parameters, batch.Select(static waiting => waiting.Hint), "SELECT ");
        command.CommandTimeout = (int)Math.Ceiling(_timings.ProbeTimeout.TotalSeconds);
        await command.ExecuteNonQueryAsync(_stop.Token).ConfigureAwait(false);
        Interlocked.Increment(ref _statements);
    }

    // In front again, so that the order stays, except what has been tried for long enough.
    private void PutBack(Waiting[] batch, Exception failure) {
        int dropped;
        lock (_gate) {
            _waiting.InsertRange(0, batch);
            dropped = _waiting.RemoveAll(waiting => {
                if (Stopwatch.GetElapsedTime(waiting.Since) < _timings.RetryFor) return false;

                _waitingByHint.Remove(waiting.Hint);
                waiting.Out.TrySetResult(false);
                return true;
            });
        }

        if (dropped == 0) {
            _logger.LogDebug(failure, "{Count} hint(s) could not be sent; it is tried again.", batch.Length);
            return;
        }

        NodeHintTelemetry.Dropped.Add(dropped);
        _logger.LogWarning(failure, "{Count} hint(s) could not be sent for {Time} and are dropped. " + WhatIsLost, dropped, _timings.RetryFor);
    }

    private async Task PauseAsync(TimeSpan delay) {
        if (!_ending.IsCancellationRequested) {
            await Task.Delay(delay, _ending.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return;
        }

        // The node stops and has little time left: often, but not in a tight loop.
        await Task.Delay(_timings.InitialRetryDelay, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private string Notify(NpgsqlParameterCollection parameters, IEnumerable<NodeHint> hints, string start) {
        var text = new StringBuilder(start);
        foreach (var hint in hints) {
            if (parameters.Count > 0) text.Append(", ");
            text.Append(CultureInfo.InvariantCulture, $"pg_notify(${parameters.Count + 1}, ${parameters.Count + 2})");
            parameters.Add(new NpgsqlParameter<string> { TypedValue = WireName(hint.Channel) });
            parameters.Add(new NpgsqlParameter<string> { TypedValue = hint.Text });
        }

        return text.ToString();
    }

    // Hearing.

    private async Task ListenLoopAsync(CancellationToken stop) {
        var delay = _timings.InitialReconnectDelay;
        var isSaid = false;
        while (!stop.IsCancellationRequested) {
            var before = Establishments;
            try {
                await ListenAsync(isSaid, stop).ConfigureAwait(false);
            }
            catch (Exception) when (stop.IsCancellationRequested) {
                return;
            }
            catch (Exception failure) {
                // A connection that heard ends the run of failed attempts: the next one comes soon, and is said again.
                if (Establishments != before) (delay, isSaid) = (_timings.InitialReconnectDelay, false);
                _logger.Log(isSaid ? LogLevel.Debug : LogLevel.Warning, failure,
                    "This node does not hear the others: the connection that listens for hints failed. It connects again in {Delay}, and "
                    + "until then it runs the handler of every cached query, and work of other nodes waits for the next poll.", delay);
                isSaid = true;
            }

            await Task.Delay(delay, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            delay = delay * 2 > _timings.MaxReconnectDelay ? _timings.MaxReconnectDelay : delay * 2;
        }
    }

    // Connects and hears until the connection breaks or the token is cancelled; never returns otherwise.
    private async Task ListenAsync(bool wasInterrupted, CancellationToken stop) {
        var echo = Guid.CreateVersion7().ToString("N");
        var isHeard = false;
        Question? asked = null;
        await using var connection = await (_direct ?? _dataSource).OpenConnectionAsync(stop).ConfigureAwait(false);
        connection.Notification += OnNotification;
        try {
            await AddChannelsAsync([WireName(EchoChannel), .. NewChannels()], Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            await HearItselfAsync().ConfigureAwait(false);
            lock (_gate) {
                _processId = connection.ProcessID;
                _establishments++;
            }

            Hearing(true);
            if (wasInterrupted) _logger.LogInformation("This node hears the others again.");
            while (true) {
                CancellationTokenSource wake;
                lock (_gate) {
                    (asked, _asked) = (_asked, null);
                    if (_wake.IsCancellationRequested) _wake = new CancellationTokenSource();
                    wake = _wake;
                }

                if (NewChannels() is { Length: > 0 } added) {
                    await AddChannelsAsync(added, Patience()).ConfigureAwait(false);
                    TellAll();
                }

                if (asked is not null) {
                    await AskAsync("SELECT 1", Patience()).ConfigureAwait(false);
                    asked.End(true);
                    continue;
                }

                using var either = CancellationTokenSource.CreateLinkedTokenSource(wake.Token, stop);
                try {
                    if (!await InterruptibleAsync(token => connection.WaitAsync(_timings.QuietInterval, token), either.Token)
                            .ConfigureAwait(false))
                        await AskAsync("SELECT 1", _timings.CallerTimeout).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested && wake.IsCancellationRequested) {
                    // Somebody wants something: the connection is as it was, and nothing is lost.
                }
            }
        }
        finally {
            connection.Notification -= OnNotification;
            lock (_gate) {
                _listened.Clear();
                _processId = 0;
            }

            Hearing(false);
            asked?.End(false);
        }

        // What is left of the time in which those who asked get an answer: they may have waited for the statement before.
        TimeSpan Patience() {
            if (asked is null) return _timings.CallerTimeout;

            var left = _timings.CallerTimeout - Stopwatch.GetElapsedTime(asked.Since);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        string[] NewChannels() {
            lock (_gate)
                return [.. _subscriptions.Select(static s => s.WireName).Where(name => !_listened.Contains(name)).Distinct(StringComparer.Ordinal)];
        }

        async Task AddChannelsAsync(string[] names, TimeSpan patience) {
            await AskAsync(string.Join("; ", names.Select(static name =>
                "LISTEN \"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")), patience).ConfigureAwait(false);
            lock (_gate) _listened.UnionWith(names);
        }

        // Over another connection, as every other hint comes.
        async Task HearItselfAsync() {
            await SendAsync([new Waiting(new NodeHint(EchoChannel, echo))]).ConfigureAwait(false);
            Interlocked.Decrement(ref _statements);
            var started = Stopwatch.GetTimestamp();
            while (!isHeard) {
                var left = _timings.EchoTimeout - Stopwatch.GetElapsedTime(started);
                if (left <= TimeSpan.Zero
                    || !await InterruptibleAsync(token => connection.WaitAsync(left, token), stop).ConfigureAwait(false) && !isHeard)
                    throw new InvalidOperationException(
                        "Nothing arrives that this node sends itself. A connection pooler in transaction mode keeps it back: name the "
                        + $"database directly in '{NodeHintsOptions.ConnectionStringKey}'.");
            }
        }

        // Every statement on this connection: one that is dead without an error shows here, whatever it was asked.
        async Task AskAsync(string sql, TimeSpan patience) {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = (int)Math.Ceiling(_timings.ProbeTimeout.TotalSeconds);
            var answer = command.ExecuteNonQueryAsync(stop);
            try {
                await answer.WaitAsync(patience, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!answer.IsCompleted) {
                // Nobody knows what it has missed until the answer is there, or the command's own timeout ends the connection.
                Hearing(false);
                asked?.End(false);
                await answer.ConfigureAwait(false);
                Hearing(true);
            }
        }

        void OnNotification(object sender, NpgsqlNotificationEventArgs args) {
            if (string.Equals(args.Payload, echo, StringComparison.Ordinal)) {
                isHeard = true;
                return;
            }

            TellReceived(args.Channel, args.Payload);
        }
    }

    /// <summary>Begins a wait of Npgsql that <paramref name="interrupt"/> ends, whenever it comes.</summary>
    /// <remarks>
    /// A wait of Npgsql (10.0.3) looks at its token and then sets its timeout, and it forgets a cancellation that comes in between:
    /// it goes on to its end, and no other cancellation reaches it. So the wait has a token of its own, which is cancelled only after
    /// the wait has returned its task, because by then it reads.
    /// </remarks>
    internal static async Task<bool> InterruptibleAsync(Func<CancellationToken, Task<bool>> wait, CancellationToken interrupt) {
        using var ends = new CancellationTokenSource();
        var waiting = wait(ends.Token);
        // At once, when the interruption came meanwhile.
        using var _ = interrupt.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), ends);
        // Its end would otherwise run what follows inside the Cancel of whoever interrupted it.
        return await waiting.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }

    private void TellReceived(string wireName, string text) {
        Subscription[] told;
        lock (_gate) told = [.. _subscriptions.Where(s => string.Equals(s.WireName, wireName, StringComparison.Ordinal))];
        foreach (var subscription in told) subscription.TellReceived(text);
    }

    private void Hearing(bool hears) {
        Question? asked = null;
        lock (_gate) {
            _hearing = hears ? ++_hearings : 0;
            if (!hears) (asked, _asked) = (_asked, null);
        }

        TellAll();
        // After the listeners: whoever goes on with this answer finds a cache that knows it as well.
        asked?.End(false);
    }

    private void TellAll() {
        Subscription[] all;
        lock (_gate) all = [.. _subscriptions];
        foreach (var subscription in all) subscription.Tell();
    }

    private async ValueTask UnsubscribeAsync(Subscription subscription) {
        CancellationTokenSource? stop;
        Question? asked;
        Task listening;
        lock (_gate) {
            if (!_subscriptions.Remove(subscription) || _subscriptions.Count > 0) return;

            // The last listener: the loop ends and closes its connection; the next listener starts a new one, and must not be told
            // meanwhile that it hears, because of what this loop heard.
            (stop, _loopStop) = (_loopStop, null);
            (asked, _asked) = (_asked, null);
            _listened.Clear();
            _hearing = 0;
            listening = _listening;
        }

        // Nothing listens any more, so there is nothing to have missed.
        asked?.End(true);
        if (stop is null) return;

        await stop.CancelAsync().ConfigureAwait(false);
        await EndAsync(listening).ConfigureAwait(false);
        // Disposed after the cancel: a loop that still runs past the wait sees its token cancelled all the same.
        stop.Dispose();
    }

    // Waits for a loop that was told to stop, as long as a statement may take to give up: a stop never waits for ever on
    // a database that does not answer.
    private async Task EndAsync(Task loop) {
        try {
            await loop.WaitAsync(StopWait).ConfigureAwait(false);
        }
        catch (TimeoutException) {
            _logger.LogDebug("The hints' connection did not close within {Wait}; it closes when the database answers.",
                StopWait);
        }
    }

    private sealed class Waiting(NodeHint hint) {
        /// <summary>Stands for a text that came after the node had stopped.</summary>
        public static readonly Waiting Nowhere = Ended();

        public NodeHint Hint { get; } = hint;

        public long Since { get; set; } = Stopwatch.GetTimestamp();

        /// <summary>Ends when the text was sent, with <see langword="false"/> when it was given up.</summary>
        public TaskCompletionSource<bool> Out { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static Waiting Ended() {
            var waiting = new Waiting(default);
            waiting.Out.SetResult(false);
            return waiting;
        }
    }

    /// <summary>Whether the node has heard everything so far, for all who asked since the question before was sent.</summary>
    private sealed class Question {
        private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Since { get; } = Stopwatch.GetTimestamp();

        public Task<bool> Answer => _answer.Task;

        public void End(bool hasHeard) {
            _answer.TrySetResult(hasHeard);
        }
    }

    private sealed class Subscription(PostgreSqlHints owner, string channel, string wireName, INodeHintListener listener)
        : IAsyncDisposable {
        private readonly Lock _telling = new();
        private long _told;
        private int _disposed;

        /// <summary>The channel as the database knows it.</summary>
        public string WireName { get; } = wireName;

        public void TellReceived(string text) {
            if (Volatile.Read(ref _disposed) != 0) return;

            try {
                listener.Received(text);
            }
            catch (Exception failure) {
                owner._logger.LogError(failure, "A listener failed on the hint '{Text}' of channel '{Channel}'.", text, channel);
            }
        }

        // Tells the listener whether it hears, when that is not what it was told last. The loop and the caller of Listen both come
        // here, so what counts is read under the lock: otherwise the older of two answers could be the last one told.
        public void Tell() {
            lock (_telling) {
                if (Volatile.Read(ref _disposed) != 0) return;

                long hearing;
                lock (owner._gate) hearing = owner._listened.Contains(WireName) ? owner._hearing : 0;
                if (hearing == _told) return;

                var before = _told;
                _told = hearing;
                try {
                    if (before != 0) listener.Interrupted();
                    if (hearing != 0) listener.Listening();
                }
                catch (Exception failure) {
                    owner._logger.LogError(failure, "A listener of channel '{Channel}' failed when the node began or ceased to hear.",
                        channel);
                }
            }
        }

        public ValueTask DisposeAsync() {
            return Interlocked.Exchange(ref _disposed, 1) == 0 ? owner.UnsubscribeAsync(this) : ValueTask.CompletedTask;
        }
    }
}
