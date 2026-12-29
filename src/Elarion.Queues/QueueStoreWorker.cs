using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Retries;
using Elarion.Sql;
using Elarion.StoredErrorJson;
using Elarion.Threading;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Queues;

/// <summary>Which messages a claim takes: by how many workers died with them.</summary>
internal enum Losses { None, One, More }

/// <summary>The worker's statements in one store of queues, and its lease there.</summary>
internal sealed class QueueStoreWorker(
    string key, IServiceScopeFactory scopes, StoreDialect sql, QueueTables tables, QueueCatalog catalog,
    IOptionsMonitor<QueuesOptions> options, TimeProvider time, QueueHints hints, ILogger logger,
    IConcurrencyFailureClassifier[] classifiers, IReadOnlyList<string>? only = null) {
    /// <summary>How often a node ends what expired, and what a consumer outside took for a time that is over.</summary>
    internal static readonly TimeSpan UpkeepInterval = TimeSpan.FromSeconds(10);
    // Few enough that the locks of their keys are held for a moment only.
    private const int EndedAtOnce = 200;
    private const int OverPerLook = 10_000;
    // How long the takeover of lost messages waits for an open command, in PostgreSQL's words.
    private const string LockWait = "100ms";
    // How often a worker that rests does what nobody waits for: it looks for what only a warning tells of, and for holds that are over.
    private static readonly TimeSpan UnhurriedWhileResting = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OldTransaction = TimeSpan.FromMinutes(5);
    // Long enough for the node of a rolling deployment that knows a new name to take its messages.
    private static readonly TimeSpan Overdue = TimeSpan.FromMinutes(10);

    // The names whose messages it claims: every one the host handles, unless a test runs some of them.
    private readonly IReadOnlyList<string> _names = only ?? catalog.Names;
    // The names whose messages it ends when they are over: those of the consumers outside the application too, and none it does
    // not know, whose layer another node would have to tell.
    private readonly IReadOnlyList<string> _known = only ?? [.. catalog.Names, .. catalog.OutsideNames];
    private readonly CancellationTokenSource _ended = new();
    // SQLite's driver asks for a busy file again after 150 milliseconds, so ends that ask together keep each other from it, although each
    // needs it for a millisecond. Those of this node ask one after the other.
    private readonly SemaphoreSlim _writer = new(1);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _cancellable = new();
    // The messages it claimed whose run has not ended, with the queue and the call of each, and the registration it claimed them under:
    // a run of a lost one may end after the worker has its message again.
    private readonly ConcurrentDictionary<Guid, (string Queue, int? CallNo, Guid? Worker)> _held = new();
    private HashSet<Guid> _withoutRun = [];
    private volatile WorkerLease? _lease;
    private Task _renewing = Task.CompletedTask;
    private Task _tending = Task.CompletedTask;
    private Task _watching = Task.CompletedTask;
    private WriterTurns? _turns;
    private Task _keepingUp = Task.CompletedTask;
    private volatile bool _crashed;
    // Until the first renewal says so, there may be other workers.
    private volatile bool _alone;
    // Whether this worker may have messages in the database that it does not know of.
    private volatile bool _mayHaveUnknown;
    // The queues and the roles the last look asked for.
    private (IReadOnlyList<string> Queues, IReadOnlyCollection<string> Roles) _asked = ([], []);
    private int _calls;
    private int _orderMissed;
    private OpenTransaction? _oldTransaction;
    private string? _unconsumed;

    /// <summary>The tenant whose store it is; empty on one database and in the application's own store.</summary>
    public string Key => key;

    public IServiceScopeFactory Scopes => scopes;

    /// <summary>Whether nothing may be claimed now, because another worker needs the SQLite file.</summary>
    public bool Yields => _turns is { Yields: true };

    public QueueShares Shares { get; } = new();

    /// <summary>What the last poll left due, and when it asked: a full node does not ask again for every place that frees.</summary>
    public (List<DueQueue> Queues, long AskedAt) Left { get; set; } = ([], 0);

    /// <summary>
    /// Whether this worker is the only one and nobody else writes to its store as far as it knows (ADR-0322): the host is not set
    /// up for several nodes, and no other worker is registered, not even one that died. It then looks when something is due or
    /// when it is told, and leaves out what only finds others. On SQLite, whose file other processes share without a word, never.
    /// </summary>
    public bool Rests => _alone && sql.IsPostgreSql && !hints.HasSeveralNodes;

    /// <summary>When it looks for due messages next, while it <see cref="Rests"/>.</summary>
    public NextLook NextDue { get; } = new(time, () => options.CurrentValue.LongestRest);

    /// <summary>When it looks next for messages that are over, while it <see cref="Rests"/>.</summary>
    public NextLook NextOver { get; } = new(time, () => options.CurrentValue.LongestRest * 2);

    /// <summary>How often it was this store's turn, whether the worker looked or not.</summary>
    public int Turns;

    /// <summary>How often the worker looked into this store.</summary>
    public int Polls;

    /// <summary>Set while a message that was lost with two workers runs: one at a time, so it is found when it happens again.</summary>
    public int AloneRunning;

    public WorkerLease Lease => _lease ?? throw new InvalidOperationException("The worker is not registered.");

    public bool IsRegistered => _lease is not null;

    private QueuesOptions Options => options.CurrentValue;

    /// <summary>The host's time.</summary>
    public DateTimeOffset Now => time.GetUtcNow();

    private MessageEndings Endings => new(sql, tables, catalog, Options, time);

    // Five chances to renew a lease before it ends.
    private TimeSpan RenewalInterval => Options.LeaseDuration / 5;

    // ---- Claiming ---------------------------------------------------------------------------------

    /// <summary>
    /// Whether it is time to look for messages of <paramref name="queues"/> and <paramref name="roles"/> though nobody told the
    /// worker of one: always, unless it <see cref="Rests"/> and the last look asked for them all.
    /// </summary>
    public bool IsTimeToLook(IReadOnlyList<string> queues, IReadOnlyCollection<string> roles) {
        return !Rests || NextDue.IsTime || queues.Except(_asked.Queues, StringComparer.Ordinal).Any()
               || roles.Except(_asked.Roles, StringComparer.Ordinal).Any();
    }

    /// <summary>The queues of <paramref name="queues"/> that have a message this node may start.</summary>
    public async Task<List<DueQueue>> DueAsync(IReadOnlyList<string> queues, IReadOnlyCollection<string> roles, CancellationToken ct) {
        if (!Rests) {
            // The first look after that asks what comes next.
            NextDue.Now();
            return await LookAsync(queues, roles, false, ct).ConfigureAwait(false);
        }

        NextDue.Begin();
        try {
            var found = await LookAsync(queues, roles, true, ct).ConfigureAwait(false);
            _asked = (queues, roles);
            foreach (var queue in found)
                if (queue.NextOnUtc is { } at) NextDue.At(at);
            found.RemoveAll(static queue => !queue.HasDue);
            // The claim may pass one over that another transaction holds, or that has no place now.
            if (found.Count > 0) NextDue.Now();
            return found;
        }
        catch {
            NextDue.Now();
            throw;
        }
    }

    private async Task<List<DueQueue>> LookAsync(IReadOnlyList<string> queues, IReadOnlyCollection<string> roles, bool andNext, CancellationToken ct) {
        var now = time.GetUtcNow();
        var due = new SqlStatement(
            $"m.queue = n.name AND m.state = 'waiting' AND m.due_on_utc <= {now} AND {MessageEndings.MayBegin(now)} AND m.name {sql.In(_names)}{RoleIsHeld(roles)}{KeyIsOpen(queues, now)}");
        // The first one by the index's order and not EXISTS, for which PostgreSQL reads the whole table wherever a queue is empty.
        var first = SqlStatement.Verbatim("ORDER BY m.due_on_utc, m.id LIMIT 1");
        await using var scope = scopes.CreateAsyncScope();
        if (andNext) {
            // What is due later is read only for a queue with nothing due. OFFSET 0 keeps PostgreSQL from reading twice what the
            // outer query names twice.
            var later = new SqlStatement(
                $"m.queue = d.queue AND m.state = 'waiting' AND m.due_on_utc > {now} AND m.name {sql.In(_names)}{RoleIsHeld(roles)}");
            // A message whose key is held is passed over, so it may start when the first hold of its queue ends.
            var heldKeys = queues.Any(catalog.MayHaveKeys)
                ? new SqlStatement($", (SELECT min(h.held_until) FROM {tables.K} h WHERE h.queue = d.queue AND h.held_until > {now})")
                : SqlStatement.Empty;
            return await SessionOf(scope).QueryAsync<DueQueue>(
                    $"""
                     SELECT d.queue, d.fresh, d.suspect, d.alone,
                            CASE WHEN d.fresh OR d.suspect OR d.alone THEN NULL
                                 WHEN d.is_open THEN least(
                                     (SELECT m.due_on_utc FROM {tables.M} m WHERE {later} AND m.losses = 0 {first}),
                                     (SELECT m.due_on_utc FROM {tables.M} m WHERE {later} AND m.losses > 0 {first}){heldKeys})
                                 ELSE (SELECT s.held_until FROM {tables.S} s WHERE s.queue = d.queue AND s.paused_on_utc IS NULL)
                            END AS next_on_utc
                     FROM (
                         SELECT n.name AS queue, o.is_open,
                                o.is_open AND (SELECT m.id FROM {tables.M} m WHERE {due} AND m.losses = 0 {first}) IS NOT NULL AS fresh,
                                o.is_open AND (SELECT m.id FROM {tables.M} m WHERE {due} AND m.losses = 1 {first}) IS NOT NULL AS suspect,
                                o.is_open AND (SELECT m.id FROM {tables.M} m WHERE {due} AND m.losses > 1 {first}) IS NOT NULL AS alone
                         FROM {sql.Rows(queues)}
                         CROSS JOIN LATERAL (SELECT {MessageEndings.IsOpen(tables, SqlStatement.Verbatim("n.name"), now)} AS is_open OFFSET 0) o
                         OFFSET 0) d
                     """, ct)
                .ConfigureAwait(false);
        }

        return await SessionOf(scope).QueryAsync<DueQueue>(
                $"""
                 SELECT queue, fresh, suspect, alone, NULL AS next_on_utc FROM (
                     SELECT n.name AS queue,
                            (SELECT m.id FROM {tables.M} m WHERE {due} AND m.losses = 0 {first}) IS NOT NULL AS fresh,
                            (SELECT m.id FROM {tables.M} m WHERE {due} AND m.losses = 1 {first}) IS NOT NULL AS suspect,
                            (SELECT m.id FROM {tables.M} m WHERE {due} AND m.losses > 1 {first}) IS NOT NULL AS alone
                     FROM {sql.Rows(queues)}
                     WHERE {MessageEndings.IsOpen(tables, SqlStatement.Verbatim("n.name"), now)}) due
                 WHERE fresh OR suspect OR alone
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Claims due messages of a queue for up to <paramref name="calls"/> calls of <paramref name="batch"/>.</summary>
    /// <returns>
    /// The messages in the order they are due, whether more may be there, and the registration that has them in the database. The node
    /// may have started anew since, and a run under the new one could not write their end.
    /// </returns>
    public async Task<(List<MessageRow> Messages, bool More, WorkerLease Lease)> ClaimAsync(QueueCatalog.Consumed queue, Losses lost, int calls,
        int batch, IReadOnlyCollection<string> roles, CancellationToken ct) {
        var lease = Lease;
        // It would have to give them back. The node looks again once it started anew.
        if (lease.Lost.IsCancellationRequested) return ([], false, lease);

        var across = Options.ByName.TryGetValue(queue.Name, out var limits) ? limits.AcrossNodes : null;
        var losses = lost switch {
            Losses.None => SqlStatement.Verbatim("m.losses = 0"),
            Losses.One => SqlStatement.Verbatim("m.losses = 1"),
            _ => SqlStatement.Verbatim("m.losses > 1")
        };
        // The calls of a batch queue are told apart by a number, one claim for each, where they are counted across nodes.
        if (across is not null && batch > 1) calls = 1;
        var count = calls * batch;
        var now = time.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        (List<MessageRow> Messages, bool More) claim;
        // SQLite waits for another writer only where a transaction begins, not at a statement that answers what it changed.
        if (across is null && !queue.ExclusiveKeys && sql.IsPostgreSql) {
            // Not cancelled half-way: a claim the server made and this node never saw would wait for the lease.
            var rows = await TakeAloneAsync(Due(), null).ConfigureAwait(false);
            claim = (rows, rows.Count == count);
        }
        else if (across is { } own && !queue.ExclusiveKeys && Rests) {
            // Nobody else claims, so this worker's own calls are all there are, and no lock and no transaction is needed. The claim
            // itself makes sure of both, because another process may have come since the last renewal: it then takes nothing.
            var held = _held.Where(message => string.Equals(message.Value.Queue, queue.Name, StringComparison.Ordinal)).ToArray();
            calls = Math.Min(calls, own - held.Select(static message => message.Value.CallNo?.ToString(CultureInfo.InvariantCulture)
                                                                         ?? message.Key.ToString()).Distinct(StringComparer.Ordinal).Count());
            if (calls <= 0) return ([], false, lease);

            count = calls * batch;
            var isAlone = new SqlStatement(
                $"""
                  AND NOT EXISTS (SELECT 1 FROM {tables.W} w WHERE w.id <> {lease.Id})
                  AND (SELECT count(*) FROM {tables.M} r WHERE r.queue = {queue.Name} AND r.state = 'running') <= {held.Length}
                 """);
            var rows = await TakeAloneAsync(Due() + isAlone, batch > 1 ? Interlocked.Increment(ref _calls) : null).ConfigureAwait(false);
            // The next look counts under the lock, until a renewal says that the worker is alone.
            if (rows.Count == 0) _alone = false;
            claim = (rows, rows.Count == count);
        }
        else {
            await using var tx = await scope.ServiceProvider.GetRequiredService<ISqlDatabase>().BeginTransactionAsync(ct).ConfigureAwait(false);
            await RenewAlongAsync(tx, ct).ConfigureAwait(false);
            if (across is { } limit) {
                if (sql.IsPostgreSql)
                    await tx.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({$"elarion.queue.limit:{tables.Name}:{queue.Name}"}, 0))", ct)
                        .ConfigureAwait(false);
                var running = await tx.QueryValueAsync<long>(
                        $"""
                         SELECT count(DISTINCT coalesce(CAST(worker_id AS text) || ':' || CAST(call_no AS text), CAST(id AS text)))
                         FROM {tables.M} WHERE queue = {queue.Name} AND state = 'running'
                         """, ct)
                    .ConfigureAwait(false);
                calls = (int)Math.Min(calls, limit - running);
                if (calls <= 0) return ([], false, lease);
                count = calls * batch;
            }

            // The transaction may have waited for another writer or for the limit's lock, and a message starts after that.
            now = time.GetUtcNow();
            int? callNo = across is not null && batch > 1 ? Interlocked.Increment(ref _calls) : null;
            if (queue.ExclusiveKeys) claim = await TakeByKeyAsync(tx, lease, Due(), count, callNo, now, ct).ConfigureAwait(false);
            else {
                var rows = await TakeAsync(tx, lease, Due(), count, callNo, now, ct).ConfigureAwait(false);
                claim = (rows, rows.Count == count);
            }

            try {
                await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch {
                _mayHaveUnknown = true;
                throw;
            }
        }

        // UPDATE answers in no order.
        foreach (var row in claim.Messages) _held[row.Id] = (row.Queue, row.CallNo, row.WorkerId);
        claim.Messages.Sort(static (a, b) => a.DueOnUtc != b.DueOnUtc ? a.DueOnUtc.CompareTo(b.DueOnUtc) : a.Id.CompareTo(b.Id));
        QueueTelemetry.RecordStarted(claim.Messages, now);
        return (claim.Messages, claim.More, lease);

        async Task<List<MessageRow>> TakeAloneAsync(SqlStatement due, int? callNo) {
            try {
                return await TakeAsync(SessionOf(scope), lease, due, count, callNo, now, CancellationToken.None).ConfigureAwait(false);
            }
            catch {
                _mayHaveUnknown = true;
                throw;
            }
        }

        SqlStatement Due() {
            return new SqlStatement(
                $"""
                 m.queue = {queue.Name} AND m.state = 'waiting' AND {losses} AND m.due_on_utc <= {now}
                     AND {MessageEndings.MayBegin(now)} AND m.name {sql.In(_names)}{RoleIsHeld(roles)}
                     AND {MessageEndings.IsOpen(tables, new SqlStatement($"{queue.Name}"), now)}{KeyIsOpen([queue.Name], now)}
                 """);
        }
    }

    // The lock on its own row: a node that was taken over claims nothing, and one that is claiming is not taken over before
    // its claim shows. Without it a message would belong to a worker that no longer exists, for ever.
    private Task<List<MessageRow>> TakeAsync(ISqlStatementSession on, WorkerLease lease, SqlStatement due, int count, int? callNo,
        DateTimeOffset now, CancellationToken ct) {
        var worker = lease.Id;
        return on.QueryAsync<MessageRow>(
            $"""
             WITH me AS MATERIALIZED (
                 SELECT id FROM {tables.W} WHERE id = {worker}{sql.KeyShare}),
             due AS MATERIALIZED (
                 SELECT m.id FROM {tables.M} m WHERE EXISTS (SELECT 1 FROM me) AND {due}
                 ORDER BY m.due_on_utc, m.id LIMIT {count}{sql.SkipLockedOfM})
             UPDATE {tables.M} SET state = 'running', worker_id = {worker}, call_no = {callNo}, attempt = attempt + 1,
                 started_on_utc = {now}
             WHERE id IN (SELECT id FROM due)
             RETURNING *
             """, ct);
    }

    // Messages of one key never run beside each other, and a key's order would say so by itself. Without one the claim has to:
    // it takes the locks of the keys it finds, and only then, in a statement with a snapshot of its own, looks which of them
    // run. A key another claim holds is passed over, so no claim waits for another.
    private async Task<(List<MessageRow>, bool)> TakeByKeyAsync(ISqlStatementSession tx, WorkerLease lease, SqlStatement due, int count,
        int? callNo, DateTimeOffset now, CancellationToken ct) {
        var worker = lease.Id;
        // More than there is room for, since the messages of one key take one place between them.
        var window = Math.Max(count, Math.Min(count * 4, 1000));
        var candidates = await tx.QueryAsync<Candidate>(
                $"""
                 WITH me AS MATERIALIZED (
                     SELECT id FROM {tables.W} WHERE id = {worker}{sql.KeyShare}),
                 due AS MATERIALIZED (
                     SELECT m.id, m.key, m.due_on_utc FROM {tables.M} m WHERE EXISTS (SELECT 1 FROM me) AND {due}
                       AND NOT EXISTS (SELECT 1 FROM {tables.M} r WHERE r.key = m.key AND r.state = 'running')
                     ORDER BY m.due_on_utc, m.id LIMIT {window}{sql.SkipLockedOfM})
                 SELECT id, key FROM due WHERE {KeyIsFree(sql)} ORDER BY due_on_utc, id
                 """, ct)
            .ConfigureAwait(false);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var ids = candidates.Where(candidate => candidate.Key is null || keys.Add(candidate.Key)).Take(count)
            .Select(static candidate => candidate.Id).ToArray();
        if (ids.Length == 0) return ([], false);

        var rows = await tx.QueryAsync<MessageRow>(
                $"""
                 UPDATE {tables.M} AS m SET state = 'running', worker_id = {worker}, call_no = {callNo}, attempt = m.attempt + 1,
                     started_on_utc = {now}
                 WHERE m.id {sql.In(ids)}
                   AND NOT EXISTS (SELECT 1 FROM {tables.M} r WHERE r.key = m.key AND r.state = 'running')
                 RETURNING *
                 """, ct)
            .ConfigureAwait(false);
        return (rows, rows.Count == count || candidates.Count == window);
    }

    /// <summary>
    /// That no other claim or take looks at the <c>key</c> in this moment, and none may until the transaction ends. Workers and
    /// consumers outside exclude each other by it.
    /// </summary>
    internal static SqlStatement KeyIsFree(StoreDialect sql) {
        return sql.IsPostgreSql
            ? SqlStatement.Verbatim("key IS NULL OR pg_try_advisory_xact_lock(hashtextextended('elarion.queue.claim:' || key, 0))")
            : SqlStatement.Verbatim("1 = 1");
    }

    // Queues without keys pay nothing for the holds of others.
    private SqlStatement KeyIsOpen(IReadOnlyList<string> queues, DateTimeOffset now) {
        return queues.Any(catalog.MayHaveKeys) ? new SqlStatement($" AND {MessageEndings.KeyIsOpen(tables, now)}") : SqlStatement.Empty;
    }

    private SqlStatement RoleIsHeld(IReadOnlyCollection<string> roles) {
        return roles.Count == 0 ? SqlStatement.Verbatim(" AND m.role IS NULL") : new SqlStatement($" AND (m.role IS NULL OR m.role {sql.In(roles)})");
    }

    /// <summary>The run of claimed messages ended, however it did.</summary>
    public void LetGo(IReadOnlyList<MessageRow> messages) {
        foreach (var row in messages) {
            _held.TryRemove(new KeyValuePair<Guid, (string, int?, Guid?)>(row.Id, (row.Queue, row.CallNo, row.WorkerId)));
            // One that waits again may expire, which its run kept it from.
            if (row.ExpiresOnUtc is { } expires) NextOver.At(expires);
        }
    }

    // ---- Ending -----------------------------------------------------------------------------------

    /// <summary>Ends the messages of a call in its handler's transaction: done, or failed one by one as the batch said.</summary>
    /// <exception cref="MessagesTakenOverException">They belong to another worker.</exception>
    public async ValueTask EndAsync(IServiceProvider services, WorkerLease lease, QueueHandlerDescriptor queue,
        IReadOnlyList<MessageRow> messages, object request, MessageTally count, CancellationToken ct) {
        await RenewAlongAsync(services.GetRequiredService<ISqlSession>(), ct).ConfigureAwait(false);
        await EndInAsync(services, lease, queue, messages, request, count, ct).ConfigureAwait(false);
    }

    private async ValueTask EndInAsync(IServiceProvider services, WorkerLease lease, QueueHandlerDescriptor queue,
        IReadOnlyList<MessageRow> messages, object request, MessageTally count, CancellationToken ct) {
        count.Forget();
        var failures = (request as IMessageBatch)?.Failures;
        var done = failures is { Count: > 0 } ? [.. messages.Where((_, index) => !failures.ContainsKey(index))] : messages;
        var session = services.GetRequiredService<ISqlSession>();
        if (done.Count > 0) {
            // Every end names the worker and the attempt, so a run that lost its messages changes nothing.
            var ended = sql.IsPostgreSql
                ? await session.ExecuteAsync(
                        $"""
                         DELETE FROM {tables.M} m
                         USING unnest({SqlArray.Of(done.Select(static row => row.Id))}, {SqlArray.Of(done.Select(static row => row.Attempt))}) AS e(id, attempt)
                         WHERE m.id = e.id AND m.attempt = e.attempt AND m.worker_id = {lease.Id} AND m.state = 'running'
                         """, ct)
                    .ConfigureAwait(false)
                : await session.ExecuteAsync(
                        $"DELETE FROM {tables.M} WHERE id {sql.In(MessageEndings.Ids(done))} AND worker_id = {lease.Id} AND state = 'running'", ct)
                    .ConfigureAwait(false);
            if (ended != done.Count) throw new MessagesTakenOverException();

            foreach (var row in done)
                await Endings.EndedAsync(services, row, MessageOutcome.Done, null, count, ct).ConfigureAwait(false);
        }

        if (failures is not null)
            foreach (var (index, error) in failures)
                await Endings.FailAsync(services, MessageHolder.Worker(lease.Id), queue, messages[index], error, count, ct).ConfigureAwait(false);

        // Its triggers read an old snapshot, so the next message of a key may still be blocked.
        if (queue.InOrder && sql.MayMissOrder(session.CurrentTransaction))
            services.GetRequiredService<QueueCommitted>().OrderMissed(key);
    }

    public Task EndAsync(WorkerLease lease, QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> messages, object request) {
        return InTransactionAsync((services, count) =>
            EndInAsync(services, lease, queue, messages, request, count, CancellationToken.None), request);
    }

    /// <summary>Whether this worker still holds one of the messages: the transaction in which their handler ended them did not commit.</summary>
    public async Task<bool> HoldsAnyAsync(WorkerLease lease, IReadOnlyList<MessageRow> messages) {
        await using var scope = scopes.CreateAsyncScope();
        return await SessionOf(scope).QueryValueAsync<bool>(
                $"SELECT EXISTS (SELECT 1 FROM {tables.M} WHERE id {sql.In(MessageEndings.Ids(messages))} AND worker_id = {lease.Id} AND state = 'running')",
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>Lets a message wait for its next attempt, or makes it dead.</summary>
    public Task FailAsync(WorkerLease lease, QueueHandlerDescriptor queue, MessageRow message, AppError error, object? request) {
        return InTransactionAsync((services, count) =>
            Endings.FailAsync(services, MessageHolder.Worker(lease.Id), queue, message, error, count, CancellationToken.None), request);
    }

    /// <summary>Lets messages wait again with the attempt the claim counted given back.</summary>
    public Task GiveBackAsync(WorkerLease lease, IReadOnlyList<MessageRow> messages, TimeSpan delay, AppError? error) {
        var text = error is null ? null : StoredError.Write(error);
        return InTransactionAsync(async (services, count) => {
            var endings = Endings;
            await endings.CancelRequestedAsync(services, MessageHolder.Worker(lease.Id), messages, count, CancellationToken.None).ConfigureAwait(false);
            await endings.SupersedeAsync(services, MessageHolder.Worker(lease.Id), messages, count, CancellationToken.None).ConfigureAwait(false);
            var due = time.GetUtcNow() + delay;
            var later = delay > TimeSpan.Zero ? new SqlStatement($", due_on_utc = {due}") : SqlStatement.Empty;
            await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                    $"""
                     UPDATE {tables.M} SET state = 'waiting', worker_id = NULL, attempt = attempt - 1, error = coalesce({text}, error){later}{endings.Renamed(messages)}
                     WHERE id {sql.In(MessageEndings.Ids(messages))} AND worker_id = {lease.Id} AND state = 'running'
                     """, CancellationToken.None)
                .ConfigureAwait(false);
        });
    }

    /// <summary>The messages of a call whose handler asked to wait: no attempt is used up, but the time counts.</summary>
    public Task PostponeAsync(WorkerLease lease, QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> messages, TimeSpan delay,
        AppError error, object? request) {
        return InTransactionAsync((services, count) => Endings.PostponeAsync(services, MessageHolder.Worker(lease.Id), queue, messages, delay,
            error, count, CancellationToken.None), request);
    }

    /// <summary>Messages this build cannot read: they wait for a node that can, and no attempt is used up.</summary>
    public Task SetAsideAsync(WorkerLease lease, QueueHandlerDescriptor queue, IReadOnlyList<(MessageRow Row, AppError Error)> messages) {
        return InTransactionAsync((services, count) =>
            Endings.SetAsideAsync(services, MessageHolder.Worker(lease.Id), queue, messages, count, CancellationToken.None));
    }

    /// <summary>The messages of a call that was cut off, which are not to run again.</summary>
    public Task LoseAsync(WorkerLease lease, QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> messages, string why,
        object? request = null) {
        return InTransactionAsync(async (services, count) => {
            foreach (var row in messages)
                await Endings.DieAsync(services, MessageHolder.Worker(lease.Id), queue, row, MessageOutcome.WorkerLost, AppError.Internal(why, QueueErrors.Lost), count,
                    CancellationToken.None).ConfigureAwait(false);
        }, request);
    }

    /// <summary>
    /// Whether the messages are still this worker's, and keeps them so until the session's transaction ends: a worker that
    /// takes them over waits for the lock.
    /// </summary>
    public async ValueTask HoldAsync(IServiceProvider services, WorkerLease lease, IReadOnlyList<MessageRow> messages, CancellationToken ct) {
        var held = await services.GetRequiredService<ISqlSession>().QueryValuesAsync<int>(
                $"""
                 SELECT attempt FROM {tables.M} WHERE id {sql.In(MessageEndings.Ids(messages))} AND worker_id = {lease.Id} AND state = 'running'{sql.KeyShare}
                 """, ct)
            .ConfigureAwait(false);
        if (_crashed || held.Count != messages.Count) throw new MessagesTakenOverException();
    }

    /// <summary>
    /// What <see cref="HoldAsync"/> asks for one message, as a condition for a statement of a layer (<see cref="MessageHold"/>).
    /// </summary>
    /// <param name="lease">The registration the message was claimed under.</param>
    /// <param name="message">The message as it was claimed.</param>
    /// <param name="keep">Whether the message is kept until the transaction of the statement ends.</param>
    public SqlStatement IsHeld(WorkerLease lease, MessageRow message, bool keep) {
        if (_crashed) return SqlStatement.Verbatim("1 = 0");

        return new SqlStatement(
            $"""
             EXISTS (SELECT 1 FROM {tables.M}
                     WHERE id = {message.Id} AND worker_id = {lease.Id} AND state = 'running' AND attempt = {message.Attempt}{(keep ? sql.KeyShare : SqlStatement.Empty)})
             """);
    }

    /// <summary>
    /// Lets messages wait whose end could not be written, with their attempt used. This worker lives and renews its lease, so
    /// nobody else would ever take them: it goes on until the write succeeds or they belong to another node.
    /// </summary>
    public async Task ReleaseAsync(WorkerLease lease, QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> messages, CancellationToken stopping) {
        while (!lease.Lost.IsCancellationRequested) {
            try {
                if (!queue.RunsAgainWhenLost) {
                    await LoseAsync(lease, queue, messages, "The end of the message could not be recorded.").ConfigureAwait(false);
                    return;
                }

                await InTransactionAsync(async (services, count) => {
                    var endings = Endings;
                    await endings.CancelRequestedAsync(services, MessageHolder.Worker(lease.Id), messages, count, CancellationToken.None)
                        .ConfigureAwait(false);
                    await endings.SupersedeAsync(services, MessageHolder.Worker(lease.Id), messages, count, CancellationToken.None)
                        .ConfigureAwait(false);
                    await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                            $"""
                             UPDATE {tables.M}
                             SET state = 'waiting', worker_id = NULL, due_on_utc = {time.GetUtcNow() + Options.RetryDelay(Math.Max(1, messages[0].Attempt - messages[0].Losses))}{endings.Renamed(messages)}
                             WHERE id {sql.In(MessageEndings.Ids(messages))} AND worker_id = {lease.Id} AND state = 'running'
                             """, CancellationToken.None)
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) {
                logger.LogWarning(ex, "{Count} message(s) could not be released; trying again.", messages.Count);
                // A stopping host leaves them to its lease, which ends with it.
                if (stopping.IsCancellationRequested) return;
                await Task.Delay(Options.PollingInterval, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>Lets <see cref="Cancel"/> stop the call of a message until the answer is disposed.</summary>
    public Cancellable MayCancel(Guid message, CancellationTokenSource call) {
        _cancellable[message] = call;
        return new Cancellable(this, message, call);
    }

    /// <summary>Stops the call of a message that runs here.</summary>
    public bool Cancel(Guid message) {
        if (!_cancellable.TryGetValue(message, out var call)) return false;

        try {
            call.Cancel();
        }
        catch (ObjectDisposedException) {
            return false; // The call has just ended.
        }

        return true;
    }

    internal readonly struct Cancellable(QueueStoreWorker store, Guid message, CancellationTokenSource call) : IDisposable {
        public void Dispose() {
            store?._cancellable.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(message, call));
        }
    }

    // A hint may be lost, or come before the call began.
    private async Task CancelMissedAsync(WorkerLease lease) {
        if (_cancellable.IsEmpty) return;

        await using var scope = scopes.CreateAsyncScope();
        foreach (var message in await SessionOf(scope).QueryValuesAsync<Guid>(
                         $"SELECT id FROM {tables.M} WHERE worker_id = {lease.Id} AND state = 'running' AND cancel_requested", CancellationToken.None)
                     .ConfigureAwait(false))
            Cancel(message);
    }

    private Task InTransactionAsync(Func<IServiceProvider, MessageTally, ValueTask> write, object? request = null) {
        return sql.IsPostgreSql ? CommitAsync(write, request) : InTurnAsync(write, request);
    }

    private async Task InTurnAsync(Func<IServiceProvider, MessageTally, ValueTask> write, object? request) {
        await _writer.WaitAsync().ConfigureAwait(false);
        try {
            await CommitAsync(write, request).ConfigureAwait(false);
        }
        finally {
            _writer.Release();
        }
    }

    private async Task CommitAsync(Func<IServiceProvider, MessageTally, ValueTask> write, object? request) {
        if (_crashed) return;

        for (var round = 1;; round++)
            try {
                var count = new MessageTally(request);
                await using var scope = scopes.CreateAsyncScope();
                await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, CancellationToken.None).ConfigureAwait(false);
                await RenewAlongAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), CancellationToken.None).ConfigureAwait(false);
                await write(scope.ServiceProvider, count).ConfigureAwait(false);
                await unit.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                count.Record();
                return;
            }
            catch (Exception ex) when (round < 3 && StoreDialect.IsUniqueViolation(ex)) {
                // A message of the key was sent meanwhile; the next round sees it.
            }
            catch (Exception ex) when (!_ended.IsCancellationRequested && StoreDialect.IsBusy(ex, classifiers)) {
                // The driver waited already. What a handler did is done, so its end is written however long that takes.
                logger.LogDebug(ex, "The queue waited for a busy database; trying again.");
                round = 0;
            }
    }

    private static ISqlSession SessionOf(AsyncServiceScope scope) {
        return scope.ServiceProvider.GetRequiredService<ISqlSession>();
    }

    // ---- The lease --------------------------------------------------------------------------------

    /// <summary>Registers this node in the store, unless it is, and renews its lease from then on.</summary>
    public async Task RegisterAsync(CancellationToken ct) {
        if (_lease is not null) return;

        _lease = await NewLeaseAsync(ct).ConfigureAwait(false);
        _renewing = OwnFlow.Start(this, static store => store.RenewAsync(store._ended.Token));
        if (!sql.IsPostgreSql) {
            _turns = new WriterTurns(scopes, tables.W, () => Lease.Id, () => Options.LeaseDuration, () => _held.Count, () => hints.WakeOwn(key), logger);
            _watching = OwnFlow.Start(this, static store => store._turns!.WatchAsync(store._ended.Token));
        }

        _tending = OwnFlow.Start(this, static store => store.TendAsync(store._ended.Token));
        _keepingUp = OwnFlow.Start(this, static store => store.KeepUpAsync(store._ended.Token));
    }

    private async Task<WorkerLease> NewLeaseAsync(CancellationToken ct) {
        var lease = new WorkerLease(sql.IsPostgreSql);
        var asked = Stopwatch.GetTimestamp();
        await using var scope = scopes.CreateAsyncScope();
        await sql.WriteLeaseAsync(scope.ServiceProvider, () => new SqlStatement(
                $"""
                 INSERT INTO {tables.W} (id, node, lease_until)
                 VALUES ({lease.Id}, {Environment.MachineName}, {sql.LeaseClock(Options.LeaseDuration)})
                 """), ct)
            .ConfigureAwait(false);
        lease.Renewed(Options.LeaseDuration, asked);
        return lease;
    }

    // On SQLite the handlers of this node may keep the file from its own renewal too (see WriterTurns). So whatever this worker
    // writes there renews the lease as well, in the same transaction. PostgreSQL's renewal waits for no one.
    private async ValueTask RenewAlongAsync(ISqlStatementSession on, CancellationToken ct) {
        if (sql.IsPostgreSql || _crashed || _lease is not { } lease) return;

        await on.ExecuteAsync($"UPDATE {tables.W} SET lease_until = {sql.LeaseClock(Options.LeaseDuration)} WHERE id = {lease.Id}", ct)
            .ConfigureAwait(false);
    }

    // It goes on while the runs of a stopping host end, so their messages stay theirs.
    private async Task RenewAsync(CancellationToken ended) {
        while (true) {
            await Task.Delay(RenewalInterval, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ended.IsCancellationRequested) return;

            var lease = Lease;
            // With nothing in hand every third round is enough. The lease goes on all the same, because another process that comes sees
            // this one by it, and this one the other in the answer.
            if (Rests && _held.IsEmpty && lease.CanWait(RenewalInterval)) continue;

            try {
                var asked = Stopwatch.GetTimestamp();
                var renewed = false;
                // One whose runs have stopped is not renewed: its messages would stay with it and nobody would run them.
                if (!lease.Lost.IsCancellationRequested) {
                    await using var scope = scopes.CreateAsyncScope();
                    renewed = sql.IsPostgreSql && !hints.HasSeveralNodes
                        ? await RenewAndLookAroundAsync(SessionOf(scope), lease).ConfigureAwait(false)
                        : await sql.WriteLeaseAsync(scope.ServiceProvider, () => new SqlStatement(
                                $"UPDATE {tables.W} SET lease_until = {sql.LeaseClock(Options.LeaseDuration)} WHERE id = {lease.Id}"), CancellationToken.None)
                            .ConfigureAwait(false) > 0;
                }

                if (renewed) lease.Renewed(Options.LeaseDuration, asked);
                else await StartAnewAsync(lease).ConfigureAwait(false);

                if (renewed) await CancelMissedAsync(lease).ConfigureAwait(false);
            }
            catch (Exception ex) when (StoreDialect.IsBusy(ex, classifiers)) {
                logger.LogDebug(ex, "The renewal of the queue's lease waited for a busy database.");
            }
            catch (Exception ex) {
                logger.LogWarning(ex, "The queue's lease could not be renewed.");
            }
        }
    }

    // The renewal of a node that may be the only one: in the same statement it learns whether it is, and whether it has messages in
    // the database that it does not know of.
    private async Task<bool> RenewAndLookAroundAsync(ISqlSession session, WorkerLease lease) {
        var answer = (await session.QueryAsync<RenewalRow>(
                $"""
                 WITH me AS (
                     UPDATE {tables.W} SET lease_until = {sql.LeaseClock(Options.LeaseDuration)} WHERE id = {lease.Id} RETURNING id)
                 SELECT EXISTS (SELECT 1 FROM me) AS renewed,
                        EXISTS (SELECT 1 FROM {tables.W} w WHERE w.id <> {lease.Id}) AS others,
                        (SELECT count(*) FROM {tables.M} m WHERE m.worker_id = {lease.Id} AND m.state = 'running') AS running
                 """, CancellationToken.None)
            .ConfigureAwait(false))[0];
        // A claim that is on its way looks the same; the rounds that give messages back tell the two apart.
        if (answer.Running > _held.Count) _mayHaveUnknown = true;
        _alone = answer is { Renewed: true, Others: false };
        return answer.Renewed;
    }

    // What a node does for the others. Not in the loop that renews: a command that holds a message would cost this node its lease.
    private async Task TendAsync(CancellationToken ended) {
        // The first round does everything, so a node says at its start what waits for no one.
        long? repaired = null;
        long? warned = null;
        while (true) {
            await Task.Delay(RenewalInterval, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ended.IsCancellationRequested) return;

            try {
                var rests = Rests;
                if (!rests) await TakeOverAsync().ConfigureAwait(false);
                if (!rests || _mayHaveUnknown) await GiveBackWithoutRunAsync().ConfigureAwait(false);
                if (repaired is { } last && Stopwatch.GetElapsedTime(last) < MessageOrder.RepairInterval) continue;

                if (await FreeBlockedAsync().ConfigureAwait(false) > 0) hints.WakeOwn(key);
                if (!rests || warned is not { } said || Stopwatch.GetElapsedTime(said) >= UnhurriedWhileResting) {
                    await WarnOfOldTransactionAsync(OldTransaction).ConfigureAwait(false);
                    await WarnOfUnconsumedAsync(Overdue).ConfigureAwait(false);
                    warned = Stopwatch.GetTimestamp();
                }

                repaired = Stopwatch.GetTimestamp();
            }
            catch (Exception ex) when (StoreDialect.IsBusy(ex, classifiers)) {
                logger.LogDebug(ex, "The queue's care for lost workers waited for a busy database.");
            }
            catch (Exception ex) {
                logger.LogWarning(ex, "The messages of lost workers could not be taken over; the next round tries again.");
            }
        }
    }

    private async Task StartAnewAsync(WorkerLease lost) {
        if (_held.IsEmpty) logger.LogDebug("This node's lease ended while it ran nothing; it starts anew.");
        else logger.LogWarning("This node's lease on its messages ended, so other nodes take them over; it starts anew.");
        _alone = false;
        lost.Lose();
        _lease = await NewLeaseAsync(CancellationToken.None).ConfigureAwait(false);
        hints.WakeOwn(key);
    }

    /// <summary>
    /// Takes the messages of the workers whose lease ended: they wait again as suspects, or are dead. One that an open
    /// command holds stays for the next round.
    /// </summary>
    public async Task TakeOverAsync() {
        try {
            await TakeOverAsync(null).ConfigureAwait(false);
        }
        catch (Exception ex) when (!StoreDialect.IsBusy(ex, classifiers)) {
            // One of them held them all up: it waited for a command, or its layer threw. Each by itself, so the others go on.
            logger.LogDebug(ex, "The messages of lost workers could not be taken over together; trying one by one.");
            await TakeOverOneByOneAsync().ConfigureAwait(false);
        }
    }

    private async Task TakeOverOneByOneAsync() {
        List<Guid> lost;
        await using (var scope = scopes.CreateAsyncScope())
            lost = await SessionOf(scope).QueryValuesAsync<Guid>(
                    $"""
                     SELECT m.id FROM {tables.M} m JOIN {tables.W} w ON w.id = m.worker_id
                     WHERE m.state = 'running' AND w.lease_until < {sql.LeaseClock(TimeSpan.Zero)}
                     """, CancellationToken.None)
                .ConfigureAwait(false);
        var ids = lost.ToArray();
        // In no order: the ones that cannot be taken may use up the time of a round, and would again.
        Random.Shared.Shuffle(ids);
        var started = Stopwatch.GetTimestamp();
        Exception? failure = null;
        foreach (var id in ids) {
            if (Stopwatch.GetElapsedTime(started) > Options.LeaseDuration) break;

            try {
                await TakeOverAsync(id).ConfigureAwait(false);
            }
            catch (Exception ex) when (sql.IsLockTimeout(ex)) {
                logger.LogDebug(ex, "The message {MessageId} of a lost worker is held by an open command; the next round tries again.", id);
            }
            catch (Exception ex) {
                failure = ex;
            }
        }

        if (failure is not null)
            logger.LogWarning(failure, "Messages of lost workers could not be taken over; the next round tries again.");
    }

    private Task TakeOverAsync(Guid? only) {
        return InTransactionAsync(async (services, count) => {
            var session = services.GetRequiredService<ISqlSession>();
            var gone = await session.QueryValuesAsync<Guid>(
                    $"SELECT id FROM {tables.W} WHERE lease_until < {sql.LeaseClock(TimeSpan.Zero)}{sql.SkipLocked}", CancellationToken.None)
                .ConfigureAwait(false);
            if (!sql.IsPostgreSql) gone = _turns is null ? [] : [.. _turns.StillGone(gone)];
            if (gone.Count == 0) return;

            // What a layer writes for a lost message may meet an open command too, as an enqueue that holds the newer one of a key.
            if (sql.IsPostgreSql)
                await session.ExecuteAsync($"SELECT set_config('lock_timeout', {LockWait}, true)", CancellationToken.None).ConfigureAwait(false);
            var one = only is { } id ? new SqlStatement($" AND id = {id}") : SqlStatement.Empty;
            var messages = await session.QueryAsync<MessageRow>(
                    $"SELECT * FROM {tables.M} WHERE worker_id {sql.In(gone)} AND state = 'running'{one}{sql.SkipLocked}", CancellationToken.None)
                .ConfigureAwait(false);
            await Endings.LoseAsync(services, messages,
                AppError.Internal("The process that ran the message died or lost its lease.", QueueErrors.Lost), count, CancellationToken.None)
                .ConfigureAwait(false);

            // One whose messages are not all taken stays, or nobody would find them.
            await session.ExecuteAsync(
                    $"""
                     DELETE FROM {tables.W} WHERE id {sql.In(gone)}
                       AND NOT EXISTS (SELECT 1 FROM {tables.M} m WHERE m.worker_id = {tables.W}.id AND m.state = 'running')
                     """, CancellationToken.None)
                .ConfigureAwait(false);
            if (messages.Count > 0) logger.LogWarning("Took over {Count} message(s) of lost workers.", messages.Count);
        });
    }

    /// <summary>
    /// Lets messages wait again that this worker has in the database but never got: the answer of their claim was lost, and
    /// since the worker lives, nobody else would take them. Seen in two rounds, as a claim may be on its way.
    /// </summary>
    internal async Task GiveBackWithoutRunAsync() {
        var lease = Lease;
        List<MessageRow> without;
        await using (var scope = scopes.CreateAsyncScope())
            without = [
                .. (await SessionOf(scope).QueryAsync<MessageRow>(
                        $"SELECT * FROM {tables.M} WHERE worker_id = {lease.Id} AND state = 'running'", CancellationToken.None)
                    .ConfigureAwait(false)).Where(row => !_held.ContainsKey(row.Id))
            ];
        var again = without.Where(row => _withoutRun.Contains(row.Id)).ToArray();
        _withoutRun = [.. without.Select(static row => row.Id)];
        _mayHaveUnknown = without.Count > 0;
        foreach (var consumer in again.GroupBy(row => Endings.NameOf(row.Name)))
            await GiveBackAsync(lease, [.. consumer], TimeSpan.Zero, null).ConfigureAwait(false);
        if (again.Length > 0) {
            logger.LogWarning("{Count} message(s) were claimed without this node getting to know; they wait again.", again.Length);
            hints.WakeOwn(key);
        }
    }

    // Apart from the care for lost workers, whose rounds follow the lease and may last as long as one.
    private async Task KeepUpAsync(CancellationToken ended) {
        long? forgotten = null;
        while (true) {
            await Task.Delay(UpkeepInterval, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ended.IsCancellationRequested) return;
            if (Rests && !NextOver.IsTime) continue;

            try {
                // The next message of a key may start now.
                if (await EndOverAsync().ConfigureAwait(false) > 0) hints.WakeOwn(key);
                if (Rests && forgotten is { } last && Stopwatch.GetElapsedTime(last) < UnhurriedWhileResting) continue;

                await ForgetHoldsAsync().ConfigureAwait(false);
                forgotten = Stopwatch.GetTimestamp();
            }
            catch (Exception ex) when (StoreDialect.IsBusy(ex, classifiers)) {
                logger.LogDebug(ex, "The queue's search for expired messages waited for a busy database.");
            }
            catch (Exception ex) {
                logger.LogWarning(ex, "The messages that expired could not be ended; the next round tries again.");
            }
        }
    }

    /// <summary>
    /// Ends the messages that expired, and takes back those whose time with a consumer outside is over, until none is left or the
    /// time of a round is up. It waits for nobody: what another transaction holds stays for the next round.
    /// </summary>
    /// <returns>How many ended or wait again.</returns>
    public async Task<int> EndOverAsync() {
        if (_known.Count == 0) return 0;

        try {
            return await EndWhatIsOverAsync().ConfigureAwait(false);
        }
        catch {
            NextOver.Now();
            throw;
        }
    }

    private async Task<int> EndWhatIsOverAsync() {
        var started = Stopwatch.GetTimestamp();
        var ended = 0;
        Exception? failure = null;
        while (true) {
            var over = await OverAsync().ConfigureAwait(false);
            var before = ended;
            foreach (var ids in over.Chunk(EndedAtOnce)) {
                if (_ended.IsCancellationRequested || Yields || Stopwatch.GetElapsedTime(started) > UpkeepInterval) break;

                try {
                    ended += await EndOverAsync(ids).ConfigureAwait(false);
                }
                catch (Exception ex) when (!StoreDialect.IsBusy(ex, classifiers)) {
                    // One of them held the others up: its layer waited for a command, or threw. Each by itself, so the others go on.
                    logger.LogDebug(ex, "Expired messages could not be ended together; trying one by one.");
                    foreach (var id in ids)
                        try {
                            ended += await EndOverAsync([id]).ConfigureAwait(false);
                        }
                        catch (Exception one) when (sql.IsLockTimeout(one)) {
                            logger.LogDebug(one, "The expired message {MessageId} is held by an open command; the next round tries again.", id);
                        }
                        catch (Exception one) {
                            failure = one;
                        }
                }
            }

            if (over.Count < OverPerLook || ended == before || _ended.IsCancellationRequested || Yields
                || Stopwatch.GetElapsedTime(started) > UpkeepInterval) break;
        }

        if (failure is not null) {
            logger.LogWarning(failure, "Messages that expired could not be ended; the next round tries again.");
            // It may have reached the database all the same, and then the next message of a key may start.
            hints.WakeOwn(key);
        }

        return ended;
    }

    // What is over now. A worker that rests asks with it when the next one will be.
    private async Task<List<Guid>> OverAsync() {
        var now = time.GetUtcNow();
        var over = new SqlStatement(
            $"""
             SELECT id FROM (
                 SELECT m.id FROM {tables.M} m WHERE {MessageEndings.IsTakenTooLong(now)} AND m.name {sql.In(_known)}
                 UNION ALL
                 SELECT m.id FROM {tables.M} m WHERE {MessageEndings.HasExpired(now)} AND m.name {sql.In(_known)}) o
             LIMIT {OverPerLook}
             """);
        await using var scope = scopes.CreateAsyncScope();
        if (!Rests) {
            NextOver.Now();
            return await SessionOf(scope).QueryValuesAsync<Guid>($"{over}", CancellationToken.None).ConfigureAwait(false);
        }

        NextOver.Begin();
        var rows = await SessionOf(scope).QueryAsync<OverRow>(
                $"""
                 SELECT id, CAST(NULL AS timestamp with time zone) AS next_on_utc FROM ({over}) found
                 UNION ALL
                 SELECT NULL, least(
                     (SELECT min(m.taken_until) FROM {tables.M} m WHERE m.taken_by IS NOT NULL AND m.taken_until > {now} AND m.name {sql.In(_known)}),
                     (SELECT min(m.expires_on_utc) FROM {tables.M} m
                      WHERE m.state IN ('waiting', 'blocked') AND m.expires_on_utc > {now} AND m.name {sql.In(_known)}))
                 """, CancellationToken.None)
            .ConfigureAwait(false);
        List<Guid> found = [.. rows.Where(static row => row.Id is not null).Select(static row => row.Id!.Value)];
        // What another transaction holds stays for the next round.
        if (found.Count > 0) NextOver.Now();
        foreach (var row in rows)
            if (row.NextOnUtc is { } at) NextOver.At(at);
        return found;
    }

    private async Task<int> EndOverAsync(Guid[] ids) {
        var ended = 0;
        await InTransactionAsync(async (services, count) => {
            // What a layer writes for its message may meet an open command, which must never have to wait for this.
            if (sql.IsPostgreSql)
                await services.GetRequiredService<ISqlSession>()
                    .ExecuteAsync($"SELECT set_config('lock_timeout', {LockWait}, true)", CancellationToken.None).ConfigureAwait(false);
            ended = await Endings.EndOverAsync(services, new SqlStatement($"m.id {sql.In(ids)}"), ids.Length, count, CancellationToken.None)
                .ConfigureAwait(false);
        }).ConfigureAwait(false);
        return ended;
    }

    /// <summary>Deletes the holds of keys that are over, and answers how many.</summary>
    internal async Task<int> ForgetHoldsAsync() {
        var over = new SqlStatement($"held_until <= {time.GetUtcNow()}");
        await using (var scope = scopes.CreateAsyncScope())
            // Asked first, since a DELETE on SQLite takes the file's one writer also when it finds nothing.
            if (!await SessionOf(scope).QueryValueAsync<bool>($"SELECT EXISTS (SELECT 1 FROM {tables.K} WHERE {over})", CancellationToken.None)
                    .ConfigureAwait(false))
                return 0;

        var forgotten = 0;
        // One that a handler is making longer in this moment stays: it is locked, and not waited for.
        await InTransactionAsync(async (services, _) => forgotten = await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"""
                 DELETE FROM {tables.K} WHERE (queue, key) IN (SELECT queue, key FROM {tables.K} WHERE {over}{sql.SkipLocked})
                 """, CancellationToken.None)
            .ConfigureAwait(false)).ConfigureAwait(false);
        return forgotten;
    }

    /// <summary>A transaction above read committed ended or sent a message in order: the next poll looks for one it left blocked.</summary>
    public void OrderMissed() {
        Volatile.Write(ref _orderMissed, 1);
    }

    public async Task FreeMissedAsync() {
        if (Interlocked.Exchange(ref _orderMissed, 0) == 1) await FreeBlockedAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Logs the oldest transaction that has been open for longer than <paramref name="age"/>, once: while it is, no message
    /// that ended is cleaned up, and every claim reads past all of them.
    /// </summary>
    internal async Task WarnOfOldTransactionAsync(TimeSpan age) {
        if (!sql.IsPostgreSql) return;

        await using var scope = scopes.CreateAsyncScope();
        // Another user's sessions show no start unless this one may read all statistics; those are left out.
        var oldest = await SessionOf(scope).QueryFirstOrDefaultAsync<OpenTransaction>(
                $"""
                 SELECT pid, application_name, state, xact_start AS started_on_utc FROM pg_stat_activity
                 WHERE datname = current_database() AND backend_type = 'client backend' AND pid <> pg_backend_pid()
                   AND (backend_xmin IS NOT NULL OR backend_xid IS NOT NULL) AND xact_start < clock_timestamp() - {age}
                 ORDER BY xact_start LIMIT 1
                 """, CancellationToken.None)
            .ConfigureAwait(false);
        if (oldest is null || oldest == _oldTransaction) return;

        _oldTransaction = oldest;
        logger.LogWarning(
            "A transaction of the database session {Pid} ('{Application}', {State}) is open since {StartedAt}. While it is, PostgreSQL cannot "
            + "remove the messages that ended, and the queues get slower. End it, or keep long reads off this database.",
            oldest.Pid, oldest.ApplicationName, oldest.State, oldest.StartedOnUtc);
    }

    /// <summary>
    /// Logs the names this application has no consumer of whose messages are due for longer than <paramref name="overdue"/>,
    /// once for the same names: nobody would notice a message whose name was changed without an alias. One of a paused or
    /// held queue waits for a reason.
    /// </summary>
    internal async Task WarnOfUnconsumedAsync(TimeSpan overdue) {
        var now = time.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var names = await SessionOf(scope).QueryValuesAsync<string>(
                $"""
                 SELECT DISTINCT m.name FROM {tables.M} m
                 WHERE m.state = 'waiting' AND m.due_on_utc < {now - overdue} AND NOT (m.name {sql.In(_known)})
                   AND {MessageEndings.IsOpen(tables, SqlStatement.Verbatim("m.queue"), now)}
                 ORDER BY m.name LIMIT 20
                 """, CancellationToken.None)
            .ConfigureAwait(false);
        var unconsumed = string.Join(", ", names);
        if (unconsumed == (_unconsumed ?? "")) return;

        _unconsumed = unconsumed;
        if (names.Count > 0)
            logger.LogWarning(
                "Messages of names this application has no handler of are overdue and wait untouched: {Names}. Deploy the version that "
                + "handles them, switch its module on, or list a renamed queue's former name in its Aliases.", unconsumed);
    }

    /// <summary>Lets messages wait that are blocked although none is before them, and counts them.</summary>
    public async Task<int> FreeBlockedAsync() {
        await using var scope = scopes.CreateAsyncScope();
        return await MessageOrder.FreeBlockedAsync(SessionOf(scope), sql, tables, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The one of <paramref name="queues"/> whose message is due first, or <see langword="null"/>.</summary>
    public async Task<string?> FirstDueAsync(IReadOnlyList<string> queues, IReadOnlyCollection<string> roles, CancellationToken ct) {
        var now = time.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        return await SessionOf(scope).QueryValueOrDefaultAsync<string?>(
                $"""
                 SELECT m.queue FROM {tables.M} m
                 WHERE m.queue {sql.In(queues)} AND m.state = 'waiting' AND m.due_on_utc <= {now} AND {MessageEndings.MayBegin(now)}
                   AND m.name {sql.In(_names)}{RoleIsHeld(roles)}{KeyIsOpen(queues, now)}
                 ORDER BY m.due_on_utc, m.id LIMIT 1
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The waiting messages by queue, for the metrics.</summary>
    public async Task<List<StateCount>> CountWaitingAsync(CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        return await SessionOf(scope).QueryAsync<StateCount>(
                $"SELECT queue, state, count(*) AS messages, NULL AS oldest_due FROM {tables.M} WHERE state = 'waiting' GROUP BY queue, state", ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// As when the process is gone, for tests of the takeover: the lease ends by itself, and no message ends here any more.
    /// </summary>
    public void Crash() {
        _crashed = true;
        _ended.Cancel();
    }

    /// <summary>Whether one writer keeps every other out of the store, as on SQLite.</summary>
    public bool HasOneWriter => !sql.IsPostgreSql;

    /// <summary>Ends the lease once no message runs any more.</summary>
    public async Task UnregisterAsync() {
        await _ended.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_renewing, _tending, _watching, _keepingUp).ConfigureAwait(false);
        if (_lease is not { } lease) return;

        await using var scope = scopes.CreateAsyncScope();
        await SessionOf(scope).ExecuteAsync(
                $"""
                 DELETE FROM {tables.W} WHERE id = {lease.Id}
                   AND NOT EXISTS (SELECT 1 FROM {tables.M} WHERE worker_id = {lease.Id} AND state = 'running')
                 """, CancellationToken.None)
            .ConfigureAwait(false);
        _lease = null;
    }
}

/// <summary>The messages of a run belong to another worker: the handler's transaction rolls back.</summary>
internal sealed class MessagesTakenOverException() : Exception("The messages belong to another worker.");
