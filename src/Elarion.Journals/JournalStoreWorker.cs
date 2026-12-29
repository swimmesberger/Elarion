using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.Threading;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Journals;

/// <summary>The worker's statements in one store of journals, its lease there and the slices it has.</summary>
/// <remarks>
/// The loop calls one method at a time. A run has its slice for itself while it is busy, so the two share no state but the
/// flags.
/// </remarks>
internal sealed class JournalStoreWorker {
    /// <summary>An entry that ran alone when so many workers died is dead: each one cost a process.</summary>
    internal const int LossesBeforeDead = 3;

    private const int MinPageSize = 100;
    private const char NameSeparator = '\n';
    // How long the upkeep waits for a lock that a reader of the entries holds, in PostgreSQL's words.
    private const string LockWait = "100ms";
    // Positions that moved over entries of other slices only are written after so many polls' time.
    private const int PersistAfterPolls = 5;
    internal static readonly TimeSpan UpkeepInterval = TimeSpan.FromMinutes(1);
    // A part takes entries for hours at least, so the only worker need not look for its end every minute.
    internal static readonly TimeSpan UpkeepWhileResting = TimeSpan.FromMinutes(5);

    private readonly StoreDialect _sql;
    private readonly JournalTables _tables;
    private readonly JournalCatalog _catalog;
    private readonly JournalDatabase _database;
    private readonly IOptionsMonitor<JournalsOptions> _options;
    private readonly TimeProvider _time;
    private readonly JournalHints _hints;
    private readonly ILogger _logger;
    private readonly IConcurrencyFailureClassifier[] _classifiers;
    private readonly WatchedJournal[] _journals;
    private readonly WatchedConsumer[] _consumers;
    private readonly CancellationTokenSource _ended = new();
    private readonly HashSet<string> _unknownNames = new(StringComparer.Ordinal);
    private readonly WriterTurns? _turns;
    // The renewal and the loop may both find that the registration is gone; one that neither knows of would keep its slices.
    private readonly SemaphoreSlim _anew = new(1, 1);
    private volatile WorkerLease? _lease;
    private Task _renewing = Task.CompletedTask;
    private Task _tending = Task.CompletedTask;
    private Task _watching = Task.CompletedTask;
    private volatile bool _crashed;
    private volatile bool _reassign = true;
    private volatile bool _alone;
    // Until a renewal says so, there may be other workers.
    private volatile bool _only;
    private readonly NextLook _nextLook;
    private long _assignedAt;
    private long _persistedAt = Stopwatch.GetTimestamp();
    private long _movedAt;
    private long _failuresAskedAt;
    private int _turn;
    private int _resets;

    public JournalStoreWorker(string key, IServiceScopeFactory scopes, StoreDialect sql, JournalTables tables, JournalCatalog catalog, JournalDatabase database,
        IOptionsMonitor<JournalsOptions> options, TimeProvider time, JournalHints hints, ILogger logger,
        IConcurrencyFailureClassifier[] classifiers) {
        Key = key;
        Scopes = scopes;
        _sql = sql;
        _tables = tables;
        _catalog = catalog;
        _database = database;
        _resets = database.Resets;
        _options = options;
        _time = time;
        _hints = hints;
        _logger = logger;
        _classifiers = classifiers;
        _nextLook = new NextLook(time, () => options.CurrentValue.LongestRest);
        var journals = catalog.Consumers.Select(static consumer => consumer.Journal).Distinct(StringComparer.Ordinal)
            .ToDictionary(static name => name, static name => new WatchedJournal(name), StringComparer.Ordinal);
        _journals = [.. journals.Values];
        _consumers = [.. catalog.Consumers.Select(consumer => new WatchedConsumer(consumer, journals[consumer.Journal]))];
        if (sql.IsPostgreSql) return;

        _turns = new WriterTurns(scopes, tables.W, () => Lease.Id, () => Options.LeaseDuration,
            () => BusyCount, () => {
                _reassign = true;
                hints.WakeOwn(key);
            }, logger);
    }

    /// <summary>The tenant whose store it is; empty on one database and in the application's own store.</summary>
    public string Key { get; }

    public IServiceScopeFactory Scopes { get; }

    /// <summary>One entry that two workers died with runs at a time, so it is found when it happens again.</summary>
    public SemaphoreSlim Alone { get; } = new(1, 1);

    /// <summary>Whether no other worker lives in the store, as of the last look.</summary>
    public bool IsAlone => _alone;

    /// <summary>Whether one writer keeps every other out of the store, as on SQLite.</summary>
    public bool HasOneWriter => !_sql.IsPostgreSql;

    public WorkerLease Lease => _lease ?? throw new InvalidOperationException("The worker is not registered.");

    public bool IsRegistered => _lease is not null;

    /// <summary>Whether no call may start now, because another worker needs the SQLite file.</summary>
    public bool Yields => _turns is { Yields: true };

    /// <summary>
    /// Whether this worker is the only one and nobody else writes to its store as far as it knows (ADR-0322): the host is not set
    /// up for several nodes, and no other worker is registered, not even one that died. It then looks when it is told, and now
    /// and then all the same. On SQLite, whose file other processes share without a word, never.
    /// </summary>
    public bool Rests => _only && _sql.IsPostgreSql && !_hints.HasSeveralNodes;

    /// <summary>
    /// How often a node that runs no consumers lets old entries go. It registers no worker, so the setting alone decides.
    /// </summary>
    public TimeSpan UpkeepWithoutConsumers => _sql.IsPostgreSql && !_hints.HasSeveralNodes ? UpkeepWhileResting : UpkeepInterval;

    /// <summary>How often it was this store's turn, whether the worker looked or not.</summary>
    public int Turns { get; private set; }

    /// <summary>How often the worker looked into this store.</summary>
    public int Polls { get; private set; }

    /// <summary>How many slices it has, for the tests.</summary>
    internal int SliceCount => _consumers.Sum(static consumer => consumer.Slices.Count(static slice => slice is not null));

    private int BusyCount => _consumers.Sum(static consumer => consumer.Slices.Count(static slice => slice is { Busy: true }));
    private bool IsBusy => BusyCount > 0;

    private JournalsOptions Options => _options.CurrentValue;
    private TimeSpan RenewalInterval => Options.LeaseDuration / 5;

    // Two renewals that did not come: it gets no more slices, long before its lease ends.
    private TimeSpan SilentAfter => RenewalInterval * 3;

    // ---- The look ---------------------------------------------------------------------------------

    /// <summary>
    /// Numbers what was appended, reads it, and answers the slices that have something to do: <paramref name="start"/> is
    /// called for each until it says that no place is left. A worker that <see cref="Rests"/> asks the database only when it was
    /// <paramref name="told"/> to look; a slice whose hold is over starts all the same, because what it reads is known.
    /// </summary>
    public async Task PollAsync(Func<WatchedSlice, EntryPage?, bool> start, bool told, CancellationToken ct) {
        Turns++;
        try {
            if (_resets != _database.Resets) {
                await ForgetAsync(ct).ConfigureAwait(false);
                told = true;
            }

            await RegisterAsync(ct).ConfigureAwait(false);
            if (_reassign || Stopwatch.GetElapsedTime(_assignedAt) > (Rests ? UpkeepInterval : RenewalInterval)) await AssignAsync(ct).ConfigureAwait(false);
            if (told || !Rests || _nextLook.IsTime) {
                Polls++;
                _nextLook.Begin();
                // The first look of a worker that begins to rest comes at once.
                if (!Rests) _nextLook.Now();
                await LookAsync(ct).ConfigureAwait(false);
            }

            if (_reassign) await AssignAsync(ct).ConfigureAwait(false); // Someone changed a consumer.
            foreach (var journal in _journals)
                if (journal.TailTo < journal.Last && HasSlices(journal)) await ReadTailAsync(journal, ct).ConfigureAwait(false);
            Start(start);
            if (IsTimeToPersist) await PersistAsync(false, ct).ConfigureAwait(false);
        }
        catch {
            // What it was told is used up, and an assignment that failed would come again in a minute only.
            _nextLook.Now();
            if (Rests) _reassign = true;
            throw;
        }
    }

    // While entries keep coming, a worker that rests writes once a minute how far its slices passed over them, and otherwise when it
    // is quiet, so nobody reads for long that a consumer is behind.
    private bool IsTimeToPersist {
        get {
            var soon = Options.PollingInterval * PersistAfterPolls;
            var since = Stopwatch.GetElapsedTime(_persistedAt);
            return since > soon && (!Rests || since > UpkeepInterval || Stopwatch.GetElapsedTime(_movedAt) > soon);
        }
    }

    // A test emptied the tables: the rows of this worker and its slices are gone, and the numbers begin again.
    private async Task ForgetAsync(CancellationToken ct) {
        var resets = _database.Resets;
        if (_lease is not null) {
            await PrepareAsync(ct).ConfigureAwait(false);
            await RegisterAfterResetAsync(ct).ConfigureAwait(false);
        }

        foreach (var journal in _journals) journal.Forget();
        foreach (var consumer in _consumers) {
            Refresh(consumer);
            consumer.Revision = null;
        }

        _resets = resets;
    }

    private bool HasSlices(WatchedJournal journal) {
        return _consumers.Any(consumer => consumer.Journal == journal && consumer.Slices.Any(static slice => slice is not null));
    }

    // One statement, however many consumers there are, and nothing else is asked while nothing is new.
    private async Task LookAsync(CancellationToken ct) {
        List<LookRow> rows;
        await using (var scope = Scopes.CreateAsyncScope())
            rows = await SessionOf(scope).QueryAsync<LookRow>(
                    $"""
                     SELECT c.name AS consumer, c.revision, (c.paused_on_utc IS NOT NULL OR c.lost_from IS NOT NULL OR c.renamed_to IS NOT NULL) AS stopped,
                            c.renamed_to,
                            j.name AS journal, j.last_number, j.part,
                            (SELECT i.seq FROM {_tables.I} i WHERE i.journal = j.name ORDER BY i.seq LIMIT 1) IS NOT NULL AS waits
                     FROM {_tables.C} c JOIN {_tables.J} j ON j.name = c.journal WHERE c.name {_sql.In(_catalog.ConsumerNames)}
                     """, ct)
                .ConfigureAwait(false);
        foreach (var consumer in _consumers) {
            if (rows.Find(row => row.Consumer == consumer.Descriptor.Name) is not { } row) {
                consumer.Stopped = true; // Its rows are gone, as when a test emptied the tables.
                continue;
            }

            consumer.Stopped = row.Stopped;
            if (row.RenamedTo is not null && consumer.Revision != row.Revision)
                _logger.LogWarning(
                    "A newer build renamed the journal consumer '{Consumer}' to '{Name}' and reads its entries, so this node does not any more.",
                    row.Consumer, row.RenamedTo);
            if (consumer.Revision == row.Revision) continue;

            if (consumer.Revision is not null) Refresh(consumer);
            consumer.Revision = row.Revision;
        }

        foreach (var journal in _journals) {
            if (rows.Find(row => row.Journal == journal.Name) is not { } row) continue;

            var (last, part) = row.Waits ? await StepAsync(journal.Name, ct).ConfigureAwait(false) : (row.LastNumber, row.Part);
            if (journal.Open?.Part != part) journal.Open = part is { } open ? (open, await FirstOfAsync(open, ct).ConfigureAwait(false)) : null;
            if (journal.Last != last) _movedAt = Stopwatch.GetTimestamp();
            journal.Last = last;
        }
    }

    // Someone set its position or ended its hold: its slices are read again.
    private void Refresh(WatchedConsumer consumer) {
        for (var no = 0; no < consumer.Slices.Length; no++)
            if (consumer.Slices[no] is { } slice) Forget(slice);
    }

    private void Forget(WatchedSlice slice) {
        slice.LetGo = true;
        if (!slice.Busy) slice.Consumer.Slices[slice.No] = null;
        _reassign = true;
    }

    private async Task<(long Last, int? Part)> StepAsync(string journal, CancellationToken ct) {
        var steps = new JournalSteps(_sql, _tables, _catalog, Options, _time);
        for (var round = 1;; round++) {
            await using var scope = Scopes.CreateAsyncScope();
            await using var tx = await scope.ServiceProvider.GetRequiredService<ISqlDatabase>().BeginTransactionAsync(ct).ConfigureAwait(false);
            await RenewAlongAsync(tx, ct).ConfigureAwait(false);
            var (last, part, more) = await steps.StepAsync(tx, journal, ct).ConfigureAwait(false);
            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            if (!more) return (last, part);

            // The consumers begin with what is numbered; the next look goes on.
            if (round == 10) {
                _hints.WakeOwn(Key);
                return (last, part);
            }
        }
    }

    private async Task<long> FirstOfAsync(int part, CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        return await SessionOf(scope).QueryValueOrDefaultAsync<long>($"SELECT first_number FROM {_tables.P} WHERE part = {part}", ct)
            .ConfigureAwait(false);
    }

    private async Task ReadTailAsync(WatchedJournal journal, CancellationToken ct) {
        var from = journal.NextFrom;
        var to = journal.Last;
        List<EntryRow> entries = [];
        if (from < to && journal.Open is { } open) {
            await using var scope = Scopes.CreateAsyncScope();
            entries = await SessionOf(scope).QueryAsync<EntryRow>(
                    $"SELECT * FROM {_tables.E} WHERE part = {open.Part} AND number > {from} AND number <= {to} ORDER BY number", ct)
                .ConfigureAwait(false);
            // An operator's reset or the end of the part may have come between; the numbers have no holes.
            if (entries.Count != to - from) {
                _nextLook.Now();
                return;
            }
        }

        WarnOfUnknown(journal, entries);
        journal.Append(from, entries, to);
    }

    // A consumer of one type passes over the others, but nobody knows whether one of a name no build here has was meant for it.
    private void WarnOfUnknown(WatchedJournal journal, IReadOnlyList<EntryRow> entries) {
        var known = _catalog.Journal(journal.Name);
        if (known.Descriptor.Entries.Count == 0) return;

        foreach (var entry in entries)
            if (known.Named(entry.Name) is null && _unknownNames.Add($"{journal.Name}/{entry.Name}"))
                _logger.LogWarning(
                    "The journal '{Journal}' has entries of the name '{Name}', which this build does not know; consumers of single entry "
                    + "types pass over them. Deploy the version that has the type, or list its former name in the Aliases of its [JournalEntry].",
                    journal.Name, entry.Name);
    }

    private void Start(Func<WatchedSlice, EntryPage?, bool> start) {
        if (Yields) return;

        var now = _time.GetUtcNow();
        var count = _consumers.Length * JournalHash.Slices;
        // One consumer after the other, and each look begins with another slice, so a full node passes over none for long.
        _turn = (_turn + 1) % Math.Max(1, count);
        for (var i = 0; i < count; i++) {
            var at = (_turn + i) % count;
            var consumer = _consumers[at % _consumers.Length];
            if (consumer.Stopped || consumer.Slices[at / _consumers.Length] is not { Busy: false, LetGo: false } slice || slice.HeldUntil > now) continue;

            var journal = consumer.Journal;
            if (slice.Seen >= journal.Last) continue;

            EntryPage? page = null;
            if (slice.Seen >= journal.TailFrom) {
                page = journal.Read(consumer, slice.No, slice.Seen, PageSizeOf(consumer));
                if (page.Entries.Count == 0) {
                    slice.Seen = Math.Max(slice.Seen, page.UpTo);
                    continue;
                }
            }

            slice.Busy = true;
            if (start(slice, page)) continue;

            slice.Busy = false;
            return;
        }
    }

    /// <summary>The run of a slice ended; without <paramref name="regular"/> its rows are read again.</summary>
    public void Ended(WatchedSlice slice, bool regular) {
        if (!regular) slice.LetGo = true;
        if (slice.LetGo) {
            slice.Consumer.Slices[slice.No] = null;
            _reassign = true;
        }

        slice.Busy = false;
    }

    private static int PageSizeOf(WatchedConsumer consumer) {
        return Math.Max(MinPageSize, consumer.Descriptor.BatchSize);
    }

    /// <summary>What a slice that is behind the tail reads for itself.</summary>
    public async Task<EntryPage> ReadPageAsync(WatchedSlice slice, CancellationToken ct) {
        var journal = slice.Consumer.Journal;
        var last = journal.Last;
        var limit = PageSizeOf(slice.Consumer);
        await using var scope = Scopes.CreateAsyncScope();
        var session = SessionOf(scope);
        var part = await session.QueryFirstOrDefaultAsync<PartRow>(
                $"""
                 SELECT * FROM {_tables.P} WHERE journal = {journal.Name} AND (last_number IS NULL OR last_number > {slice.Seen})
                 ORDER BY first_number LIMIT 1
                 """, ct)
            .ConfigureAwait(false);
        if (part is null) return new EntryPage([], last);

        var to = Math.Min(part.LastNumber ?? last, last);
        var first = slice.No * JournalHash.BucketsPerSlice;
        var names = slice.Consumer.Descriptor.EntryNames is { } only ? new SqlStatement($" AND e.name {_sql.In(only)}") : SqlStatement.Empty;
        var entries = _sql.IsPostgreSql
            // Bucket by bucket, each along its index.
            ? await session.QueryAsync<EntryRow>(
                    $"""
                     SELECT f.* FROM generate_series({first}, {first + JournalHash.BucketsPerSlice - 1}) AS b(bucket) CROSS JOIN LATERAL (
                         SELECT * FROM {_tables.E} e WHERE e.part = {part.Part} AND e.bucket = b.bucket AND e.number > {slice.Seen}
                             AND e.number <= {to}{names}
                         ORDER BY e.number LIMIT {limit}) f
                     ORDER BY f.number LIMIT {limit}
                     """, ct)
                .ConfigureAwait(false)
            : await session.QueryAsync<EntryRow>(
                    $"""
                     SELECT * FROM {_tables.E} e WHERE e.part = {part.Part} AND e.number > {slice.Seen} AND e.number <= {to}
                         AND e.bucket >= {first} AND e.bucket < {first + JournalHash.BucketsPerSlice}{names}
                     ORDER BY e.number LIMIT {limit}
                     """, ct)
                .ConfigureAwait(false);
        return new EntryPage(entries, entries.Count == limit ? entries[^1].Number : to);
    }

    // ---- Moving the position ----------------------------------------------------------------------

    /// <summary>
    /// Moves the position over a call in the transaction of its handler, and sends what failed and what stands behind it to
    /// the private queue.
    /// </summary>
    /// <remarks>
    /// The move names the position, the version and the worker it read. So nobody else moved it in between, and the keys that
    /// were asked for since have no entry in the private queue that this run does not know of.
    /// </remarks>
    /// <exception cref="SliceTakenOverException">The slice belongs to another worker, or its position was set.</exception>
    public async ValueTask EndAsync(IServiceProvider services, WorkerLease lease, WatchedSlice slice, EntryCall call,
        IReadOnlyDictionary<int, AppError>? failures, int attempts, CancellationToken ct) {
        var sent = Sent(call, failures, attempts);
        var session = services.GetRequiredService<ISqlSession>();
        await RenewAlongAsync(session, ct).ConfigureAwait(false);
        var moved = await session.ExecuteAsync(
                $"""
                 UPDATE {_tables.S} SET position = {call.To}, trying = NULL, running = {false}, losses = 0, careful = {Math.Max(0, slice.Careful - 1)},
                     has_failed = {slice.HasFailed || sent.Count > 0}, held_until = NULL, hold_reason = NULL
                 WHERE {Mine(lease, slice)} AND position = {slice.Position}
                 """, ct)
            .ConfigureAwait(false);
        if (_crashed || moved == 0) throw new SliceTakenOverException();

        if (sent.Count > 0) await JournalPrivateQueues.SendAsync(services, slice.Consumer.Descriptor, slice.FailedKeys, sent, ct).ConfigureAwait(false);
    }

    /// <summary>As the other one, in a transaction of its own.</summary>
    public async Task EndAsync(WorkerLease lease, WatchedSlice slice, EntryCall call, IReadOnlyDictionary<int, AppError>? failures,
        int attempts) {
        await InTransactionAsync(async services => {
            using var tenant = TenantLabel.Enter(services, call.All[0].TenantId);
            await EndAsync(services, lease, slice, call, failures, attempts, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>What <see cref="EndAsync(IServiceProvider, WorkerLease, WatchedSlice, EntryCall, IReadOnlyDictionary{int, AppError}, int, CancellationToken)"/> committed.</summary>
    public static void Moved(WatchedSlice slice, EntryCall call, IReadOnlyDictionary<int, AppError>? failures) {
        slice.Position = call.To;
        slice.Seen = Math.Max(slice.Seen, call.To);
        slice.Trying = null;
        slice.Losses = 0;
        slice.Careful = Math.Max(0, slice.Careful - 1);
        slice.HeldUntil = null;
        slice.HasFailed |= failures is { Count: > 0 } || call.All.Count > call.Handled.Count;
        var consumer = slice.Consumer.Descriptor.Name;
        var failed = failures?.Count ?? 0;
        JournalTelemetry.RecordHandled(consumer, "done", call.Handled.Count - failed);
        JournalTelemetry.RecordHandled(consumer, "failed", failed);
        JournalTelemetry.RecordHandled(consumer, "followed", call.All.Count - call.Handled.Count);
    }

    private static List<(EntryRow, AppError?, int)> Sent(EntryCall call, IReadOnlyDictionary<int, AppError>? failures, int attempts) {
        List<(EntryRow, AppError?, int)> sent = [];
        if (failures is not { Count: > 0 } && call.All.Count == call.Handled.Count) return sent;

        var handled = 0;
        foreach (var entry in call.All)
            if (handled < call.Handled.Count && ReferenceEquals(call.Handled[handled], entry)) {
                if (failures is not null && failures.TryGetValue(handled, out var error)) sent.Add((entry, error, attempts));
                handled++;
            }
            else sent.Add((entry, null, 1));

        return sent;
    }

    private SqlStatement Mine(WorkerLease lease, WatchedSlice slice) {
        return new SqlStatement(
            $"consumer = {slice.Consumer.Descriptor.Name} AND slice = {slice.No} AND version = {slice.Version} AND worker_id = {lease.Id}");
    }

    /// <summary>Whether the position stands behind the call: the transaction in which its handler ended it committed.</summary>
    public async Task<bool> IsMovedAsync(WorkerLease lease, WatchedSlice slice, EntryCall call) {
        await using var scope = Scopes.CreateAsyncScope();
        return await SessionOf(scope).QueryValueOrDefaultAsync<long?>(
                $"SELECT position FROM {_tables.S} WHERE {Mine(lease, slice)}", CancellationToken.None).ConfigureAwait(false) == call.To;
    }

    /// <summary>
    /// Whether the slice is still this worker's, and keeps it so until the session's transaction ends: a worker that takes it
    /// over waits for the lock.
    /// </summary>
    public async ValueTask HoldAsync(IServiceProvider services, WorkerLease lease, WatchedSlice slice, CancellationToken ct) {
        var held = await services.GetRequiredService<ISqlSession>().QueryValueOrDefaultAsync<long?>(
                $"SELECT position FROM {_tables.S} WHERE {Mine(lease, slice)} AND position = {slice.Position}{_sql.ForShare}", ct)
            .ConfigureAwait(false);
        if (_crashed || held is null) throw new SliceTakenOverException();
    }

    /// <summary>Says which entry runs alone now, so a worker that finds the slice without its worker knows which one it was.</summary>
    public async Task MarkAsync(WorkerLease lease, WatchedSlice slice, long number) {
        var losses = slice.Trying == number ? slice.Losses : 0;
        await using var scope = Scopes.CreateAsyncScope();
        var marked = await SessionOf(scope).ExecuteAsync(
                $"UPDATE {_tables.S} SET trying = {number}, running = {true}, losses = {losses} WHERE {Mine(lease, slice)}", CancellationToken.None)
            .ConfigureAwait(false);
        if (marked == 0) throw new SliceTakenOverException();

        slice.Trying = number;
        slice.Losses = losses;
    }

    /// <summary>Lets slices of the consumer wait: this one, those of this worker, or every one.</summary>
    public async Task WaitAsync(WorkerLease lease, WatchedSlice slice, Reach reach, DateTimeOffset until, string reason) {
        var consumer = slice.Consumer;
        await InTransactionAsync(async services => {
            var session = services.GetRequiredService<ISqlSession>();
            await RenewAlongAsync(session, CancellationToken.None).ConfigureAwait(false);
            var which = reach switch {
                Reach.Slice => Mine(lease, slice),
                Reach.Worker => new SqlStatement($"consumer = {consumer.Descriptor.Name} AND worker_id = {lease.Id}"),
                _ => new SqlStatement($"consumer = {consumer.Descriptor.Name}")
            };
            await session.ExecuteAsync(
                    $"UPDATE {_tables.S} SET held_until = {until}, hold_reason = {reason}, trying = NULL, running = {false} WHERE {which}", CancellationToken.None)
                .ConfigureAwait(false);
            if (reach != Reach.Everywhere) return;

            // The other workers read their slices again, and what failed before waits too.
            await session.ExecuteAsync($"UPDATE {_tables.C} SET revision = revision + 1 WHERE name = {consumer.Descriptor.Name}", CancellationToken.None)
                .ConfigureAwait(false);
            var queues = services.GetRequiredService<IQueueControl>();
            foreach (var name in JournalPrivateQueues.NamesOf(consumer.Descriptor))
                await queues.HoldAsync(name, until, reason, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);
        slice.HeldUntil = until;
        slice.Trying = null;
        if (reach == Reach.Slice) return;

        foreach (var other in consumer.Slices)
            if (other is not null) other.HeldUntil = until;
        if (reach == Reach.Everywhere) _hints.TellOthers(Key);
    }

    internal enum Reach { Slice, Worker, Everywhere }

    /// <summary>The keys of <paramref name="entries"/> that have an entry in the private queue, dead ones included.</summary>
    public async Task<HashSet<string>> FailedKeysAsync(WatchedSlice slice, IReadOnlyList<EntryRow> entries, CancellationToken ct) {
        var found = new HashSet<string>(StringComparer.Ordinal);
        await using var scope = Scopes.CreateAsyncScope();
        var queue = scope.ServiceProvider.GetRequiredService<IQueueStore>();
        foreach (var name in JournalPrivateQueues.NamesOf(slice.Consumer.Descriptor)) {
            string[] keys = [.. entries.Select(entry => JournalPrivateQueues.KeyIn(name, entry)).OfType<string>().Distinct(StringComparer.Ordinal)];
            if (keys.Length > 0) found.UnionWith(await queue.FindKeysAsync(name, keys, ct).ConfigureAwait(false));
        }

        return found;
    }

    // Writes where the slices stand that only passed over entries of others, so a new worker does not read them again and
    // old entries can go.
    private async Task PersistAsync(bool everything, CancellationToken ct) {
        _persistedAt = Stopwatch.GetTimestamp();
        var ahead = _consumers.SelectMany(static consumer => consumer.Slices)
            .Where(static slice => slice is { Busy: false, LetGo: false } && slice.Seen > slice.Position).Select(static slice => slice!).ToArray();
        if (ahead.Length > 0) await WriteSeenAsync(Lease, ahead, false, ct).ConfigureAwait(false);
        // Until it is known that nothing failed is left, a run asks for it, so this only saves that question.
        if (!everything && Rests && Stopwatch.GetElapsedTime(_failuresAskedAt) < UpkeepInterval) return;

        _failuresAskedAt = Stopwatch.GetTimestamp();
        foreach (var consumer in _consumers)
            if (consumer.Slices.Any(static slice => slice is { HasFailed: true, Busy: false })) await ForgetFailuresAsync(consumer, ct).ConfigureAwait(false);
    }

    private async Task WriteSeenAsync(WorkerLease lease, WatchedSlice[] slices, bool release, CancellationToken ct) {
        var worker = release ? SqlStatement.Verbatim(", worker_id = NULL") : SqlStatement.Empty;
        await using var scope = Scopes.CreateAsyncScope();
        int written;
        if (_sql.IsPostgreSql)
            written = await SessionOf(scope).ExecuteAsync(
                    $"""
                     UPDATE {_tables.S} s SET position = n.seen{worker}
                     FROM unnest({SqlArray.Of(slices.Select(static slice => slice.Consumer.Descriptor.Name))}, {SqlArray.Of(slices.Select(static slice => slice.No))},
                         {SqlArray.Of(slices.Select(static slice => slice.Version))}, {SqlArray.Of(slices.Select(static slice => slice.Position))},
                         {SqlArray.Of(slices.Select(static slice => slice.Seen))}) AS n(consumer, slice, version, position, seen)
                     WHERE s.consumer = n.consumer AND s.slice = n.slice AND s.version = n.version AND s.position = n.position AND s.worker_id = {lease.Id}
                     """, ct)
                .ConfigureAwait(false);
        else {
            await using var tx = await scope.ServiceProvider.GetRequiredService<ISqlDatabase>().BeginTransactionAsync(ct).ConfigureAwait(false);
            await RenewAlongAsync(tx, ct).ConfigureAwait(false);
            written = 0;
            foreach (var slice in slices)
                written += await tx.ExecuteAsync(
                        $"UPDATE {_tables.S} SET position = {slice.Seen}{worker} WHERE {Mine(lease, slice)} AND position = {slice.Position}", ct)
                    .ConfigureAwait(false);
            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var slice in slices)
            if (release || written < slices.Length) Forget(slice);
            else slice.Position = slice.Seen;
    }

    // Without an entry in the private queue nobody has to ask it for keys any more.
    private async Task ForgetFailuresAsync(WatchedConsumer consumer, CancellationToken ct) {
        var names = JournalPrivateQueues.NamesOf(consumer.Descriptor);
        await using var scope = Scopes.CreateAsyncScope();
        // The slices first: a run that is not over may still send one.
        var idle = consumer.Slices.Where(static slice => slice is { HasFailed: true, Busy: false, LetGo: false }).Select(static slice => slice!).ToArray();
        if ((await scope.ServiceProvider.GetRequiredService<IQueueStore>().CountAsync(new MessageFilter { Names = names }, ct).ConfigureAwait(false))
            .Count > 0) return;

        foreach (var slice in idle)
            if (await SessionOf(scope).ExecuteAsync($"UPDATE {_tables.S} SET has_failed = {false} WHERE {Mine(Lease, slice)}", ct).ConfigureAwait(false) > 0)
                slice.HasFailed = false;
    }

    // ---- Who has which slice ----------------------------------------------------------------------

    /// <summary>The next round looks, whether the worker is told to or not.</summary>
    public void LookNext() {
        _nextLook.Now();
    }

    /// <summary>The next look computes again which slices are this worker's.</summary>
    public void Reassign() {
        _reassign = true;
    }

    // Every node computes the same owner from the workers that live and know the consumer. One that has a slice of another
    // lets go of it, and the other takes it at its next look.
    private async Task AssignAsync(CancellationToken ct) {
        _reassign = false;
        _assignedAt = Stopwatch.GetTimestamp();
        var lease = Lease;
        List<WorkerRow> workers;
        List<SliceRow> rows;
        await using (var scope = Scopes.CreateAsyncScope()) {
            workers = await SessionOf(scope).QueryAsync<WorkerRow>(
                    $"""
                     SELECT id, consumers, started_on, counts_from, counts_from <= {_sql.LeaseClock(TimeSpan.Zero)} AS counts,
                            silent_from < {_sql.LeaseClock(TimeSpan.Zero)} AS silent, lease_until < {_sql.LeaseClock(TimeSpan.Zero)} AS gone
                     FROM {_tables.W} ORDER BY id
                     """, ct)
                .ConfigureAwait(false);
            rows = await SessionOf(scope).QueryAsync<SliceRow>(
                    $"SELECT * FROM {_tables.S} WHERE consumer {_sql.In(_catalog.ConsumerNames)}", ct)
                .ConfigureAwait(false);
        }

        HashSet<Guid> gone = [.. workers.Where(worker => worker.Gone && worker.Id != lease.Id).Select(static worker => worker.Id)];
        if (_turns is not null) gone = _turns.StillGone(gone);
        var live = workers.Where(worker => !gone.Contains(worker.Id)).ToList();
        _alone = live.All(worker => worker.Id == lease.Id);
        if (live.TrueForAll(worker => worker.Id != lease.Id)) return; // The renewal starts anew.

        List<SliceRow> take = [];
        List<WatchedSlice> release = [];
        foreach (var consumer in _consumers) {
            var name = consumer.Descriptor.Name;
            var candidates = Candidates(live, name, lease.Id);
            if (candidates.Length == 0) continue;

            foreach (var row in rows.Where(row => row.Consumer == name)) {
                var isMine = candidates[JournalHash.OwnerOf(name, row.Slice, candidates.Length)] == lease.Id;
                var slice = consumer.Slices[row.Slice];
                if (row.WorkerId == lease.Id) {
                    if (slice is null) consumer.Slices[row.Slice] = slice = new WatchedSlice(consumer, row, lease);
                    if (isMine) continue;

                    if (slice.Busy) slice.LetGo = true;
                    else release.Add(slice);
                }
                else if (slice is not null) Forget(slice);
                else if (isMine && (row.WorkerId is not { } other || live.TrueForAll(worker => worker.Id != other))) take.Add(row);
            }
        }

        if (release.Count > 0) {
            await WriteSeenAsync(lease, [.. release], true, ct).ConfigureAwait(false);
            _hints.TellOthers(Key);
        }

        if (take.Count > 0) await TakeAsync(lease, take, ct).ConfigureAwait(false);
        if (gone.Count > 0) await RemoveGoneAsync(gone, ct).ConfigureAwait(false);
    }

    // The workers that share the slices of a consumer. One that dies soon after its start, again and again, would leave more
    // dead workers under their leases than there are live ones, and nobody would read the slices that fall to those. So a
    // worker that missed renewals gets no slice, and a new one waits a while, unless the oldest is as new as it is.
    private static Guid[] Candidates(List<WorkerRow> live, string consumer, Guid own) {
        var fresh = live.Where(worker => (!worker.Silent || worker.Id == own) && worker.Consumers.Split(NameSeparator).Contains(consumer, StringComparer.Ordinal))
            .ToArray();
        if (fresh.Length == 0) return [];

        var oldest = fresh.Min(static worker => worker.CountsFrom);
        return [.. fresh.Where(worker => worker.Counts || worker.StartedOn <= oldest).Select(static worker => worker.Id)];
    }

    private async Task TakeAsync(WorkerLease lease, List<SliceRow> rows, CancellationToken ct) {
        List<SliceRow> taken = [];
        await using (var scope = Scopes.CreateAsyncScope()) {
            await using var tx = await scope.ServiceProvider.GetRequiredService<ISqlDatabase>().BeginTransactionAsync(ct).ConfigureAwait(false);
            await RenewAlongAsync(tx, ct).ConfigureAwait(false);
            foreach (var row in rows) {
                var descriptor = _catalog.Consumer(row.Consumer)!;
                var next = row with { WorkerId = lease.Id, Version = row.Version + 1, Running = false };
                // A worker died with it. Its call may have been the reason, so the next entries run alone, each named first.
                // The named one lost a worker only if it ran: it may have waited while the entry of another slice killed it.
                if (row.WorkerId is not null)
                    next = next with { Careful = descriptor.BatchSize, Losses = row.Trying is null ? 0 : row.Losses + (row.Running ? 1 : 0) };
                var changed = await tx.ExecuteAsync(
                        $"""
                         UPDATE {_tables.S} SET worker_id = {next.WorkerId}, version = {next.Version}, careful = {next.Careful}, running = {next.Running},
                             losses = {next.Losses}
                         WHERE consumer = {row.Consumer} AND slice = {row.Slice} AND version = {row.Version}
                         """, ct)
                    .ConfigureAwait(false);
                if (changed > 0) taken.Add(next);
            }

            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var row in taken) {
            var consumer = Array.Find(_consumers, consumer => consumer.Descriptor.Name == row.Consumer)!;
            consumer.Slices[row.Slice] = new WatchedSlice(consumer, row, lease);
        }

        var lost = rows.Count(static row => row.WorkerId is not null);
        if (lost > 0) _logger.LogWarning("Took over {Count} slice(s) of journal consumers from lost workers.", lost);
    }

    private async Task RemoveGoneAsync(HashSet<Guid> gone, CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        await SessionOf(scope).ExecuteAsync(
                $"""
                 DELETE FROM {_tables.W} WHERE id {_sql.In([.. gone])} AND lease_until < {_sql.LeaseClock(TimeSpan.Zero)}
                   AND NOT EXISTS (SELECT 1 FROM {_tables.S} s WHERE s.worker_id = {_tables.W}.id)
                 """, ct)
            .ConfigureAwait(false);
    }

    // ---- The lease --------------------------------------------------------------------------------

    /// <summary>Registers this node in the store, unless it is, and renews its lease from then on.</summary>
    public async Task RegisterAsync(CancellationToken ct) {
        if (_lease is not null) return;

        await PrepareAsync(ct).ConfigureAwait(false);
        _lease = await NewLeaseAsync(ct).ConfigureAwait(false);
        _hints.TellOthers(Key);
        _renewing = OwnFlow.Start(this, static store => store.RenewAsync(store._ended.Token));
        _tending = OwnFlow.Start(this, static store => store.TendAsync(store._ended.Token));
        if (_turns is not null) _watching = OwnFlow.Start(this, static store => store._turns!.WatchAsync(store._ended.Token));
    }

    private async Task PrepareAsync(CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        await using var store = JournalStoreCall.Open(scope.ServiceProvider);
        await scope.ServiceProvider.GetRequiredService<SqlJournalStore>().PrepareAsync(store, ct).ConfigureAwait(false);
    }

    private async Task<WorkerLease> NewLeaseAsync(CancellationToken ct) {
        var lease = new WorkerLease(_sql.IsPostgreSql);
        var asked = Stopwatch.GetTimestamp();
        await using var scope = Scopes.CreateAsyncScope();
        await _sql.WriteLeaseAsync(scope.ServiceProvider, () => new SqlStatement(
                $"""
                 INSERT INTO {_tables.W} (id, node, consumers, started_on, counts_from, silent_from, lease_until)
                 VALUES ({lease.Id}, {Environment.MachineName}, {string.Join(NameSeparator, _catalog.ConsumerNames)}, {_sql.LeaseClock(TimeSpan.Zero)},
                         {_sql.LeaseClock(RenewalInterval)}, {_sql.LeaseClock(SilentAfter)}, {_sql.LeaseClock(Options.LeaseDuration)})
                 """), ct)
            .ConfigureAwait(false);
        lease.Renewed(Options.LeaseDuration, asked);
        return lease;
    }

    // On SQLite the calls of this node may keep the file from its own renewal too (see WriterTurns). So whatever this worker
    // writes there renews the lease as well, in the same transaction. PostgreSQL's renewal waits for no one.
    private async ValueTask RenewAlongAsync(ISqlStatementSession on, CancellationToken ct) {
        if (_sql.IsPostgreSql || _crashed || _lease is not { } lease) return;

        await on.ExecuteAsync(Renewal(lease), ct).ConfigureAwait(false);
    }

    // One that rests renews now and then only, and is silent for no one who comes meanwhile.
    private SqlStatement Renewal(WorkerLease lease) {
        return new SqlStatement(
            $"""
             UPDATE {_tables.W} SET silent_from = {_sql.LeaseClock(Rests ? Options.LeaseDuration : SilentAfter)}, lease_until = {_sql.LeaseClock(Options.LeaseDuration)}
             WHERE id = {lease.Id}
             """);
    }

    // The renewal of a node that may be the only one: in the same statement it learns whether it is.
    private async Task<bool> RenewAndLookAroundAsync(ISqlSession session, WorkerLease lease) {
        var answer = (await session.QueryAsync<RenewalRow>(
                $"""
                 WITH me AS ({Renewal(lease)} RETURNING id)
                 SELECT EXISTS (SELECT 1 FROM me) AS renewed, EXISTS (SELECT 1 FROM {_tables.W} w WHERE w.id <> {lease.Id}) AS others
                 """, CancellationToken.None)
            .ConfigureAwait(false))[0];
        var had = _only;
        _only = answer is { Renewed: true, Others: false };
        if (had != _only) {
            // Another one came and gets its slices, and nobody tells this node what it appends. Or the last other one went, and what
            // it had must not wait for the next assignment of a worker that rests.
            _reassign = true;
            _hints.LookHere(Key);
        }

        return answer.Renewed;
    }

    // It goes on while the runs of a stopping host end, so their slices stay theirs.
    private async Task RenewAsync(CancellationToken ended) {
        while (true) {
            await Task.Delay(RenewalInterval, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ended.IsCancellationRequested) return;

            var lease = Lease;
            // With nothing in hand every third round is enough.
            if (Rests && !IsBusy && lease.CanWait(RenewalInterval)) continue;

            try {
                var asked = Stopwatch.GetTimestamp();
                var renewed = false;
                // One whose runs have stopped is not renewed: its slices would stay with it and nobody would run them.
                if (!lease.Lost.IsCancellationRequested) {
                    await using var scope = Scopes.CreateAsyncScope();
                    renewed = _sql.IsPostgreSql && !_hints.HasSeveralNodes
                        ? await RenewAndLookAroundAsync(SessionOf(scope), lease).ConfigureAwait(false)
                        : await _sql.WriteLeaseAsync(scope.ServiceProvider, () => Renewal(lease), CancellationToken.None).ConfigureAwait(false) > 0;
                }

                if (renewed) lease.Renewed(Options.LeaseDuration, asked);
                else await StartAnewAsync(lease).ConfigureAwait(false);
            }
            catch (Exception ex) when (StoreDialect.IsBusy(ex, _classifiers)) {
                _logger.LogDebug(ex, "The renewal of the journals' lease waited for a busy database.");
            }
            catch (Exception ex) {
                _logger.LogWarning(ex, "The journals' lease could not be renewed.");
            }
        }
    }

    private async Task StartAnewAsync(WorkerLease lost) {
        await _anew.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try {
            if (_lease != lost) return; // The loop heard of a reset and began anew already.

            if (IsBusy) _logger.LogWarning("This node's lease on its journal consumers ended, so other nodes take them over; it starts anew.");
            else _logger.LogDebug("This node's lease on its journal consumers ended while none ran; it starts anew.");
            await RenewAnewAsync(lost).ConfigureAwait(false);
        }
        finally {
            _anew.Release();
        }
    }

    // Always under a new id, so a run from before the reset moves no position of now. The renewal may have begun anew since the
    // reset: that registration goes, because nobody would renew it.
    private async Task RegisterAfterResetAsync(CancellationToken ct) {
        await _anew.WaitAsync(ct).ConfigureAwait(false);
        try {
            var lease = Lease;
            await using (var scope = Scopes.CreateAsyncScope())
                await _sql.WriteLeaseAsync(scope.ServiceProvider, () => new SqlStatement($"DELETE FROM {_tables.W} WHERE id = {lease.Id}"), ct)
                    .ConfigureAwait(false);
            await RenewAnewAsync(lease).ConfigureAwait(false);
        }
        finally {
            _anew.Release();
        }
    }

    // Only under _anew.
    private async Task RenewAnewAsync(WorkerLease lost) {
        _only = false;
        lost.Lose();
        _lease = await NewLeaseAsync(CancellationToken.None).ConfigureAwait(false);
        _hints.TellOthers(Key);
        // The loop finds its slices under the old lease and forgets them.
        _reassign = true;
        _hints.WakeOwn(Key);
    }

    // Not in the loop that starts the runs: dropping a part may wait for a reader.
    private async Task TendAsync(CancellationToken ended) {
        long? tidied = null;
        while (true) {
            await Task.Delay(UpkeepInterval, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ended.IsCancellationRequested) return;
            if (Rests && tidied is { } last && Stopwatch.GetElapsedTime(last) < UpkeepWhileResting) continue;

            try {
                await TidyAsync(ended).ConfigureAwait(false);
                tidied = Stopwatch.GetTimestamp();
            }
            catch (Exception ex) when (ended.IsCancellationRequested || StoreDialect.IsBusy(ex, _classifiers)) {
                _logger.LogDebug(ex, "The upkeep of the journals ended early; the next round goes on.");
            }
            catch (Exception ex) {
                _logger.LogWarning(ex, "The upkeep of the journals failed; the next round tries again.");
            }
        }
    }

    /// <summary>As when the process is gone, for tests of the takeover: the lease ends by itself, and no position moves here any more.</summary>
    public void Crash() {
        _crashed = true;
        _ended.Cancel();
    }

    /// <summary>Lets go of the slices and ends the lease, once nothing runs any more.</summary>
    public async Task UnregisterAsync() {
        await _ended.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_renewing, _tending, _watching).ConfigureAwait(false);
        if (_lease is not { } lease) return;

        var mine = _consumers.SelectMany(static consumer => consumer.Slices).OfType<WatchedSlice>().ToArray();
        if (mine.Length > 0) await WriteSeenAsync(lease, mine, true, CancellationToken.None).ConfigureAwait(false);
        await using var scope = Scopes.CreateAsyncScope();
        // One that let go in the middle of its work: it is not dead, so nothing says that an entry was the reason.
        await SessionOf(scope).ExecuteAsync($"UPDATE {_tables.S} SET worker_id = NULL WHERE worker_id = {lease.Id}", CancellationToken.None)
            .ConfigureAwait(false);
        await SessionOf(scope).ExecuteAsync($"DELETE FROM {_tables.W} WHERE id = {lease.Id}", CancellationToken.None).ConfigureAwait(false);
        _lease = null;
        _hints.TellOthers(Key);
    }

    // ---- Upkeep -----------------------------------------------------------------------------------

    /// <summary>
    /// Numbers what no consumer looked for, ends a part whose time is over, and drops the parts that are old and read. One
    /// node does it at a time, journal by journal.
    /// </summary>
    internal async Task TidyAsync(CancellationToken ct) {
        List<string> journals;
        await using (var scope = Scopes.CreateAsyncScope())
            journals = await SessionOf(scope).QueryValuesAsync<string>($"SELECT name FROM {_tables.J} ORDER BY name", ct).ConfigureAwait(false);
        foreach (var journal in journals) {
            var own = _catalog.Journals.FirstOrDefault(known => known.Descriptor.Name == journal)?.Descriptor;
            try {
                while (!await InTransactionAsync(tx => TidyAsync(tx, journal, own, ct), ct).ConfigureAwait(false)) {
                    // One part a transaction, so a lock that is not to be had costs one.
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (StoreDialect.IsBusy(ex, _classifiers) || _sql.IsLockTimeout(ex))) {
                _logger.LogDebug(ex, "The upkeep of the journal '{Journal}' waited for the database; the next round tries again.", journal);
            }
        }
    }

    // Whether nothing is left to do.
    private async Task<bool> TidyAsync(ISqlStatementSession tx, string name, JournalDescriptor? known, CancellationToken ct) {
        var steps = new JournalSteps(_sql, _tables, _catalog, Options, _time);
        if (_sql.IsPostgreSql) await tx.ExecuteAsync($"SELECT set_config('lock_timeout', {LockWait}, true)", ct).ConfigureAwait(false);
        // A journal that nobody reads is numbered here alone, so its entries can go.
        if ((await steps.StepAsync(tx, name, ct).ConfigureAwait(false)).More) return false;
        if (await steps.LockAsync(tx, name, ct).ConfigureAwait(false) is not { } journal) return true;

        if (known is not null && steps.KeepDaysOf(known) != journal.KeepDays) {
            journal = journal with { KeepDays = steps.KeepDaysOf(known) };
            await tx.ExecuteAsync($"UPDATE {_tables.J} SET keep_days = {journal.KeepDays} WHERE name = {name}", ct).ConfigureAwait(false);
        }

        var now = _time.GetUtcNow();
        // A quiet journal has no step that would begin the next one.
        if (journal.Part is not null && now - journal.PartBeganOnUtc >= JournalSteps.PartLength(journal.KeepDays))
            await steps.EndPartAsync(tx, journal, ct).ConfigureAwait(false);

        var old = now - TimeSpan.FromDays(journal.KeepDays);
        var part = await tx.QueryFirstOrDefaultAsync<PartRow>(
                $"SELECT * FROM {_tables.P} WHERE journal = {name} AND ended_on_utc < {old} ORDER BY first_number LIMIT 1", ct)
            .ConfigureAwait(false);
        if (part?.LastNumber is not { } last) return true;

        var behind = await tx.QueryValuesAsync<string>(
                $"""
                 SELECT c.name FROM {_tables.C} c WHERE c.journal = {name} AND c.lost_from IS NULL
                   AND EXISTS (SELECT 1 FROM {_tables.S} s WHERE s.consumer = c.name AND s.position < {last})
                 ORDER BY c.name
                 """, ct)
            .ConfigureAwait(false);
        if (behind.Count > 0 && part.EndedOnUtc >= now - 2 * TimeSpan.FromDays(journal.KeepDays)) return true;

        // One that lost entries before loses these too.
        var losing = await tx.QueryValuesAsync<string>(
                $"""
                 SELECT c.name FROM {_tables.C} c WHERE c.journal = {name}
                   AND EXISTS (SELECT 1 FROM {_tables.S} s WHERE s.consumer = c.name AND s.position < {last})
                 """, ct)
            .ConfigureAwait(false);
        foreach (var consumer in losing) await LoseAsync(tx, consumer, name, last, ct).ConfigureAwait(false);
        await steps.DropPartAsync(tx, part, ct).ConfigureAwait(false);
        return false;
    }

    private async Task LoseAsync(ISqlStatementSession tx, string consumer, string journal, long last, CancellationToken ct) {
        var from = await tx.QueryValueAsync<long>($"SELECT min(position) + 1 FROM {_tables.S} WHERE consumer = {consumer}", ct).ConfigureAwait(false);
        await tx.ExecuteAsync(
                $"""
                 UPDATE {_tables.C} SET lost_from = coalesce(lost_from, {from}), lost_to = {last}, revision = revision + 1 WHERE name = {consumer}
                 """, ct)
            .ConfigureAwait(false);
        // Where it goes on once an operator says so. The version stops a run that still has some of them.
        await tx.ExecuteAsync(
                $"""
                 UPDATE {_tables.S} SET position = {last}, version = version + 1, trying = NULL, running = {false}, losses = 0
                 WHERE consumer = {consumer} AND position < {last}
                 """, ct)
            .ConfigureAwait(false);
        _logger.LogError(
            "The consumer '{Consumer}' of the journal '{Journal}' did not read the entries {From} to {To} within twice the time they are kept; "
            + "they are gone, and it stands still. Reset it, or let it go on behind them (IJournalControl.ResumeAsync).", consumer, journal, from, last);
    }

    /// <summary>How far each consumer is from the end, for the metrics.</summary>
    public async Task<List<KeyValuePair<string, long>>> BehindAsync(CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        var states = await SessionOf(scope).QueryAsync<ConsumerState>(SqlJournalControl.States(_tables), ct).ConfigureAwait(false);
        return [.. states.Select(static state => KeyValuePair.Create(state.Name, Math.Max(0, state.LastNumber - state.Position)))];
    }

    // ---- For the drain of a test ------------------------------------------------------------------

    /// <summary>Writes every position, so a test reads where the consumers stand.</summary>
    public Task FlushAsync(CancellationToken ct) {
        return PersistAsync(true, ct);
    }

    // -----------------------------------------------------------------------------------------------

    private async Task<bool> InTransactionAsync(Func<ISqlStatementSession, Task<bool>> work, CancellationToken ct) {
        await using var scope = Scopes.CreateAsyncScope();
        await using var tx = await scope.ServiceProvider.GetRequiredService<ISqlDatabase>().BeginTransactionAsync(ct).ConfigureAwait(false);
        var answer = await work(tx).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return answer;
    }

    private async Task InTransactionAsync(Func<IServiceProvider, ValueTask> write) {
        if (_crashed) return;

        while (true)
            try {
                await using var scope = Scopes.CreateAsyncScope();
                await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, CancellationToken.None).ConfigureAwait(false);
                await write(scope.ServiceProvider).ConfigureAwait(false);
                await unit.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!_ended.IsCancellationRequested && StoreDialect.IsBusy(ex, _classifiers)) {
                // The driver waited already. What a handler did is done, so its end is written however long that takes.
                _logger.LogDebug(ex, "The journal waited for a busy database; trying again.");
            }
    }

    private static ISqlSession SessionOf(AsyncServiceScope scope) {
        return scope.ServiceProvider.GetRequiredService<ISqlSession>();
    }
}
