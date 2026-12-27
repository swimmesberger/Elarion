using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>The timings of <see cref="PostgreSqlHints"/>: fixed for applications, shortened by tests.</summary>
internal sealed record PostgreSqlHintTimings {
    /// <summary>
    /// How long the listening connection waits for a hint before it checks itself with a <c>SELECT 1</c>: a half-open
    /// connection (a NAT that forgot it, a failover without a reset) neither delivers nor fails, and the check makes it fail.
    /// </summary>
    public TimeSpan ProbeInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The wait before the first reconnect after the listening connection broke.</summary>
    public TimeSpan InitialReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between reconnects; the wait doubles up to it.</summary>
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The defaults.</summary>
    public static readonly PostgreSqlHintTimings Default = new();
}

/// <summary>
/// <see cref="ISqlHints"/> on PostgreSQL: <c>pg_notify</c> to send, <c>LISTEN</c> on one connection per node to receive,
/// both on the host's data source (under a store per tenant the catalog's).
/// </summary>
/// <remarks>
/// <para>
/// <b>Sending.</b> The first <see cref="Send"/> starts a send on a pooled connection of its own; names sent while it is on
/// its way wait in a set, without repeats, and go together in the next statement (<c>SELECT pg_notify($1, $2),
/// pg_notify($3, $4)</c>, up to 50 at a time). So a node has at most one send on its way and holds at most one pooled
/// connection for it, for the length of one statement. A failure is logged at the debug level and costs nothing else.
/// </para>
/// <para>
/// <b>Listening.</b> The first <see cref="Listen"/> opens one connection and runs <c>LISTEN</c> for every channel of every
/// listener; a new channel makes it connect again with the larger set. The connection is checked with a <c>SELECT 1</c>
/// when it was quiet for <see cref="PostgreSqlHintTimings.ProbeInterval"/>; when it breaks it reconnects with a doubling
/// delay and tells every listener <see cref="ISqlHintListener.Listening"/> again, since the hints sent meanwhile are gone.
/// The connection closes when the last listener is disposed, and with this object.
/// </para>
/// <para>
/// The work runs on pool threads, without the caller's execution context. Nothing it does throws to a caller.
/// </para>
/// </remarks>
internal sealed class PostgreSqlHints : ISqlHints, IAsyncDisposable, IDisposable {
    private const int MaxChannelBytes = 63;
    private const int MaxNameBytes = 7999;
    private const int MaxPerStatement = 50;
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);

    private readonly Lazy<NpgsqlDataSource> _dataSource;
    private readonly PostgreSqlHintTimings _timings;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();

    private readonly HashSet<(string Channel, string Name)> _pending = [];
    private Task _sending = Task.CompletedTask;
    private bool _sendRunning;
    private long _statements;
    private long _sent;

    private readonly List<Subscription> _subscriptions = [];
    private HashSet<string> _listened = new(StringComparer.Ordinal);
    private CancellationTokenSource? _changed;
    private CancellationTokenSource? _loopStop;
    private Task _listening = Task.CompletedTask;
    private int _processId;
    private int _establishments;
    private bool _disposed;

    /// <param name="dataSource">
    /// The host's data source, resolved on first use: a host built without a connection string (the schema export) never
    /// reaches it.
    /// </param>
    /// <param name="timings">The timings.</param>
    /// <param name="logger">The logger.</param>
    public PostgreSqlHints(Func<NpgsqlDataSource> dataSource, PostgreSqlHintTimings timings, ILogger<PostgreSqlHints> logger) {
        _dataSource = new Lazy<NpgsqlDataSource>(dataSource);
        _timings = timings;
        _logger = logger;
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
    public void Send(string channel, string name) {
        ValidateChannel(channel);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
            throw new ArgumentException($"A hint's name is at most {MaxNameBytes} bytes.", nameof(name));

        lock (_gate) {
            if (_disposed) return;

            _pending.Add((channel, name));
            _sent++;
            if (_sendRunning) return;

            _sendRunning = true;
            _sending = Start(SendLoopAsync);
        }
    }

    /// <inheritdoc />
    public IAsyncDisposable Listen(string channel, ISqlHintListener listener) {
        ValidateChannel(channel);
        ArgumentNullException.ThrowIfNull(listener);
        var subscription = new Subscription(this, channel, listener);
        bool listensAlready;
        CancellationTokenSource? changed = null;
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _subscriptions.Add(subscription);
            listensAlready = _listened.Contains(channel);
            if (_loopStop is null) {
                var loopStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                _loopStop = loopStop;
                _listening = Start(() => ListenLoopAsync(loopStop.Token));
            }
            else if (!listensAlready) {
                changed = _changed;
            }
        }

        // A new channel: the loop connects again and listens on every channel, then tells every listener.
        changed?.Cancel();
        if (listensAlready) subscription.TellListening(_logger);
        return subscription;
    }

    /// <summary>Stops sending and listening and waits for both to end.</summary>
    public async ValueTask DisposeAsync() {
        Task sending, listening;
        lock (_gate) {
            if (_disposed) return;

            _disposed = true;
            sending = _sending;
            listening = _listening;
            _subscriptions.Clear();
            _pending.Clear();
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        // Both loops catch what they throw; the wait is for the connections to close.
        await EndAsync(Task.WhenAll(sending, listening)).ConfigureAwait(false);
    }

    /// <summary>Stops sending and listening; the connections close as the loops see it.</summary>
    public void Dispose() {
        lock (_gate) {
            if (_disposed) return;

            _disposed = true;
            _subscriptions.Clear();
            _pending.Clear();
        }

        _stop.Cancel();
    }

    private static void ValidateChannel(string channel) {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        if (Encoding.UTF8.GetByteCount(channel) > MaxChannelBytes)
            throw new ArgumentException($"A hint's channel is at most {MaxChannelBytes} bytes.", nameof(channel));
    }

    // On a pool thread, without the caller's execution context (its activity, its tenant): the loops outlive the call.
    private static Task Start(Func<Task> loop) {
        using (ExecutionContext.SuppressFlow()) return Task.Run(loop);
    }

    private async Task SendLoopAsync() {
        while (true) {
            (string Channel, string Name)[] batch;
            lock (_gate) {
                if (_pending.Count == 0 || _stop.IsCancellationRequested) {
                    _pending.Clear();
                    _sendRunning = false;
                    return;
                }

                batch = [.. _pending];
                _pending.Clear();
            }

            try {
                for (var start = 0; start < batch.Length; start += MaxPerStatement)
                    await SendAsync(batch.AsMemory(start, Math.Min(MaxPerStatement, batch.Length - start)), _stop.Token)
                        .ConfigureAwait(false);
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested) {
                // A hint is a hint: the listeners find the work at their next poll.
                _logger.LogDebug(ex, "{Count} hint(s) could not be sent; the nodes find the work at their next poll.",
                    batch.Length);
            }
            catch (Exception) {
                // Stopping: what was not sent is dropped.
            }
        }
    }

    private async Task SendAsync(ReadOnlyMemory<(string Channel, string Name)> batch, CancellationToken ct) {
        var text = new StringBuilder("SELECT ");
        for (var index = 0; index < batch.Length; index++) {
            if (index > 0) text.Append(", ");
            text.Append("pg_notify($").Append(2 * index + 1).Append(", $").Append(2 * index + 2).Append(')');
        }

        await using var command = _dataSource.Value.CreateCommand(text.ToString());
        foreach (var (channel, name) in batch.Span) {
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = channel });
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = name });
        }

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _statements);
    }

    private async Task ListenLoopAsync(CancellationToken loopToken) {
        var delay = _timings.InitialReconnectDelay;
        while (!loopToken.IsCancellationRequested) {
            var changed = new CancellationTokenSource();
            string[] channels;
            int establishments;
            lock (_gate) {
                establishments = _establishments;
                _changed = changed;
                _listened = new HashSet<string>(StringComparer.Ordinal);
                channels = [.. _subscriptions.Select(static s => s.Channel).Distinct(StringComparer.Ordinal)];
            }

            try {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(loopToken, changed.Token);
                await ListenAsync(channels, both.Token).ConfigureAwait(false);
            }
            catch (Exception) when (loopToken.IsCancellationRequested) {
                return;
            }
            catch (Exception) when (changed.IsCancellationRequested) {
                // A listener with a new channel came: listen again at once, on every channel.
                continue;
            }
            catch (Exception ex) {
                // A connection that listened ends the run of failed attempts: the delay starts again from the beginning.
                lock (_gate)
                    if (_establishments != establishments)
                        delay = _timings.InitialReconnectDelay;

                _logger.LogWarning(ex,
                    "The connection that listens for hints failed; it connects again in {Delay}. Hints sent meanwhile are "
                    + "lost, and the nodes find the work they named at their next poll.", delay);
            }

            try {
                await Task.Delay(delay, loopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                return;
            }

            var doubled = delay * 2;
            delay = doubled > _timings.MaxReconnectDelay ? _timings.MaxReconnectDelay : doubled;
        }
    }

    // Connects, listens on the channels, tells the listeners, and waits for hints until the connection breaks or the token
    // is cancelled; never returns otherwise.
    private async Task ListenAsync(string[] channels, CancellationToken ct) {
        await using var connection = await _dataSource.Value.OpenConnectionAsync(ct).ConfigureAwait(false);
        connection.Notification += OnNotification;
        try {
            foreach (var channel in channels) {
                await using var listen = connection.CreateCommand();
                listen.CommandText = "LISTEN \"" + channel.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
                await listen.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            List<Subscription> told;
            lock (_gate) {
                _listened = new HashSet<string>(channels, StringComparer.Ordinal);
                told = [.. _subscriptions.Where(s => _listened.Contains(s.Channel))];
                _processId = connection.ProcessID;
                _establishments++;
            }

            foreach (var subscription in told) subscription.TellListening(_logger);

            while (true) {
                if (await connection.WaitAsync(_timings.ProbeInterval, ct).ConfigureAwait(false)) continue;

                // Quiet for a whole interval: a half-open connection neither delivers nor fails, so ask it something.
                await using var probe = connection.CreateCommand();
                probe.CommandText = "SELECT 1";
                await probe.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }
        }
        finally {
            connection.Notification -= OnNotification;
            lock (_gate) {
                _listened = new HashSet<string>(StringComparer.Ordinal);
                _processId = 0;
            }
        }
    }

    private void OnNotification(object sender, NpgsqlNotificationEventArgs args) {
        List<Subscription> told;
        lock (_gate) told = [.. _subscriptions.Where(s => string.Equals(s.Channel, args.Channel, StringComparison.Ordinal))];

        foreach (var subscription in told) subscription.TellReceived(args.Payload, _logger);
    }

    private async ValueTask UnsubscribeAsync(Subscription subscription) {
        CancellationTokenSource? stop = null;
        Task listening = Task.CompletedTask;
        lock (_gate) {
            if (!_subscriptions.Remove(subscription) || _subscriptions.Count > 0) return;

            // The last listener: the loop ends and closes its connection; the next listener starts a new one.
            stop = _loopStop;
            _loopStop = null;
            listening = _listening;
        }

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

    private sealed class Subscription(PostgreSqlHints owner, string channel, ISqlHintListener listener) : IAsyncDisposable {
        private int _disposed;

        public string Channel { get; } = channel;

        public void TellReceived(string name, ILogger logger) {
            if (Volatile.Read(ref _disposed) != 0) return;

            try {
                listener.Received(name);
            }
            catch (Exception ex) {
                logger.LogError(ex, "A listener failed on the hint '{Name}' of channel '{Channel}'.", name, Channel);
            }
        }

        public void TellListening(ILogger logger) {
            if (Volatile.Read(ref _disposed) != 0) return;

            try {
                listener.Listening();
            }
            catch (Exception ex) {
                logger.LogError(ex, "A listener of channel '{Channel}' failed when the node began to listen.", Channel);
            }
        }

        public ValueTask DisposeAsync() {
            return Interlocked.Exchange(ref _disposed, 1) == 0 ? owner.UnsubscribeAsync(this) : ValueTask.CompletedTask;
        }
    }
}
