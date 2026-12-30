using System.Diagnostics;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Stores;
using Elarion.Sql;
using Elarion.Threading;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Journals;

/// <summary>
/// The journals this node reads as streams. The streams of one journal share a feed, which looks for new entries while there
/// is one, so a hundred browsers cost the database what one does.
/// </summary>
internal sealed class JournalFeeds : IAsyncDisposable {
    private readonly IServiceScopeFactory _scopes;
    private readonly IStoreLoop? _storeLoop;
    private readonly IOptionsMonitor<JournalsOptions> _options;
    private readonly JournalWakeUp _wakeUp;
    private readonly JournalDatabase _database;
    private readonly ILogger<JournalFeeds> _logger;
    private readonly IConcurrencyFailureClassifier[] _classifiers;
    private readonly INodeHints _hints;
    private readonly CancellationTokenRegistration _onStopping;
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Store, string Journal), JournalFeed> _feeds = [];
    private readonly List<Task> _ending = [];
    private IAsyncDisposable? _listening;

    public JournalFeeds(IServiceScopeFactory scopes, IOptionsMonitor<JournalsOptions> options, JournalWakeUp wakeUp, JournalDatabase database,
        ILogger<JournalFeeds> logger, IEnumerable<IConcurrencyFailureClassifier> classifiers, INodeHints hints,
        IStoreLoop? storeLoop = null, IHostApplicationLifetime? lifetime = null) {
        _storeLoop = storeLoop;
        _scopes = scopes;
        _options = options;
        _wakeUp = wakeUp;
        _database = database;
        _logger = logger;
        _classifiers = [.. classifiers];
        _hints = hints;
        // Before the web server waits for its open responses, which would never end by themselves.
        Stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        _onStopping = Stopping.Register(static feeds => ((JournalFeeds)feeds!).WakeReaders(), this);
        _wakeUp.Feeds = this;
    }

    /// <summary>Set when the streams of this node end.</summary>
    public CancellationToken Stopping { get; }

    /// <summary>
    /// How often a stream says where it is while entries pass that are not for it: far below the day that is the shortest an
    /// entry is kept. A test sets it.
    /// </summary>
    internal TimeSpan MarkInterval { get; set; } = TimeSpan.FromMinutes(1);

    public JournalsOptions Options => _options.CurrentValue;

    public int Resets => _database.Resets;

    /// <summary>Whether the host is set up for several nodes, whatever this node tells them.</summary>
    public bool HasSeveralNodes => _hints.ReachesOtherNodes;

    private bool ReachesOthers => HasSeveralNodes && Options.WakeOtherNodes;

    /// <summary>How many feeds run, for the tests.</summary>
    internal int Count {
        get {
            lock (_lock) return _feeds.Count;
        }
    }

    /// <summary>The feed of a journal, until the caller leaves it (<see cref="LeaveAsync"/>).</summary>
    /// <param name="store">The store as the worker keys it.</param>
    /// <param name="journal">The journal.</param>
    public JournalFeed Enter(string store, string journal) {
        lock (_lock) {
            // The only node hears on it too that another one was at work without its knowing (ADR-0300, point 12).
            _listening ??= ReachesOthers || !HasSeveralNodes ? _hints.Listen(JournalHints.Channel, new Listener(this)) : null;
            if (!_feeds.TryGetValue((store, journal), out var feed)) {
                _feeds[(store, journal)] = feed = new JournalFeed(this, store, journal);
                // The first reader's request does not travel into what serves the others.
                feed.Run = OwnFlow.Start(feed, static feed => Task.Run(feed.RunAsync));
            }

            feed.Readers++;
            return feed;
        }
    }

    public async ValueTask LeaveAsync(JournalFeed feed) {
        IAsyncDisposable? unheard = null;
        lock (_lock) {
            if (--feed.Readers > 0) return;

            _feeds.Remove((feed.Store, feed.Journal));
            feed.Stop();
            _ending.RemoveAll(static run => run.IsCompleted);
            _ending.Add(feed.Run);
            if (_feeds.Count == 0) (unheard, _listening) = (_listening, null);
        }

        if (unheard is not null) await unheard.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Something was appended to a journal of the store.</summary>
    public void Signal(string store) {
        lock (_lock)
            foreach (var feed in _feeds.Values)
                if (feed.Store == store) feed.Signal();
    }

    /// <summary>Lets the nodes that append know that someone here waits for it.</summary>
    public void TellWatched(string store) {
        if (ReachesOthers) _hints.Send(JournalHints.Channel, store + JournalHints.Watched);
    }

    /// <summary>
    /// That a worker of another process is registered in the store, one that died included, which only a host that is not set up for
    /// several nodes asks.
    /// </summary>
    public SqlStatement HasOthers(string store, JournalTables tables) {
        if (HasSeveralNodes) return SqlStatement.Verbatim("1 = 1");

        return _wakeUp.Worker?.WorkerId(store) is { } own
            ? new SqlStatement($"EXISTS (SELECT 1 FROM {tables.W} w WHERE w.id <> {own})")
            : new SqlStatement($"EXISTS (SELECT 1 FROM {tables.W} w)");
    }

    /// <summary>The scope of a statement on a feed's store.</summary>
    /// <param name="store">The store as the worker keys it.</param>
    public AsyncServiceScope CreateScope(string store) {
        return (store.Length == 0 || _storeLoop is null ? _scopes : _storeLoop.Store(store)).CreateAsyncScope();
    }

    /// <summary>Whether the store is on PostgreSQL, where only this host's processes write.</summary>
    public async ValueTask<bool> IsPostgreSqlAsync(ISqlSession session, CancellationToken ct) {
        return (await _database.DialectAsync(session, ct).ConfigureAwait(false)).IsPostgreSql;
    }

    public void Failed(Exception exception, string journal) {
        if (StoreDialect.IsBusy(exception, _classifiers)) _logger.LogDebug(exception, "The stream of the journal '{Journal}' waited for a busy database.", journal);
        else _logger.LogError(exception, "The journal '{Journal}' could not be read for its streams; the next poll tries again.", journal);
    }

    private void SignalAll() {
        lock (_lock)
            foreach (var feed in _feeds.Values) feed.Signal();
    }

    private void WakeReaders() {
        lock (_lock)
            foreach (var feed in _feeds.Values) feed.WakeReaders();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() {
        if (ReferenceEquals(_wakeUp.Feeds, this)) _wakeUp.Feeds = null;
        await _onStopping.DisposeAsync().ConfigureAwait(false);
        Task[] runs;
        IAsyncDisposable? listening;
        lock (_lock) {
            foreach (var feed in _feeds.Values) feed.Stop();
            runs = [.. _feeds.Values.Select(static feed => feed.Run), .. _ending];
            _feeds.Clear();
            (listening, _listening) = (_listening, null);
        }

        await Task.WhenAll(runs).ConfigureAwait(false);
        if (listening is not null) await listening.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Listener(JournalFeeds feeds) : INodeHintListener {
        public void Received(string name) {
            if (name.EndsWith(JournalHints.Appended, StringComparison.Ordinal)) feeds.Signal(name[..^1]);
        }

        // Also after a broken connection: the hints sent meanwhile are gone.
        public void Listening() {
            feeds.SignalAll();
        }
    }
}

/// <summary>Looks for the new entries of one journal and keeps the last ones for the streams that read them.</summary>
internal sealed class JournalFeed(JournalFeeds feeds, string store, string journal) {
    /// <summary>The entries kept in memory. A stream that is further behind reads its own pages.</summary>
    public const int Window = 1000;

    // Well within the time an appending node remembers it (JournalWakeUp.WatchedFor).
    private static readonly TimeSpan TellInterval = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _ended = new();
    private readonly StoreSignal _signal = new();
    private readonly NextLook _nextLook = new(TimeProvider.System, () => feeds.Options.LongestRest);
    // Whether only this process appends to the store as far as it knows, which tells the feed then (ADR-0322).
    private bool _rests;
    private volatile JournalTail _tail = new(0, 0, [], 0);
    private int _resets = feeds.Resets;

    public string Store => store;
    public string Journal => journal;

    /// <summary>How many streams read it; the lock of the feeds guards it.</summary>
    public int Readers { get; set; }

    public Task Run { get; set; } = Task.CompletedTask;

    /// <summary>The end of the journal as this node knows it. The first one is empty and at 0, so nobody takes it for an end.</summary>
    public JournalTail Tail => _tail;

    public void Signal() {
        _signal.SignalAll();
    }

    public void WakeReaders() {
        _tail.WakeReaders();
    }

    public void Stop() {
        _ended.Cancel();
    }

    public async Task RunAsync() {
        var told = 0L;
        var isSignalled = true;
        while (!_ended.IsCancellationRequested)
            try {
                if (told == 0 || Stopwatch.GetElapsedTime(told) > TellInterval) {
                    told = Stopwatch.GetTimestamp();
                    feeds.TellWatched(store);
                }

                if (isSignalled || !_rests || _resets != feeds.Resets || _nextLook.IsTime) {
                    _nextLook.Begin();
                    await LookAsync(_ended.Token).ConfigureAwait(false);
                }

                isSignalled = (await _signal.WaitAsync(feeds.Options.PollingInterval, _ended.Token).ConfigureAwait(false)).IsTold;
            }
            catch (OperationCanceledException) when (_ended.IsCancellationRequested) {
                return;
            }
            catch (Exception ex) {
                feeds.Failed(ex, journal);
                isSignalled = true;
                await Task.WhenAny(Task.Delay(feeds.Options.PollingInterval, _ended.Token)).ConfigureAwait(false);
            }
    }

    private async Task LookAsync(CancellationToken ct) {
        await using var scope = feeds.CreateScope(store);
        await using var call = JournalStoreCall.Open(scope.ServiceProvider);
        var journals = scope.ServiceProvider.GetRequiredService<SqlJournalStore>();
        var resets = feeds.Resets;
        await journals.PrepareAsync(call, ct).ConfigureAwait(false);
        var tables = call.Tables;
        _rests = false;
        var look = await call.Session.QueryFirstOrDefaultAsync<EndRow>(
                $"""
                 SELECT j.last_number, j.part,
                        (SELECT i.seq FROM {tables.I} i WHERE i.journal = j.name ORDER BY i.seq LIMIT 1) IS NOT NULL AS waits,
                        {feeds.HasOthers(store, tables)} AS others
                 FROM {tables.J} j WHERE j.name = {journal}
                 """, ct)
            .ConfigureAwait(false);
        if (look is null) return;

        _rests = !look.Others && await feeds.IsPostgreSqlAsync(call.Session, ct).ConfigureAwait(false);
        var (last, part) = (look.LastNumber, look.Part);
        if (look.Waits) {
            // The worker does it too, on every node that has one; whoever comes second finds nothing left to number.
            var steps = await journals.StepsAsync(call, ct).ConfigureAwait(false);
            await using var unit = await call.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
            (last, part, var more) = await steps.StepAsync(call.Session, journal, ct).ConfigureAwait(false);
            await unit.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            if (more) Signal();
        }

        var tail = _tail;
        if (_resets != resets || last < tail.To) {
            // The numbers begin again, so no position a stream has means anything.
            _resets = resets;
            Publish(new JournalTail(last, last, [], tail.Epoch + 1));
            return;
        }

        if (last == tail.To) return;

        List<EntryRow> added = [];
        var from = Math.Max(tail.To, last - Window);
        if (tail.To > 0 && part is { } open)
            added = await call.Session.QueryAsync<EntryRow>(
                    $"SELECT * FROM {tables.E} WHERE part = {open} AND number > {from} AND number <= {last} ORDER BY number", ct)
                .ConfigureAwait(false);
        // At the start, and after a change of the part, the streams read the entries up to here themselves.
        if (added.Count != last - from) Publish(new JournalTail(last, last, [], tail.Epoch));
        else {
            EntryRow[] entries = [.. tail.Entries.SkipWhile(entry => entry.Number <= last - Window || from > tail.To), .. added];
            Publish(new JournalTail(last - entries.Length, last, entries, tail.Epoch));
        }
    }

    private void Publish(JournalTail tail) {
        var before = _tail;
        _tail = tail;
        before.WakeReaders();
    }
}

/// <summary>The entries of a journal after <paramref name="from"/> up to its end <paramref name="to"/>.</summary>
internal sealed class JournalTail(long from, long to, EntryRow[] entries, int epoch) {
    private readonly TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long From => from;
    public long To => to;
    public EntryRow[] Entries => entries;

    /// <summary>Goes up when the numbers of the journal began again.</summary>
    public int Epoch => epoch;

    /// <summary>Ends when there is another tail, or the host stops.</summary>
    public Task Next => _next.Task;

    public void WakeReaders() {
        _next.TrySetResult();
    }
}
