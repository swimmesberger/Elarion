using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Retries;
using Elarion.Sql;
using Elarion.StoredErrorJson;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Queues;

/// <summary>
/// Who has a running message. Every statement that ends one or lets it wait again names it, so a run or a report that lost its
/// message changes nothing.
/// </summary>
internal readonly struct MessageHolder {
    private MessageHolder(SqlStatement has, SqlStatement release) {
        Has = has;
        Release = release;
    }

    /// <summary>The condition that the message runs and that it has it.</summary>
    public SqlStatement Has { get; }

    /// <summary>What an <c>UPDATE</c> sets so that it has the message no more.</summary>
    public SqlStatement Release { get; }

    /// <summary>A worker, by the id of its lease.</summary>
    public static MessageHolder Worker(Guid id) {
        return new MessageHolder(new SqlStatement($"worker_id = {id} AND state = 'running'"), SqlStatement.Verbatim("worker_id = NULL"));
    }

    /// <summary>A consumer outside the application, by the name it takes messages under.</summary>
    /// <remarks>
    /// The state is compared as an expression, which no index has. The index of the running messages is by worker, so for this holder
    /// it could only be read from end to end. A table without statistics is expected to have so few of them that PostgreSQL would do
    /// that instead of looking the message up by its id.
    /// </remarks>
    public static MessageHolder Outside(string takenBy) {
        return new MessageHolder(new SqlStatement($"taken_by = {takenBy} AND state || '' = 'running'"),
            SqlStatement.Verbatim("taken_by = NULL, taken_until = NULL"));
    }

    /// <summary>
    /// Whoever it is: the transaction has locked the rows, so nobody else ends them meanwhile. The state is an expression here too.
    /// </summary>
    public static readonly MessageHolder Locked = new(SqlStatement.Verbatim("state || '' = 'running'"),
        SqlStatement.Verbatim("worker_id = NULL, taken_by = NULL, taken_until = NULL"));
}

/// <summary>
/// The rules by which a message ends or waits again (ADR-0275, point 6), the same for a worker's run and for the report of a
/// consumer outside the application (ADR-0291). Everything happens in the transaction of the services it is given.
/// </summary>
internal sealed class MessageEndings(StoreDialect sql, QueueTables tables, QueueCatalog catalog, QueuesOptions options, TimeProvider time) {
    // A message whose worker died so often is dead, however many attempts it has left: each one cost a process.
    internal const int LossesBeforeDead = 3;
    private static readonly TimeSpan MinPostponement = TimeSpan.FromSeconds(1);
    // Long enough for a deployment to finish; a message nobody can read by then is broken, or its build is gone.
    internal static readonly TimeSpan UnreadableBeforeDead = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinUnreadableDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxUnreadableDelay = TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset Never = new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // ---- After an answer --------------------------------------------------------------------------

    /// <summary>Lets a message that failed wait for its next attempt, or makes it dead.</summary>
    public async ValueTask FailAsync(IServiceProvider services, MessageHolder holder, QueueHandlerDescriptor queue, MessageRow message,
        AppError error, MessageTally count, CancellationToken ct) {
        var session = services.GetRequiredService<ISqlSession>();
        if ((await CancelRequestedAsync(services, holder, [message], count, ct).ConfigureAwait(false)).Count > 0) return;

        var text = StoredError.Write(error);
        // A lost attempt did not fail: the losses have a limit of their own.
        var failures = message.Attempt - message.Losses;
        if (RetryableError.Is(error) && failures < queue.MaxAttempts) {
            var due = time.GetUtcNow() + (queue.RetryDelay ?? options.RetryDelay)(failures);
            await SupersedeAsync(services, holder, [message], count, ct).ConfigureAwait(false);
            var waits = await session.ExecuteAsync(
                    $"""
                     UPDATE {tables.M}
                     SET state = 'waiting', {holder.Release}, error = {text}, postponed_reason = NULL, unreadable_since_utc = NULL,
                         due_on_utc = {due}{Renamed([message])}
                     WHERE id = {message.Id} AND attempt = {message.Attempt} AND {holder.Has}
                     """, ct)
                .ConfigureAwait(false);
            if (waits == 0) return;

            count.Retried(message);
            await WaitsAgainAsync(services, queue, message, message.Attempt, due, error, false, count, ct).ConfigureAwait(false);
            return;
        }

        await DieAsync(services, holder, queue, message, MessageOutcome.Dead, error, count, ct).ConfigureAwait(false);
    }

    /// <summary>The messages of a call that asked to wait: no attempt is used up, but the time counts.</summary>
    public async ValueTask PostponeAsync(IServiceProvider services, MessageHolder holder, QueueHandlerDescriptor queue,
        IReadOnlyList<MessageRow> messages, TimeSpan delay, AppError error, MessageTally count, CancellationToken ct) {
        // A second at least, so a service that says "now" is not asked in a loop.
        if (delay < MinPostponement) delay = MinPostponement;
        var session = services.GetRequiredService<ISqlSession>();
        var cancelled = await CancelRequestedAsync(services, holder, messages, count, ct).ConfigureAwait(false);
        var due = After(time.GetUtcNow(), delay);
        var waiting = new List<MessageRow>(messages.Count);
        var held = cancelled.Count > 0;
        foreach (var row in messages) {
            if (cancelled.Exists(ended => ended.Id == row.Id)) continue;

            var before = TimeSpan.FromMilliseconds(row.PostponedMs ?? 0);
            // Compared by subtraction: the sum of two long delays could overflow.
            if (queue.MaxPostponed is { } limit && delay > limit - before)
                held |= await DieAsync(services, holder, queue, row, MessageOutcome.Dead, AppError.Internal(
                        $"The message was postponed for {before} in all and asked for {delay} more, over its limit of {limit} "
                        + $"(MaxPostponed): {error.Message}", QueueErrors.PostponedTooLong), count, ct)
                    .ConfigureAwait(false);
            else waiting.Add(row);
        }

        if (waiting.Count > 0) {
            var superseded = await SupersedeAsync(services, holder, waiting, count, ct).ConfigureAwait(false);
            var waits = await session.ExecuteAsync(
                    $"""
                     UPDATE {tables.M}
                     SET state = 'waiting', {holder.Release}, attempt = attempt - 1, due_on_utc = {due}, unreadable_since_utc = NULL,
                         postponed_count = coalesce(postponed_count, 0) + 1,
                         postponed_ms = coalesce(postponed_ms, 0) + {(long)delay.TotalMilliseconds}, postponed_reason = {error.Message}{Renamed(waiting)}
                     WHERE id {sql.In(Ids(waiting))} AND {holder.Has}
                     """, ct)
                .ConfigureAwait(false);
            held |= waits > 0 || superseded.Count > 0;
            if (waits > 0)
                foreach (var row in waiting)
                    if (!superseded.Exists(ended => ended.Id == row.Id))
                        await WaitsAgainAsync(services, queue, row, row.Attempt - 1, due, error, true, count, ct).ConfigureAwait(false);
        }

        // A run that lost its messages holds nothing: another one asks the service now.
        if (!held || error.Data is not RetryAfterData { HoldQueue: true }) return;

        var until = queue.MaxPostponed is { } most && most < delay ? After(time.GetUtcNow(), most) : due;
        await HoldQueueAsync(session, tables, messages[0].Queue, until, error.Message, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Messages this build cannot read: they wait for a node that can, and no attempt is used up. One that nobody could read for
    /// <see cref="UnreadableBeforeDead"/> is dead.
    /// </summary>
    /// <param name="services">The services of the scope whose transaction writes it.</param>
    /// <param name="holder">Who has the messages.</param>
    /// <param name="queue">Their consumer.</param>
    /// <param name="messages">The messages, each with why it cannot be read.</param>
    /// <param name="count">Counts the ends.</param>
    /// <param name="ct">Cancels the writes.</param>
    public async ValueTask SetAsideAsync(IServiceProvider services, MessageHolder holder, QueueHandlerDescriptor queue,
        IReadOnlyList<(MessageRow Row, AppError Error)> messages, MessageTally count, CancellationToken ct) {
        var session = services.GetRequiredService<ISqlSession>();
        var cancelled = await CancelRequestedAsync(services, holder, [.. messages.Select(static message => message.Row)], count, ct)
            .ConfigureAwait(false);
        var now = time.GetUtcNow();
        var waiting = new List<(MessageRow Row, AppError Error)>(messages.Count);
        foreach (var (row, error) in messages) {
            if (cancelled.Exists(ended => ended.Id == row.Id)) continue;

            if (IsUnreadableTooLong(row, now))
                await DieAsync(services, holder, queue, row, MessageOutcome.Dead, error, count, ct).ConfigureAwait(false);
            else waiting.Add((row, error));
        }

        if (waiting.Count == 0) return;

        var superseded = await SupersedeAsync(services, holder, [.. waiting.Select(static message => message.Row)], count, ct).ConfigureAwait(false);
        foreach (var (row, error) in waiting) {
            if (superseded.Exists(ended => ended.Id == row.Id)) continue;

            // As long again as it has waited, so a deployment of a minute costs seconds and one of an hour few tries.
            var waited = now - (row.UnreadableSinceUtc ?? now);
            var due = now + (waited < MinUnreadableDelay ? MinUnreadableDelay : waited > MaxUnreadableDelay ? MaxUnreadableDelay : waited);
            var waits = await session.ExecuteAsync(
                    $"""
                     UPDATE {tables.M}
                     SET state = 'waiting', {holder.Release}, attempt = attempt - 1, due_on_utc = {due}, error = {StoredError.Write(error)},
                         unreadable_since_utc = coalesce(unreadable_since_utc, {now}){Renamed([row])}
                     WHERE id = {row.Id} AND attempt = {row.Attempt} AND {holder.Has}
                     """, ct)
                .ConfigureAwait(false);
            if (waits > 0) await WaitsAgainAsync(services, queue, row, row.Attempt - 1, due, error, true, count, ct).ConfigureAwait(false);
        }
    }

    private static bool IsUnreadableTooLong(MessageRow message, DateTimeOffset now) {
        return message.UnreadableSinceUtc is { } since && now - since >= UnreadableBeforeDead;
    }

    /// <summary>Says once that a message cannot be read, and once that it is dead for it; it is tried up to every minute between.</summary>
    public static void LogUnreadable(ILogger logger, MessageRow message, string why, Exception? exception, DateTimeOffset now) {
        if (IsUnreadableTooLong(message, now))
            logger.LogError(exception, "No node could read the message {MessageId} ('{Message}') of the queue '{Queue}' for an hour, so it is "
                + "dead: {Reason}", message.Id, message.Name, message.Queue, why);
        else
            logger.Log(message.UnreadableSinceUtc is null ? LogLevel.Warning : LogLevel.Debug, exception,
                "This build cannot read the message {MessageId} ('{Message}') of the queue '{Queue}'. It waits for a node that can, for an hour at "
                + "most: {Reason}", message.Id, message.Name, message.Queue, why);
    }

    /// <summary>Why <paramref name="message"/> cannot be read, without what is in it.</summary>
    public static AppError Unreadable(MessageRow message, UnreadablePayloadException why) {
        return AppError.Internal($"This build cannot read the stored message '{message.Name}': {why.Message}", QueueErrors.Unreadable);
    }

    // A delay of centuries is allowed and pointless; the time stays one both databases can keep.
    private static DateTimeOffset After(DateTimeOffset now, TimeSpan delay) {
        return delay < Never - now ? now + delay : Never;
    }

    /// <summary>Ends a message for good, and answers whether it was still the holder's.</summary>
    public async ValueTask<bool> DieAsync(IServiceProvider services, MessageHolder holder, QueueHandlerDescriptor queue, MessageRow message,
        MessageOutcome outcome, AppError error, MessageTally count, CancellationToken ct) {
        var text = StoredError.Write(error);
        var dies = queue.KeepDead
            ? new SqlStatement($"UPDATE {tables.M} SET state = 'dead', {holder.Release}, error = {text}")
            : new SqlStatement($"DELETE FROM {tables.M}");
        var dead = await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"""
                 {dies}
                 WHERE id = {message.Id} AND attempt = {message.Attempt} AND {holder.Has}
                 """, ct)
            .ConfigureAwait(false);
        if (dead == 0) return false;

        await EndedAsync(services, message, outcome, error, count, ct).ConfigureAwait(false);
        return true;
    }

    // ---- What would wait again but does not -------------------------------------------------------

    /// <summary>Messages that would wait again, or are dead, though someone asked them to stop: they end instead.</summary>
    public async ValueTask<List<MessageRow>> CancelRequestedAsync(IServiceProvider services, MessageHolder holder,
        IReadOnlyList<MessageRow> messages, MessageTally count, CancellationToken ct) {
        var cancelled = await services.GetRequiredService<ISqlSession>().QueryAsync<MessageRow>(
                $"""
                 DELETE FROM {tables.M} WHERE id {sql.In(Ids(messages))} AND {holder.Has} AND cancel_requested
                 RETURNING *
                 """, ct)
            .ConfigureAwait(false);
        foreach (var row in cancelled)
            await EndedAsync(services, row, MessageOutcome.Cancelled, null, count, ct).ConfigureAwait(false);
        return cancelled;
    }

    /// <summary>
    /// Messages that would wait again while a newer one of their key waits, of which only one may: they end instead, before the
    /// others are written. The unique index decides a race with a send: the write that loses rolls back and is repeated.
    /// </summary>
    public async ValueTask<List<MessageRow>> SupersedeAsync(IServiceProvider services, MessageHolder holder, IReadOnlyList<MessageRow> messages,
        MessageTally count, CancellationToken ct) {
        List<MessageRow> superseded = [];
        foreach (var consumer in messages.Where(static row => row.OneWaiting).GroupBy(row => NameOf(row.Name))) {
            IReadOnlyCollection<string> names = catalog.Find(consumer.Key) is { } known ? [known.Name, .. known.Aliases] : [consumer.Key];
            superseded.AddRange(await services.GetRequiredService<ISqlSession>().QueryAsync<MessageRow>(
                    $"""
                     DELETE FROM {tables.M} AS m
                     WHERE m.id {sql.In(Ids([.. consumer]))} AND {holder.Has}
                       AND m.one_waiting AND EXISTS (
                           SELECT 1 FROM {tables.M} w WHERE w.name {sql.In(names)} AND coalesce(w.key, '') = coalesce(m.key, '')
                             AND coalesce(w.tenant_id, '') = coalesce(m.tenant_id, '') AND w.state = 'waiting' AND w.one_waiting)
                     RETURNING *
                     """, ct)
                .ConfigureAwait(false));
        }

        foreach (var row in superseded)
            await EndedAsync(services, row, MessageOutcome.Superseded, null, count, ct).ConfigureAwait(false);
        return superseded;
    }

    // ---- What is over -----------------------------------------------------------------------------

    /// <summary>
    /// Messages whose holder is gone, and which this transaction has locked: they wait again, under a count of their losses, or
    /// end.
    /// </summary>
    public async ValueTask LoseAsync(IServiceProvider services, IReadOnlyList<MessageRow> messages, AppError lost, MessageTally count,
        CancellationToken ct) {
        var session = services.GetRequiredService<ISqlSession>();
        var asked = messages.Where(static row => row.CancelRequested).ToArray();
        if (asked.Length > 0) await CancelRequestedAsync(services, MessageHolder.Locked, asked, count, ct).ConfigureAwait(false);
        var again = messages.Where(static row => !row.CancelRequested).ToArray();
        var dead = again.Where(row => catalog.Find(row.Name) is { } queue
                                      && (!queue.RunsAgainWhenLost || row.Losses + 1 >= LossesBeforeDead)).ToArray();
        var text = StoredError.Write(lost);
        await SupersedeAsync(services, MessageHolder.Locked, [.. again.Except(dead)], count, ct).ConfigureAwait(false);
        foreach (var rows in again.GroupBy(row => (Consumer: NameOf(row.Name), Dead: dead.Contains(row))))
            await session.ExecuteAsync(
                    $"""
                     UPDATE {tables.M}
                     SET state = {(rows.Key.Dead ? MessageStates.Dead : MessageStates.Waiting)}, {MessageHolder.Locked.Release}, losses = losses + 1,
                         error = {text}{Renamed([.. rows])}
                     WHERE id {sql.In(Ids([.. rows]))}
                     """, ct)
                .ConfigureAwait(false);
        var unkept = dead.Where(row => !catalog.Find(row.Name)!.KeepDead).ToArray();
        if (unkept.Length > 0)
            await session.ExecuteAsync($"DELETE FROM {tables.M} WHERE id {sql.In(Ids(unkept))}", ct).ConfigureAwait(false);
        foreach (var row in dead)
            await EndedAsync(services, row, MessageOutcome.WorkerLost, lost, count, ct).ConfigureAwait(false);
    }

    /// <summary>That a message <c>m</c> did not begin in time.</summary>
    public static SqlStatement HasExpired(DateTimeOffset now) {
        return new SqlStatement($"(m.state IN ('waiting', 'blocked') AND m.expires_on_utc <= {now})");
    }

    /// <summary>That the time a consumer outside took a message <c>m</c> for is over.</summary>
    public static SqlStatement IsTakenTooLong(DateTimeOffset now) {
        return new SqlStatement($"(m.taken_by IS NOT NULL AND m.taken_until <= {now})");
    }

    /// <summary>
    /// Ends up to <paramref name="limit"/> of the messages <c>m</c> that <paramref name="which"/> names and that are over: the
    /// expired ones, and the taken ones whose time is over.
    /// </summary>
    /// <remarks>
    /// Such an end deletes messages of many keys, and the trigger behind it takes the lock of each key, for which it would wait:
    /// a transaction that sends to two keys holds one of them, and could wait for the other. So it takes the locks itself,
    /// before, and passes over a key that is busy. The next round finds it.
    /// </remarks>
    /// <returns>How many ended or wait again.</returns>
    public async ValueTask<int> EndOverAsync(IServiceProvider services, SqlStatement which, int limit, MessageTally count, CancellationToken ct) {
        var session = services.GetRequiredService<ISqlSession>();
        var now = time.GetUtcNow();
        // The place of an order that a message gives up is the first, so what is over is ended key by key, the first one before
        // the others. The text of the lock is the triggers'.
        var over = sql.IsPostgreSql
            ? await session.QueryAsync<MessageRow>(
                    $"""
                     WITH orders AS MATERIALIZED (
                         SELECT n.nspname || '.' || c.relname || '.order:' AS prefix
                         FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = to_regclass({tables.Name})),
                     over AS MATERIALIZED (
                         SELECT m.* FROM {tables.M} m WHERE {which} AND ({HasExpired(now)} OR {IsTakenTooLong(now)})
                         ORDER BY m.order_no LIMIT {limit}{sql.SkipLockedOfM})
                     SELECT over.* FROM over CROSS JOIN orders
                     WHERE over.order_no IS NULL OR pg_try_advisory_xact_lock(hashtextextended(orders.prefix || over.key, 0))
                     """, ct)
                .ConfigureAwait(false)
            : await session.QueryAsync<MessageRow>(
                    $"""
                     SELECT m.* FROM {tables.M} m WHERE {which} AND ({HasExpired(now)} OR {IsTakenTooLong(now)})
                     ORDER BY m.order_no LIMIT {limit}
                     """, ct)
                .ConfigureAwait(false);
        if (over.Count == 0) return 0;

        var lost = over.Where(static row => row.State == MessageStates.Running).ToArray();
        if (lost.Length > 0)
            await LoseAsync(services, lost,
                AppError.Internal("The consumer did not report in the time it took the message for.", QueueErrors.Lost), count, ct).ConfigureAwait(false);

        // With those that wait again now, and whose expiry passed while they were taken.
        var expired = await session.QueryAsync<MessageRow>(
                $"""
                 DELETE FROM {tables.M} AS m WHERE m.id {sql.In(Ids(over))} AND {HasExpired(now)} RETURNING *
                 """, ct)
            .ConfigureAwait(false);
        foreach (var row in expired)
            await EndedAsync(services, row, MessageOutcome.Expired,
                AppError.BusinessRule("The message did not begin before it expired.", QueueErrors.Expired), count, ct).ConfigureAwait(false);
        return over.Count;
    }

    // ---- Shared -----------------------------------------------------------------------------------

    private static async ValueTask WaitsAgainAsync(IServiceProvider services, QueueHandlerDescriptor queue, MessageRow message, int attempts,
        DateTimeOffset due, AppError error, bool postponed, MessageTally count, CancellationToken ct) {
        if (queue.WaitsAgainAsync is not { } waits) return;

        using var tenant = TenantLabel.Enter(services, message.TenantId);
        await waits(services, new MessageWait {
            Id = message.Id, Name = message.Name, Queue = message.Queue, Attempts = attempts, DueAt = due, Error = error, Postponed = postponed,
            Request = count.Request
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Counts the end of a message, and tells its layer and the consumer of its dead ones.</summary>
    public async ValueTask EndedAsync(IServiceProvider services, MessageRow row, MessageOutcome outcome, AppError? error, MessageTally count,
        CancellationToken ct) {
        count.Ended(row, outcome);
        if (catalog.Find(row.Name) is not { } consumer) return;

        await QueueEnds.TellAsync(services, catalog, consumer, row.ToEnd(outcome, error, count.Request), row.Body, row.TenantId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The name its consumer has now: the unique index of waiting messages goes by the stored one.</summary>
    public string NameOf(string stored) {
        return catalog.Find(stored)?.Name ?? stored;
    }

    /// <summary>Messages of one consumer that wait again do so under its present name.</summary>
    public SqlStatement Renamed(IReadOnlyList<MessageRow> messages) {
        var name = NameOf(messages[0].Name);
        return messages.All(row => row.Name == name) ? SqlStatement.Empty : new SqlStatement($", name = {name}");
    }

    /// <summary>That nobody paused or holds <paramref name="queue"/>.</summary>
    public static SqlStatement IsOpen(QueueTables tables, SqlStatement queue, DateTimeOffset now) {
        return new SqlStatement(
            $"NOT EXISTS (SELECT 1 FROM {tables.S} s WHERE s.queue = {queue} AND (s.paused_on_utc IS NOT NULL OR s.held_until > {now}))");
    }

    /// <summary>That nobody holds the key of a message <c>m</c>; true for one without a key.</summary>
    /// <remarks>
    /// The subquery names nothing of <c>m</c>, so PostgreSQL reads the held keys once, into a hash, and passes the messages of a held
    /// key in the order of the index. One that looks up the key of each message takes about three times as long for a long backlog.
    /// </remarks>
    public static SqlStatement KeyIsOpen(QueueTables tables, DateTimeOffset now) {
        return new SqlStatement(
            $"(m.key IS NULL OR (m.queue, m.key) NOT IN (SELECT h.queue, h.key FROM {tables.K} h WHERE h.held_until > {now}))");
    }

    /// <summary>That a message <c>m</c> may still begin.</summary>
    public static SqlStatement MayBegin(DateTimeOffset now) {
        return new SqlStatement($"(m.expires_on_utc IS NULL OR m.expires_on_utc > {now})");
    }

    /// <summary>Starts no message of the queue until then; a longer hold stays.</summary>
    public static Task HoldQueueAsync(ISqlStatementSession session, QueueTables tables, string queue, DateTimeOffset until, string? reason,
        CancellationToken ct) {
        return session.ExecuteAsync(
            $"""
             INSERT INTO {tables.S} AS s (queue, held_until, hold_reason) VALUES ({queue}, {until}, {reason})
             ON CONFLICT (queue) DO UPDATE SET held_until = excluded.held_until, hold_reason = excluded.hold_reason
             WHERE s.held_until IS NULL OR s.held_until < excluded.held_until
             """, ct);
    }

    /// <summary>Starts no message of the key until then; a longer hold stays.</summary>
    public static Task HoldKeyAsync(ISqlStatementSession session, QueueTables tables, string queue, string key, DateTimeOffset until,
        string? reason, CancellationToken ct) {
        return session.ExecuteAsync(
            $"""
             INSERT INTO {tables.K} AS h (queue, key, held_until, hold_reason) VALUES ({queue}, {key}, {until}, {reason})
             ON CONFLICT (queue, key) DO UPDATE SET held_until = excluded.held_until, hold_reason = excluded.hold_reason
             WHERE h.held_until < excluded.held_until
             """, ct);
    }

    public static Guid[] Ids(IReadOnlyList<MessageRow> messages) {
        return [.. messages.Select(static row => row.Id)];
    }
}
