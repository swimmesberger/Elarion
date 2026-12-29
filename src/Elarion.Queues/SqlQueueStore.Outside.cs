using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Queues;

// Consumers outside the application (ADR-0291). A message one has is running, with its name in taken_by and no worker, so the order
// of a key, the counts and a cancel see it as any other that runs, and no statement of a worker touches it.
internal sealed partial class SqlQueueStore {
    // How much of what is over one take ends: the rest is the worker's.
    private const int OverPerTake = 100;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TakenMessage>> TakeAsync(string name, string takenBy, TakeOptions options, CancellationToken ct = default) {
        return [.. (await TakeRowsAsync(name, takenBy, options, ct).ConfigureAwait(false)).Select(static row => row.ToTaken())];
    }

    internal async ValueTask<List<MessageRow>> TakeRowsAsync(string name, string takenBy, TakeOptions take, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(takenBy);
        ArgumentNullException.ThrowIfNull(take);
        ArgumentOutOfRangeException.ThrowIfLessThan(take.Max, 1, nameof(take));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(take.For, TimeSpan.Zero, nameof(take));
        if (catalog.Find(name) is not { Outside: true } consumer)
            throw new InvalidOperationException(
                $"This host composes no consumer of '{name}' that is outside the application, so nobody can take its messages here. Mark the "
                + "message with [ConsumedOutside], or register a descriptor with Outside = true, in a module this host composes.");

        await using var store = QueueStoreCall.Open(services);
        await using var alone = await OwnUnitAsync(store, ct).ConfigureAwait(false);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var committed = store.Services.GetRequiredService<QueueCommitted>();
        var which = new SqlStatement($"m.name {sql.In(NamesOf(name))}{TenantLabel.Matches(store.Tenant)}");
        if (take.Key is { } key) which += new SqlStatement($" AND m.key = {key.Text}");

        var now = time.GetUtcNow();
        // One message of an ordered key can run. If the claim finds it, nothing before it is over, so there is nothing to end first.
        var taken = consumer.InOrder && take.Key is not null ? await ClaimAsync(ct).ConfigureAwait(false) : [];
        if (taken.Count == 0) {
            // A message that waits again meets the unique index of the waiting ones and may have to wait for a send, which in turn may
            // wait for the message of another key that this statement holds. So only a look at one key takes such a message back.
            var over = consumer.OneWaiting != OneWaiting.No && take.Key is null
                ? which + SqlStatement.Verbatim(" AND m.taken_by IS NULL")
                : which;
            var count = new MessageTally();
            // A newer message of a key of which one waits may come from another send in this moment; the worker's next round decides it.
            var ended = await TryUniqueAsync(store.Session, async token => {
                count.Forget();
                await EndingsOf(store, sql).EndOverAsync(store.Services, over, OverPerTake, count, token).ConfigureAwait(false);
            }, ct, onlyIfOpen: consumer.OneWaiting != OneWaiting.No).ConfigureAwait(false);
            if (ended) committed.Measured(count.Record);
            // Above read committed the statement may not see that another message of the key was taken meanwhile; the index does.
            await TryUniqueAsync(store.Session, async token => taken = await ClaimAsync(token).ConfigureAwait(false), ct,
                onlyIfOpen: consumer.ExclusiveKeys && sql.MayMissOrder(store.Session.CurrentTransaction)).ConfigureAwait(false);
        }

        taken.Sort(static (a, b) => a.DueOnUtc != b.DueOnUtc ? a.DueOnUtc.CompareTo(b.DueOnUtc) : a.Id.CompareTo(b.Id));
        if (taken.Count > 0) {
            committed.Coming(store.Key, null, now + take.For);
            committed.Measured(() => {
                foreach (var queue in taken.GroupBy(static row => row.Queue)) QueueTelemetry.RecordStarted([.. queue], now);
            });
        }

        if (consumer.InOrder && sql.MayMissOrder(store.Session.CurrentTransaction)) committed.OrderMissed(store.Key);
        if (alone is not null) await alone.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return taken;

        Task<List<MessageRow>> ClaimAsync(CancellationToken token) {
            var queues = QueueCatalog.QueuesOf(consumer);
            var queue = queues.Count == 1 ? new SqlStatement($"{queues[0]}") : SqlStatement.Verbatim("m.queue");
            var inQueue = queues.Count == 1 ? new SqlStatement($"m.queue = {queues[0]}") : new SqlStatement($"m.queue {sql.In(queues)}");
            var keyIsOpen = QueueCatalog.HasKeys(consumer) ? new SqlStatement($" AND {MessageEndings.KeyIsOpen(store.Tables, now)}") : SqlStatement.Empty;
            var due = new SqlStatement(
                $"""
                 {inQueue} AND {which} AND m.state = 'waiting' AND m.due_on_utc <= {now} AND {MessageEndings.MayBegin(now)}
                       AND {MessageEndings.IsOpen(store.Tables, queue, now)}{keyIsOpen}
                 """);
            return consumer.ExclusiveKeys
                ? TakeByKeyAsync(store, sql, due, takenBy, take, now, token)
                : TakeDueAsync(store, sql, due, takenBy, take, now, token);
        }
    }

    // Those that were lost before the others, as a worker starts them, and each kind by the index it is in.
    private static Task<List<MessageRow>> TakeDueAsync(QueueStoreCall store, StoreDialect sql, SqlStatement due, string takenBy,
        TakeOptions take, DateTimeOffset now, CancellationToken ct) {
        return store.Session.QueryAsync<MessageRow>(
            $"""
             WITH lost AS MATERIALIZED (
                 SELECT m.id FROM {store.Tables.M} m WHERE {due} AND m.losses > 0
                 ORDER BY m.due_on_utc, m.id LIMIT {take.Max}{sql.SkipLockedOfM}),
             fresh AS MATERIALIZED (
                 SELECT m.id FROM {store.Tables.M} m WHERE {due} AND m.losses = 0
                 ORDER BY m.due_on_utc, m.id LIMIT (SELECT {take.Max} - count(*) FROM lost){sql.SkipLockedOfM})
             UPDATE {store.Tables.M} SET {TakenFrom(takenBy, take, now)}
             WHERE id IN (SELECT id FROM lost UNION ALL SELECT id FROM fresh)
             RETURNING *
             """, ct);
    }

    // As a worker claims messages whose keys have no order (QueueStoreWorker.TakeByKeyAsync), under the same locks: first the keys,
    // then a statement with a snapshot of its own that looks which of them run.
    private static async Task<List<MessageRow>> TakeByKeyAsync(QueueStoreCall store, StoreDialect sql, SqlStatement due, string takenBy,
        TakeOptions take, DateTimeOffset now, CancellationToken ct) {
        // More than are asked for, since only one message of a key can be taken.
        var window = Math.Max(take.Max, Math.Min(take.Max * 4L, 1000));
        var free = new SqlStatement($"NOT EXISTS (SELECT 1 FROM {store.Tables.M} r WHERE r.key = m.key AND r.state = 'running')");
        var candidates = await store.Session.QueryAsync<Candidate>(
                $"""
                 WITH lost AS MATERIALIZED (
                     SELECT m.id, m.key, m.due_on_utc FROM {store.Tables.M} m WHERE {due} AND m.losses > 0 AND {free}
                     ORDER BY m.due_on_utc, m.id LIMIT {window}{sql.SkipLockedOfM}),
                 fresh AS MATERIALIZED (
                     SELECT m.id, m.key, m.due_on_utc FROM {store.Tables.M} m WHERE {due} AND m.losses = 0 AND {free}
                     ORDER BY m.due_on_utc, m.id LIMIT (SELECT {window} - count(*) FROM lost){sql.SkipLockedOfM})
                 SELECT id, key FROM (SELECT 0 AS kind, * FROM lost UNION ALL SELECT 1 AS kind, * FROM fresh) due
                 WHERE {QueueStoreWorker.KeyIsFree(sql)} ORDER BY kind, due_on_utc, id
                 """, ct)
            .ConfigureAwait(false);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var ids = candidates.Where(candidate => candidate.Key is null || keys.Add(candidate.Key)).Take(take.Max)
            .Select(static candidate => candidate.Id).ToArray();
        if (ids.Length == 0) return [];

        return await store.Session.QueryAsync<MessageRow>(
                $"UPDATE {store.Tables.M} AS m SET {TakenFrom(takenBy, take, now)} WHERE m.id {sql.In(ids)} AND {free} RETURNING *", ct)
            .ConfigureAwait(false);
    }

    private static SqlStatement TakenFrom(string takenBy, TakeOptions take, DateTimeOffset now) {
        return new SqlStatement(
            $"state = 'running', taken_by = {takenBy}, taken_until = {now + take.For}, attempt = attempt + 1, started_on_utc = {now}");
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TakenMessage>> ListTakenAsync(string name, string takenBy, string? key = null,
        CancellationToken ct = default) {
        return [.. (await ListTakenRowsAsync(name, takenBy, key, ct).ConfigureAwait(false)).Select(static row => row.ToTaken())];
    }

    internal async ValueTask<List<MessageRow>> ListTakenRowsAsync(string name, string takenBy, string? key, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(takenBy);
        await using var store = QueueStoreCall.Open(services);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var ofKey = key is null ? SqlStatement.Empty : new SqlStatement($" AND key = {key}");
        return await store.Session.QueryAsync<MessageRow>(
                $"""
                 SELECT * FROM {store.Tables.M}
                 WHERE taken_by = {takenBy} AND name {sql.In(NamesOf(name))}{ofKey}{TenantLabel.Matches(store.Tenant)}
                 ORDER BY started_on_utc, id
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<Result> ExtendAsync(Guid id, string takenBy, TimeSpan time, CancellationToken ct = default) {
        return ExtendAsync(null, id, takenBy, time, ct);
    }

    internal async ValueTask<Result> ExtendAsync(QueueHandlerDescriptor? of, Guid id, string takenBy, TimeSpan by, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrWhiteSpace(takenBy);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(by, TimeSpan.Zero, nameof(time));
        await using var store = QueueStoreCall.Open(services);
        await using var alone = await OneWriterAsync(store, ct).ConfigureAwait(false);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var which = Taken(store, sql, of, id, takenBy);
        var until = time.GetUtcNow() + by;
        var extended = await store.Session.ExecuteAsync(
                $"UPDATE {store.Tables.M} SET taken_until = {until} WHERE {which} AND NOT cancel_requested", ct)
            .ConfigureAwait(false);
        // It may be less than it had.
        if (extended > 0) store.Services.GetRequiredService<QueueCommitted>().Coming(store.Key, null, until);
        if (alone is not null) await alone.CommitAsync(ct).ConfigureAwait(false);
        if (extended > 0) return Result.Success();

        return await store.Session.QueryValueAsync<bool>($"SELECT EXISTS (SELECT 1 FROM {store.Tables.M} WHERE {which})", ct).ConfigureAwait(false)
            ? AppError.Conflict("The message was cancelled. Stop working on it.", QueueErrors.Cancelled)
            : NotTaken();
    }

    /// <inheritdoc />
    public ValueTask<Result> EndTakenAsync(Guid id, string takenBy, AppError? error = null, CancellationToken ct = default) {
        return EndTakenAsync(null, id, takenBy, error, ct);
    }

    /// <summary>The host's time.</summary>
    internal DateTimeOffset Now => time.GetUtcNow();

    /// <summary>A message this build cannot read was taken by <paramref name="takenBy"/>, who did not get it.</summary>
    internal ValueTask<Result> SetAsideTakenAsync(QueueHandlerDescriptor of, Guid id, string takenBy, AppError error, CancellationToken ct) {
        return EndTakenAsync(of, id, takenBy, error, ct, unreadable: true);
    }

    internal async ValueTask<Result> EndTakenAsync(QueueHandlerDescriptor? of, Guid id, string takenBy, AppError? error, CancellationToken ct,
        bool unreadable = false) {
        ArgumentException.ThrowIfNullOrWhiteSpace(takenBy);
        await using var store = QueueStoreCall.Open(services);
        await TenantLabel.SaveCallersRowsAsync(store.Services, ct).ConfigureAwait(false);
        await using var alone = await OwnUnitAsync(store, ct).ConfigureAwait(false);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var which = Taken(store, sql, of, id, takenBy);
        var endings = EndingsOf(store, sql);
        var count = new MessageTally();
        MessageRow? row;
        if (error is null) {
            row = await store.Session.QueryFirstOrDefaultAsync<MessageRow>($"DELETE FROM {store.Tables.M} WHERE {which} RETURNING *", ct)
                .ConfigureAwait(false);
            if (row is null) return NotTaken();

            await endings.EndedAsync(store.Services, row, MessageOutcome.Done, null, count, ct).ConfigureAwait(false);
        }
        else {
            row = await store.Session.QueryFirstOrDefaultAsync<MessageRow>($"SELECT * FROM {store.Tables.M} WHERE {which}{sql.ForUpdate}", ct)
                .ConfigureAwait(false);
            if (row is null) return NotTaken();

            // A name this host does not know was taken on another one, under rules only that one has.
            var consumer = catalog.Find(row.Name) ?? new QueueHandlerDescriptor { Name = row.Name, Outside = true };
            var holder = MessageHolder.Outside(takenBy);
            // Another send may let a newer message of the key wait in this moment, of which only one may; the next round sees it.
            for (var round = 1;; round++) {
                var written = await TryUniqueAsync(store.Session, async token => {
                    count.Forget();
                    if (unreadable)
                        await endings.SetAsideAsync(store.Services, holder, consumer, [(row, error)], count, token).ConfigureAwait(false);
                    else if (AppError.TryGetRetryAfter(error, out var delay))
                        await endings.PostponeAsync(store.Services, holder, consumer, [row], delay, error, count, token).ConfigureAwait(false);
                    else await endings.FailAsync(store.Services, holder, consumer, row, error, count, token).ConfigureAwait(false);
                }, ct, onlyIfOpen: row.OneWaiting).ConfigureAwait(false);
                if (written) break;
                if (round == MergeRounds)
                    throw new InvalidOperationException(
                        $"The message '{row.Name}' could not wait again: concurrent sends of its key kept changing which one waits.");
            }
        }

        var committed = store.Services.GetRequiredService<QueueCommitted>();
        committed.Measured(count.Record);
        // One that waits again may expire, which its take kept it from.
        if (error is not null) committed.Coming(store.Key, null, row.ExpiresOnUtc);
        if (row.OrderNo > 0 && sql.MayMissOrder(store.Session.CurrentTransaction)) committed.OrderMissed(store.Key);
        if (alone is not null) await alone.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return Result.Success();
    }

    private static AppError NotTaken() {
        return AppError.Conflict(
            "The message is not taken by this consumer: it ended, or its time was over and somebody else may have it.", QueueErrors.NotTaken);
    }

    private SqlStatement Taken(QueueStoreCall store, StoreDialect sql, QueueHandlerDescriptor? of, Guid id, string takenBy) {
        var ofName = of is null ? SqlStatement.Empty : new SqlStatement($" AND name {sql.In(NamesOf(of.Name))}");
        return new SqlStatement($"id = {id} AND {MessageHolder.Outside(takenBy).Has}{ofName}{TenantLabel.Matches(store.Tenant)}");
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MessageInfo>> PeekAsync(string name, IReadOnlyCollection<string> keys, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0) return [];

        await using var store = QueueStoreCall.Open(services);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        // One that is dead and lets the others of its key go on gave its place up, and is not before them.
        var rows = await store.Session.QueryAsync<MessageRow>(
                $"""
                 SELECT * FROM {store.Tables.M} WHERE id IN (
                     SELECT (SELECT m.id FROM {store.Tables.M} m
                             WHERE m.key = n.name AND m.name {sql.In(NamesOf(name))}{TenantLabel.Matches(store.Tenant)}
                               AND NOT (m.state = 'dead' AND coalesce(m.order_no, 0) < 0)
                               AND (m.state NOT IN ('waiting', 'blocked') OR {MessageEndings.MayBegin(now)})
                             ORDER BY CASE WHEN m.state = 'running' THEN 0 ELSE 1 END, m.order_no, m.due_on_utc, m.id LIMIT 1)
                     FROM {sql.Rows([.. keys.Distinct(StringComparer.Ordinal)])})
                 """, ct)
            .ConfigureAwait(false);
        return [.. rows.Select(static row => row.ToInfo())];
    }

    private MessageEndings EndingsOf(QueueStoreCall store, StoreDialect sql) {
        return new MessageEndings(sql, store.Tables, catalog, options.CurrentValue, time);
    }

    // A transaction for a call of several statements, or null in the caller's, which has it all or nothing by itself.
    private static async ValueTask<IUnitOfWorkScope?> OwnUnitAsync(QueueStoreCall store, CancellationToken ct) {
        return store.Session.CurrentTransaction is not null
            ? null
            : await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
    }

    private static async ValueTask<bool> TryUniqueAsync(ISqlSession session, Func<CancellationToken, Task> write, CancellationToken ct, bool onlyIfOpen) {
        if (onlyIfOpen) return await TryUniqueAsync(session, write, ct).ConfigureAwait(false);

        await write(ct).ConfigureAwait(false);
        return true;
    }
}
