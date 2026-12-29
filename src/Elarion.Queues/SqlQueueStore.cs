using System.Diagnostics;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Retries;
using Elarion.Sql;
using Elarion.StoredErrorJson;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Elarion.Queues;

/// <summary><see cref="IQueueStore"/> on the scope's SQL session.</summary>
internal sealed partial class SqlQueueStore(
    IServiceProvider services, QueueDatabase database, QueueCatalog catalog, TimeProvider time, IOptionsMonitor<QueuesOptions> options) : IQueueStore {
    // How often a merge starts over because another send inserted its message first.
    private const int MergeRounds = 5;

    private static readonly SqlStatement Columns = SqlStatement.Verbatim(
        "id, name, queue, body, state, due_on_utc, attempt, losses, enqueued_on_utc, key, order_no, order_continues, one_waiting, role, "
        + "tenant_id, trace_parent, error, expires_on_utc");

    /// <inheritdoc />
    public async ValueTask<EnqueuedMessage> EnqueueAsync(StoredMessage message, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        if (message.InOrder && (message.Key is null || message.OneWaiting != OneWaiting.No))
            throw new ArgumentException("A message in order needs a key, and any number of messages of the key may wait.", nameof(message));
        ThrowIfFailedAndOneWaiting(message);
        ThrowIfNotSendable(message, time.GetUtcNow());

        await using var store = QueueStoreCall.Open(services);
        if (message.Failure is not null) {
            await InsertFailedAsync(store, message, time.GetUtcNow(), ct).ConfigureAwait(false);
            return new EnqueuedMessage(message.Id, EnqueueOutcome.Added);
        }

        if (message.OneWaiting != OneWaiting.No)
            return (await EnqueueOneWaitingAsync(store, message.Name, message.OneWaiting, [message], ct).ConfigureAwait(false))[0];

        await InsertAsync(store, message, time.GetUtcNow(), ct).ConfigureAwait(false);
        await SentAsync(store, message.Name, message.Queue, message.DueAt, message.ExpiresAt, message.Role, message.InOrder, ct).ConfigureAwait(false);
        return new EnqueuedMessage(message.Id, EnqueueOutcome.Added);
    }

    internal async ValueTask EnqueueManyAsync(QueueHandlerDescriptor queue, IReadOnlyList<(string Body, string? Key)> messages,
        CancellationToken ct) {
        if (messages.Count == 0) return;

        await using var store = QueueStoreCall.Open(services);
        var now = time.GetUtcNow();
        var expires = now + queue.Expires;
        if (queue.OneWaiting != OneWaiting.No) {
            // Of the messages of one key only one can wait: the first under Keep, the last under Replace. In the order of the
            // keys, so two of these sends do not wait for each other.
            var single = messages.GroupBy(static message => message.Key, StringComparer.Ordinal)
                .OrderBy(static group => group.Key, StringComparer.Ordinal)
                .Select(group => queue.OneWaiting == OneWaiting.Keep ? group.First() : group.Last())
                .Select(message => new StoredMessage {
                    Id = Guid.CreateVersion7(now), Name = queue.Name, Body = message.Body, Key = message.Key, ExpiresAt = expires
                });
            await EnqueueOneWaitingAsync(store, queue.Name, queue.OneWaiting, [.. single], ct).ConfigureAwait(false);
            return;
        }

        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        // A microsecond apart, so they are due in their order: ids of one millisecond are in none.
        if (sql.IsPostgreSql) {
            var ids = new Guid[messages.Count];
            for (var i = 0; i < ids.Length; i++) ids[i] = Guid.CreateVersion7(now);
            long? order = queue.InOrder ? MessageOrder.AskForPlace : null;
            // Written key by key, so two sends take the locks of their keys in one order.
            await store.Session.ExecuteAsync(
                    $"""
                     INSERT INTO {store.Tables.M} ({Columns})
                     SELECT m.id, {queue.Name}, {catalog.QueueOf(queue.Name, null)}, m.body, 'waiting',
                         {now} + (m.n - {messages.Count}) * interval '1 microsecond', 0, 0, {now}, nullif(m.key, ''), {order},
                         {queue.ContinueAfterFailure}, false, NULL, {store.Tenant}, {Trace()}, NULL, {expires}
                     FROM unnest({SqlArray.Of(ids)}, {SqlArray.Of(messages.Select(static message => message.Body))},
                         {SqlArray.Of(messages.Select(static message => message.Key ?? ""))}) WITH ORDINALITY AS m(id, body, key, n)
                     ORDER BY m.key, m.n
                     """, ct)
                .ConfigureAwait(false);
        }
        else {
            await using var unit = await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
                .ConfigureAwait(false);
            for (var i = 0; i < messages.Count; i++)
                await InsertAsync(store, new StoredMessage {
                    Id = Guid.CreateVersion7(now), Name = queue.Name, Body = messages[i].Body, Key = messages[i].Key,
                    DueAt = now.AddMicroseconds(i + 1 - messages.Count), InOrder = queue.InOrder,
                    ContinueAfterFailure = queue.ContinueAfterFailure, ExpiresAt = expires
                }, now, ct).ConfigureAwait(false);
            await unit.CommitAsync(ct).ConfigureAwait(false);
        }

        await SentAsync(store, queue.Name, null, null, expires, null, queue.InOrder, ct).ConfigureAwait(false);
    }

    public async ValueTask EnqueueManyAsync(IReadOnlyList<StoredMessage> messages, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0) return;

        if (messages.Any(static message => message.OneWaiting != OneWaiting.No || message.InOrder && message.Key is null))
            throw new ArgumentException(
                "Several messages are written at once only when any number of a key may wait; one in order needs a key.", nameof(messages));

        var now = time.GetUtcNow();
        foreach (var message in messages) ThrowIfNotSendable(message, now);
        await using var store = QueueStoreCall.Open(services);
        var values = SqlStatement.Empty;
        var written = 0;
        // Key by key, so two sends take the locks of their keys in one order.
        foreach (var message in messages.OrderBy(static message => message.Key, StringComparer.Ordinal)) {
            if (message.Failure is not null) {
                // It may be the first of its key, so what is written so far goes before it, and the rest after it.
                await WriteAsync().ConfigureAwait(false);
                await InsertFailedAsync(store, message, now, ct).ConfigureAwait(false);
                continue;
            }

            long? order = message.InOrder ? MessageOrder.AskForPlace : null;
            if (written++ > 0) values += SqlStatement.Verbatim(", ");
            values += Values(store, message, message.DueAt ?? now, now, order, false);
        }

        await WriteAsync().ConfigureAwait(false);
        var sent = messages.Where(static message => message.Failure is null)
            .DistinctBy(static message => (message.Name, message.Queue, message.DueAt, message.ExpiresAt, message.Role));
        foreach (var message in sent)
            await SentAsync(store, message.Name, message.Queue, message.DueAt, message.ExpiresAt, message.Role, message.InOrder, ct).ConfigureAwait(false);

        async Task WriteAsync() {
            if (written == 0) return;

            await store.Session.ExecuteAsync($"INSERT INTO {store.Tables.M} ({Columns}) VALUES {values} ON CONFLICT (id) DO NOTHING", ct).ConfigureAwait(false);
            values = SqlStatement.Empty;
            written = 0;
        }
    }

    private static void ThrowIfFailedAndOneWaiting(StoredMessage message) {
        if (message.Failure is not null && message.OneWaiting != OneWaiting.No)
            throw new ArgumentException("A message that failed already is sent only where any number of a key may wait.", nameof(message));
    }

    private void ThrowIfNotSendable(StoredMessage message, DateTimeOffset now) {
        if (message.ExpiresAt is { } expires && expires <= (message.Failure is null ? message.DueAt ?? now : now))
            throw new ArgumentException(
                $"The message '{message.Name}' expires at {expires:O}, before it is due, so it would never be handled. Let it expire later than "
                + "it is due.", nameof(message));
        if (message.Role is not null && catalog.Find(message.Name) is { Outside: true })
            throw new ArgumentException(
                $"The consumer of '{message.Name}' is outside the application and holds no role, so nobody could take a message for the role "
                + $"'{message.Role}'. Send it without one.", nameof(message));
    }

    // One a layer tried itself: as after the first attempt of a handler, it waits for the next one or is dead.
    private async ValueTask InsertFailedAsync(QueueStoreCall store, StoredMessage message, DateTimeOffset now, CancellationToken ct) {
        var error = message.Failure!;
        var consumer = catalog.Find(message.Name);
        var retried = RetryableError.Is(error) && (consumer?.MaxAttempts ?? ConsumeQueueAttribute.DefaultMaxAttempts) > message.FailedAttempts;
        var due = retried ? now + (consumer?.RetryDelay ?? options.CurrentValue.RetryDelay)(message.FailedAttempts) : now;
        // A dead one the later ones do not wait for has no place among them.
        long? order = !message.InOrder ? null : retried || !message.ContinueAfterFailure ? MessageOrder.AskForPlace : -1;
        if (retried || consumer?.KeepDead != false)
            await store.Session.ExecuteAsync(
                    $"""
                     INSERT INTO {store.Tables.M} ({Columns}) VALUES
                         ({message.Id}, {message.Name}, {catalog.QueueOf(message.Name, message.Queue)}, {message.Body},
                          {(retried ? MessageStates.Waiting : MessageStates.Dead)}, {due}, {message.FailedAttempts}, 0, {now}, {message.Key}, {order},
                          {message.ContinueAfterFailure}, false, {message.Role}, {TenantOf(store, message)}, {message.TraceParent ?? Trace()}, {StoredError.Write(error)},
                          {(retried ? message.ExpiresAt : null)})
                     """, ct)
                .ConfigureAwait(false);
        if (retried) {
            await SentAsync(store, message.Name, message.Queue, due, message.ExpiresAt, message.Role, message.InOrder, ct).ConfigureAwait(false);
            return;
        }

        if (consumer is null) return;

        await QueueEnds.TellAsync(store.Services, catalog, consumer, new MessageEnd {
            Id = message.Id, Name = message.Name, Queue = catalog.QueueOf(message.Name, message.Queue), Key = message.Key,
            Outcome = MessageOutcome.Dead, Attempts = message.FailedAttempts, DueAt = now, StartedAt = now, Error = error
        }, message.Body, TenantOf(store, message), ct).ConfigureAwait(false);
    }

    private Task InsertAsync(QueueStoreCall store, StoredMessage message, DateTimeOffset now, CancellationToken ct) {
        long? order = message.InOrder ? MessageOrder.AskForPlace : null;
        return store.Session.ExecuteAsync(
            $"INSERT INTO {store.Tables.M} ({Columns}) VALUES {Values(store, message, message.DueAt ?? now, now, order, false)}", ct);
    }

    private SqlStatement Values(QueueStoreCall store, StoredMessage message, DateTimeOffset due, DateTimeOffset now, long? order, bool oneWaiting) {
        return new SqlStatement(
            $"""
             ({message.Id}, {message.Name}, {catalog.QueueOf(message.Name, message.Queue)}, {message.Body}, 'waiting', {due}, 0, 0, {now},
                 {message.Key}, {order}, {message.ContinueAfterFailure}, {oneWaiting}, {message.Role}, {TenantOf(store, message)}, {message.TraceParent ?? Trace()}, NULL,
                 {message.ExpiresAt})
             """);
    }

    private static string? TenantOf(QueueStoreCall store, StoredMessage message) {
        if (message.TenantId is not { } named || named == store.Tenant) return store.Tenant;

        return store.Tenant is null && store.Tables == QueueTables.Default
            ? named
            : throw new ArgumentException(
                $"The message '{message.Name}' names the tenant '{named}', but this call is on the store of "
                + $"{(store.Tenant is null ? "the application" : $"the tenant '{store.Tenant}'")}. Enter the tenant, then send it.", nameof(message));
    }

    private static string? Trace() {
        return Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null;
    }

    // Wakes the workers once the message is there.
    private async ValueTask SentAsync(QueueStoreCall store, string name, string? queue, DateTimeOffset? due, DateTimeOffset? expires, string? role,
        bool inOrder, CancellationToken ct) {
        var committed = store.Services.GetRequiredService<QueueCommitted>();
        var isDue = due is null || due <= time.GetUtcNow();
        if (isDue) committed.Sent(store.Key, catalog.QueueOf(name, queue), role);
        committed.Coming(store.Key, isDue ? null : due, expires);
        if (inOrder && store.Session.CurrentTransaction is { } transaction
                    && (await database.DialectAsync(store.Session, ct).ConfigureAwait(false)).MayMissOrder(transaction))
            committed.OrderMissed(store.Key);
    }

    // The unique index over the waiting ones decides between two sends, and between a send and a message that waits again.
    private async ValueTask<EnqueuedMessage[]> EnqueueOneWaitingAsync(QueueStoreCall store, string name, OneWaiting rule, StoredMessage[] messages,
        CancellationToken ct) {
        var now = time.GetUtcNow();
        await using var alone = await OneWriterAsync(store, ct).ConfigureAwait(false);
        await RenameWaitingAsync(store, name, TenantOf(store, messages[0]), [.. messages.Select(static message => message.Key ?? "")], ct)
            .ConfigureAwait(false);
        // What a waiting message takes over from the new one. One whose handler asked to wait keeps its time.
        var takes = rule == OneWaiting.Keep
            ? SqlStatement.Verbatim("due_on_utc = CASE WHEN m.postponed_reason IS NULL AND excluded.due_on_utc < m.due_on_utc "
                                    + "THEN excluded.due_on_utc ELSE m.due_on_utc END, "
                                    + "expires_on_utc = CASE WHEN m.expires_on_utc IS NULL OR excluded.expires_on_utc IS NULL THEN NULL "
                                    + "WHEN excluded.expires_on_utc > m.expires_on_utc THEN excluded.expires_on_utc ELSE m.expires_on_utc END")
            : SqlStatement.Verbatim(
                "due_on_utc = excluded.due_on_utc, body = excluded.body, attempt = 0, losses = 0, error = NULL, "
                + "postponed_count = NULL, postponed_ms = NULL, postponed_reason = NULL, unreadable_since_utc = NULL, queue = excluded.queue, "
                + "role = excluded.role, trace_parent = excluded.trace_parent, expires_on_utc = excluded.expires_on_utc");
        var outcomes = new EnqueuedMessage[messages.Length];
        for (var i = 0; i < messages.Length; i++) {
            var message = messages[i];
            var id = await store.Session.QueryValueAsync<Guid>(
                    $"""
                     INSERT INTO {store.Tables.M} AS m ({Columns}) VALUES {Values(store, message, message.DueAt ?? now, now, null, true)}
                     ON CONFLICT (coalesce(tenant_id, ''), name, coalesce(key, '')) WHERE state = 'waiting' AND one_waiting DO UPDATE SET {takes}
                     RETURNING id
                     """, ct)
                .ConfigureAwait(false);
            outcomes[i] = new EnqueuedMessage(id,
                id == message.Id ? EnqueueOutcome.Added : rule == OneWaiting.Keep ? EnqueueOutcome.Kept : EnqueueOutcome.Replaced);
            await SentAsync(store, name, message.Queue, message.DueAt, message.ExpiresAt, message.Role, false, ct).ConfigureAwait(false);
        }

        if (alone is not null) await alone.CommitAsync(ct).ConfigureAwait(false);
        return outcomes;
    }

    /// <inheritdoc />
    public async ValueTask<EnqueuedMessage> MergeAsync(StoredMessage message, Func<string, string> merge, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(merge);
        if (message.OneWaiting == OneWaiting.No || message.InOrder)
            throw new ArgumentException("A message is merged only where one of its key waits at most, and never in order.", nameof(message));
        ThrowIfNotSendable(message, time.GetUtcNow());

        await using var store = QueueStoreCall.Open(services);
        // The read, the merge and the write commit together, or two merges could lose one.
        await using var unit = await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
            .ConfigureAwait(false);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        await RenameWaitingAsync(store, message.Name, TenantOf(store, message), [message.Key ?? ""], ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var due = message.DueAt ?? now;
        for (var round = 0; round < MergeRounds; round++) {
            var waiting = await store.Session.QueryFirstOrDefaultAsync<MessageRow>(
                    $"""
                     SELECT * FROM {store.Tables.M}
                     WHERE coalesce(tenant_id, '') = {TenantOf(store, message) ?? ""} AND name = {message.Name} AND coalesce(key, '') = {message.Key ?? ""}
                       AND state = 'waiting' AND one_waiting{sql.ForUpdate}
                     """, ct)
                .ConfigureAwait(false);
            Guid? id;
            if (waiting is not null) {
                id = await store.Session.QueryValueOrDefaultAsync<Guid?>(
                        $"""
                         UPDATE {store.Tables.M}
                         SET body = {merge(waiting.Body)}, due_on_utc = {due}, queue = {catalog.QueueOf(message.Name, message.Queue)},
                             role = {message.Role}, attempt = 0, losses = 0, error = NULL, trace_parent = {message.TraceParent ?? Trace()},
                             expires_on_utc = {message.ExpiresAt}, postponed_count = NULL, postponed_ms = NULL, postponed_reason = NULL, unreadable_since_utc = NULL
                         WHERE id = {waiting.Id} AND state = 'waiting'
                         RETURNING id
                         """, ct)
                    .ConfigureAwait(false);
            }
            else {
                // Another send may insert first; then its message is the waiting one, and the next round merges into it.
                id = await store.Session.QueryValueOrDefaultAsync<Guid?>(
                        $"""
                         INSERT INTO {store.Tables.M} ({Columns}) VALUES {Values(store, message, due, now, null, true)}
                         ON CONFLICT (coalesce(tenant_id, ''), name, coalesce(key, '')) WHERE state = 'waiting' AND one_waiting DO NOTHING
                         RETURNING id
                         """, ct)
                    .ConfigureAwait(false);
            }

            if (id is not { } written) continue;

            await SentAsync(store, message.Name, message.Queue, message.DueAt, message.ExpiresAt, message.Role, false, ct).ConfigureAwait(false);
            await unit.CommitAsync(ct).ConfigureAwait(false);
            return new EnqueuedMessage(written, waiting is null ? EnqueueOutcome.Added : EnqueueOutcome.Merged);
        }

        throw new InvalidOperationException(
            $"The message '{message.Name}' could not be merged into the waiting one: concurrent sends kept changing it.");
    }

    // One that waits under a former name counts too: it takes the name the unique index compares. Only those of the keys that are sent,
    // since a caller may hold the messages of its own key (LockAsync), and two of them would wait for each other's.
    private async ValueTask RenameWaitingAsync(QueueStoreCall store, string name, string? of, string[] keys, CancellationToken ct) {
        if (catalog.Find(name) is not { Aliases: { Count: > 0 } aliases } queue || queue.Name != name) return;

        var tenant = of ?? "";
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        await store.Session.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.M} AS m SET name = {name}
                 WHERE m.name {sql.In(aliases)} AND m.state = 'waiting' AND m.one_waiting AND coalesce(m.tenant_id, '') = {tenant}
                   AND coalesce(m.key, '') {sql.In(keys)}
                   AND NOT EXISTS (SELECT 1 FROM {store.Tables.M} w WHERE w.name = {name} AND w.state = 'waiting' AND w.one_waiting
                                   AND coalesce(w.tenant_id, '') = {tenant} AND coalesce(w.key, '') = coalesce(m.key, ''))
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MessageInfo>> ListAsync(MessageFilter filter, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(filter.Limit, 1, nameof(filter));
        await using var store = QueueStoreCall.Open(services);
        var where = await MatchingAsync(store, filter, ct).ConfigureAwait(false);
        if (filter.Before is { } before) where += new SqlStatement($" AND id < {before}");
        if (filter.After is { } after) where += new SqlStatement($" AND id > {after}");
        // The ones next to the message named: after it the oldest come first, and are turned round below.
        var oldestFirst = filter.After is not null;
        var order = oldestFirst ? SqlStatement.Empty : SqlStatement.Verbatim(" DESC");
        var rows = await store.Session.QueryAsync<MessageRow>(
                $"SELECT * FROM {store.Tables.M} WHERE {where} ORDER BY id{order} LIMIT {filter.Limit}", ct)
            .ConfigureAwait(false);
        if (oldestFirst) rows.Reverse();
        return [.. rows.Select(static row => row.ToInfo())];
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MessageCount>> CountAsync(MessageFilter filter, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(filter);
        await using var store = QueueStoreCall.Open(services);
        var where = await MatchingAsync(store, filter, ct).ConfigureAwait(false);
        var counts = await store.Session.QueryAsync<NameCount>(
                $"""
                 SELECT name, queue, state, count(*) AS messages,
                     min(CASE WHEN state = 'waiting' AND due_on_utc <= {time.GetUtcNow()} THEN due_on_utc END) AS oldest_due
                 FROM {store.Tables.M} WHERE {where} GROUP BY name, queue, state
                 """, ct)
            .ConfigureAwait(false);
        return [
            .. counts.Select(static count => new MessageCount {
                Name = count.Name, Queue = count.Queue, State = MessageStates.Parse(count.State), Messages = count.Messages,
                OldestDueAt = count.OldestDue
            })
        ];
    }

    private async ValueTask<SqlStatement> MatchingAsync(QueueStoreCall store, MessageFilter filter, CancellationToken ct) {
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var where = new SqlStatement($"1 = 1{TenantLabel.Matches(store.Tenant)}");
        if (filter.NamePrefix is { } prefix) where += new SqlStatement($" AND substr(name, 1, {prefix.Length}) = {prefix}");
        if (filter.ExceptNamePrefix is { } other) where += new SqlStatement($" AND substr(name, 1, {other.Length}) <> {other}");
        if (filter.Names is { } names) where += new SqlStatement($" AND name {sql.In(names)}");
        if (filter.Queue is { } queue) where += new SqlStatement($" AND queue = {queue}");
        if (filter.Key is { } key) where += new SqlStatement($" AND key = {key}");
        if (filter.States is { } states) where += new SqlStatement($" AND state {sql.In([.. states.Select(MessageStates.Of)])}");
        return where;
    }

    /// <inheritdoc />
    public async ValueTask<bool> BringForwardAsync(string name, string key, DateTimeOffset dueAt, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(key);
        var names = NamesOf(name);
        await using var store = QueueStoreCall.Open(services);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        await using var alone = await OneWriterAsync(store, ct).ConfigureAwait(false);
        var found = await store.Session.QueryAsync<MessageRow>(
                $"""
                 UPDATE {store.Tables.M} SET due_on_utc = CASE WHEN due_on_utc < {dueAt} THEN due_on_utc ELSE {dueAt} END
                 WHERE key = {key} AND name {sql.In(names)} AND state IN ('waiting', 'blocked'){TenantLabel.Matches(store.Tenant)}
                 RETURNING *
                 """, ct)
            .ConfigureAwait(false);
        Woken(store, found);
        if (alone is not null) await alone.CommitAsync(ct).ConfigureAwait(false);
        return found.Count > 0;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<string>> FindKeysAsync(string name, IReadOnlyCollection<string> keys,
        CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0) return [];

        await using var store = QueueStoreCall.Open(services);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        return await store.Session.QueryValuesAsync<string>(
                $"""
                 SELECT DISTINCT key FROM {store.Tables.M}
                 WHERE key {sql.In(keys)} AND name {sql.In(NamesOf(name))}{TenantLabel.Matches(store.Tenant)}
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> RemoveAllAsync(string name, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        await using var store = QueueStoreCall.Open(services);
        await TenantLabel.SaveCallersRowsAsync(store.Services, ct).ConfigureAwait(false);
        await using var unit = await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
            .ConfigureAwait(false);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        // No place to give on: the messages of the name are gone together, and a key is a name's own.
        var removed = new SqlStatement($"DELETE FROM {store.Tables.M} WHERE name {sql.In(NamesOf(name))}{TenantLabel.Matches(store.Tenant)}");
        int count;
        if (catalog.Find(name) is { EndedAsync: not null } consumer) {
            var rows = await store.Session.QueryAsync<MessageRow>($"{removed} RETURNING *", ct).ConfigureAwait(false);
            foreach (var row in rows)
                await QueueEnds.TellAsync(store.Services, catalog, consumer, row.ToEnd(MessageOutcome.Cancelled, null), row.Body, row.TenantId, ct)
                    .ConfigureAwait(false);
            count = rows.Count;
        }
        else count = await store.Session.ExecuteAsync($"{removed}", ct).ConfigureAwait(false);

        await unit.CommitAsync(ct).ConfigureAwait(false);
        return count;
    }

    private IReadOnlyCollection<string> NamesOf(string name) {
        return catalog.Find(name) is { } queue ? [queue.Name, .. queue.Aliases] : [name];
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MessageInfo>> FindAsync(string name, string key, CancellationToken ct = default) {
        return FindAsync(name, key, locks: false, ct);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MessageInfo>> LockAsync(string name, string key, CancellationToken ct = default) {
        return FindAsync(name, key, locks: true, ct);
    }

    private async ValueTask<IReadOnlyList<MessageInfo>> FindAsync(string name, string key, bool locks, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(key);
        await using var store = QueueStoreCall.Open(services);
        if (locks && store.Session.CurrentTransaction is null)
            throw new InvalidOperationException(
                $"The messages of '{name}' with the key '{key}' cannot be locked without a transaction: open a unit of work first.");

        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var which = new SqlStatement($"m.key = {key} AND m.name {sql.In(NamesOf(name))}{TenantLabel.Matches(store.Tenant)}");
        if (locks) await LockOrderAsync(store, sql, which, ct).ConfigureAwait(false);
        var rows = await store.Session.QueryAsync<MessageRow>(
                $"SELECT * FROM {store.Tables.M} m WHERE {which} ORDER BY m.due_on_utc, m.id{(locks ? sql.ForNoKeyUpdate : SqlStatement.Empty)}", ct)
            .ConfigureAwait(false);
        return [.. rows.Select(static row => row.ToInfo())];
    }

    // The delete of a message in order takes the lock of its key. A transaction that sends to the key holds that lock and may cancel
    // the same message, so the lock comes before the row here too.
    private static async ValueTask LockOrderAsync(QueueStoreCall store, StoreDialect sql, SqlStatement which, CancellationToken ct) {
        if (!sql.IsPostgreSql) return;

        await store.Session.ExecuteAsync(
                $"""
                 SELECT pg_advisory_xact_lock({MessageOrder.LockOf(store.Tables, SqlStatement.Verbatim("m.key"))}) FROM {store.Tables.M} m
                 WHERE {which} AND m.order_no IS NOT NULL AND m.state IN ('waiting', 'blocked')
                 """, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MessageInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return [];

        await using var store = QueueStoreCall.Open(services);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var rows = await store.Session.QueryAsync<MessageRow>(
                $"SELECT * FROM {store.Tables.M} WHERE id {sql.In(ids)}{TenantLabel.Matches(store.Tenant)}", ct)
            .ConfigureAwait(false);
        return [.. rows.Select(static row => row.ToInfo())];
    }

    public async ValueTask<MessageChange> RewriteAsync(Guid id, Func<string, string> change, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(change);
        await using var store = QueueStoreCall.Open(services);
        await using var unit = await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
            .ConfigureAwait(false);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var row = await store.Session.QueryFirstOrDefaultAsync<MessageRow>(
                $"SELECT * FROM {store.Tables.M} WHERE id = {id}{TenantLabel.Matches(store.Tenant)}{sql.ForUpdate}", ct)
            .ConfigureAwait(false);
        if (row?.State == MessageStates.Running) return MessageChange.Running;
        if (row is not { State: MessageStates.Waiting or MessageStates.Blocked }) return MessageChange.NotApplicable;

        await store.Session.ExecuteAsync($"UPDATE {store.Tables.M} SET body = {change(row.Body)} WHERE id = {id}", ct).ConfigureAwait(false);
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return MessageChange.Made;
    }

    /// <inheritdoc />
    public async ValueTask<MessageChange> MoveAsync(Guid id, DateTimeOffset dueAt, CancellationToken ct = default) {
        await using var store = QueueStoreCall.Open(services);
        await using var alone = await OneWriterAsync(store, ct).ConfigureAwait(false);
        var moved = await store.Session.QueryAsync<MessageRow>(
                $"""
                 UPDATE {store.Tables.M} SET due_on_utc = {dueAt}
                 WHERE id = {id} AND state IN ('waiting', 'blocked'){TenantLabel.Matches(store.Tenant)} RETURNING *
                 """, ct)
            .ConfigureAwait(false);
        Woken(store, moved);
        if (alone is not null) await alone.CommitAsync(ct).ConfigureAwait(false);
        return moved.Count > 0 ? MessageChange.Made : await WhyNotAsync(store, id, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<MessageChange> RetryAsync(Guid id, CancellationToken ct = default) {
        await using var store = QueueStoreCall.Open(services);
        // One that gave its place up goes behind the messages of its key that wait; one that kept it is still the first.
        List<MessageRow> retried = [];
        await using var alone = await OneWriterAsync(store, ct).ConfigureAwait(false);
        var unique = await TryUniqueAsync(store.Session, async token => retried = await store.Session.QueryAsync<MessageRow>(
                    $"""
                     UPDATE {store.Tables.M} SET state = 'waiting', due_on_utc = {time.GetUtcNow()}, attempt = 0, losses = 0, expires_on_utc = NULL,
                         postponed_count = NULL, postponed_ms = NULL, postponed_reason = NULL, unreadable_since_utc = NULL,
                         order_no = CASE WHEN order_no < 0 THEN {MessageOrder.AskForPlace} ELSE order_no END
                     WHERE id = {id} AND state = 'dead'{TenantLabel.Matches(store.Tenant)} RETURNING *
                     """, token)
                .ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        if (!unique) return MessageChange.AnotherWaits;

        Woken(store, retried);
        if (alone is not null) await alone.CommitAsync(ct).ConfigureAwait(false);
        return retried.Count > 0 ? MessageChange.Made : await WhyNotAsync(store, id, ct).ConfigureAwait(false);
    }

    // SQLite waits for another writer only where a transaction begins: a statement that changes rows and answers them, sent on
    // its own, fails at once. Null in the caller's transaction and on PostgreSQL, which need none.
    private async ValueTask<IUnitOfWorkScope?> OneWriterAsync(QueueStoreCall store, CancellationToken ct) {
        if (store.Session.CurrentTransaction is not null
            || (await database.DialectAsync(store.Session, ct).ConfigureAwait(false)).IsPostgreSql)
            return null;

        return await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
    }

    private void Woken(QueueStoreCall store, List<MessageRow> messages) {
        var now = time.GetUtcNow();
        var committed = store.Services.GetRequiredService<QueueCommitted>();
        foreach (var row in messages)
            if (row.State == MessageStates.Waiting) {
                if (row.DueOnUtc <= now) committed.Sent(store.Key, row.Queue, row.Role);
                else committed.Coming(store.Key, row.DueOnUtc, null);
            }
    }

    // Under a savepoint of the caller's transaction, so a newer message that waits leaves it usable: false then.
    private static async ValueTask<bool> TryUniqueAsync(ISqlSession session, Func<CancellationToken, Task> write, CancellationToken ct) {
        const string savepoint = "elarion_queue_unique";
        var transaction = session.CurrentTransaction;
        if (transaction is not null) {
            // Sets the tenant of the rows first: set after the savepoint, it would be taken back with it, and the session
            // would go on as if it stood.
            await session.GetConnectionAsync(ct).ConfigureAwait(false);
            await transaction.SaveAsync(savepoint, ct).ConfigureAwait(false);
        }

        try {
            await write(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (StoreDialect.IsUniqueViolation(ex)) {
            if (transaction is not null) await transaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        if (transaction is not null) await transaction.ReleaseAsync(savepoint, ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public ValueTask<MessageChange> CancelAsync(Guid id, CancellationToken ct = default) {
        return CancelAsync(id, waiting: true, running: true, dead: true, ct);
    }

    /// <inheritdoc />
    public ValueTask<MessageChange> CancelWaitingAsync(Guid id, CancellationToken ct = default) {
        return CancelAsync(id, waiting: true, running: false, dead: false, ct);
    }

    /// <inheritdoc />
    public ValueTask<MessageChange> CancelDeadAsync(Guid id, CancellationToken ct = default) {
        return CancelAsync(id, waiting: false, running: false, dead: true, ct);
    }

    private async ValueTask<MessageChange> CancelAsync(Guid id, bool waiting, bool running, bool dead, CancellationToken ct) {
        await using var store = QueueStoreCall.Open(services);
        await TenantLabel.SaveCallersRowsAsync(store.Services, ct).ConfigureAwait(false);
        await using var unit = await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
            .ConfigureAwait(false);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        if (waiting)
            await LockOrderAsync(store, sql, new SqlStatement($"m.id = {id}{TenantLabel.Matches(store.Tenant)}"), ct).ConfigureAwait(false);
        // Not FOR UPDATE: a transaction that holds a message that runs (EnsureHeldAsync, MessageHold) has its row FOR KEY SHARE, and
        // may wait for what this caller has locked. A claim and a takeover pass over the row all the same.
        var row = await store.Session.QueryFirstOrDefaultAsync<MessageRow>(
                $"SELECT * FROM {store.Tables.M} WHERE id = {id}{TenantLabel.Matches(store.Tenant)}{sql.ForNoKeyUpdate}", ct)
            .ConfigureAwait(false);
        if (row is null) return MessageChange.NotApplicable;
        if (row.State == MessageStates.Running && !running) return MessageChange.Running;
        if (row.State == MessageStates.Dead ? !dead : row.State != MessageStates.Running && !waiting) return MessageChange.NotApplicable;

        if (row.State == MessageStates.Running) {
            await store.Session.ExecuteAsync($"UPDATE {store.Tables.M} SET cancel_requested = true WHERE id = {id}", ct).ConfigureAwait(false);
            // A consumer outside learns it when it asks for more time; no node could stop it.
            if (row.TakenBy is null) store.Services.GetRequiredService<QueueCommitted>().CancelRequested(store.Key, id);
            await unit.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return MessageChange.Requested;
        }

        await store.Session.ExecuteAsync($"DELETE FROM {store.Tables.M} WHERE id = {id}", ct).ConfigureAwait(false);
        if (catalog.Find(row.Name)?.EndedAsync is { } ended) {
            using var tenant = TenantLabel.Enter(store.Services, row.TenantId);
            await ended(store.Services, row.ToEnd(MessageOutcome.Cancelled, null), ct)
                .ConfigureAwait(false);
        }

        // The next one of its key may start now.
        if (row.OrderNo > 0) store.Services.GetRequiredService<QueueCommitted>().Sent(store.Key, row.Queue, row.Role);
        await unit.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        var count = new MessageTally();
        count.Ended(row, MessageOutcome.Cancelled);
        count.Record();
        return MessageChange.Made;
    }

    private static async ValueTask<MessageChange> WhyNotAsync(QueueStoreCall store, Guid id, CancellationToken ct) {
        var state = await store.Session.QueryValueOrDefaultAsync<string?>(
            $"SELECT state FROM {store.Tables.M} WHERE id = {id}{TenantLabel.Matches(store.Tenant)}", ct).ConfigureAwait(false);
        return state == MessageStates.Running ? MessageChange.Running : MessageChange.NotApplicable;
    }
}

/// <summary><see cref="IQueue{T}"/> on the scope's SQL session.</summary>
internal sealed class SqlQueue<T>(SqlQueueStore store, QueueCatalog catalog, IElarionJsonSerialization json, TimeProvider time, IServiceProvider services)
    : IQueue<T> where T : class {
    private static readonly EnqueueOptions Now = new();

    /// <inheritdoc />
    public ValueTask<EnqueuedMessage> EnqueueAsync(T message, CancellationToken ct = default) {
        return EnqueueAsync(message, Now, ct);
    }

    /// <inheritdoc />
    public ValueTask<EnqueuedMessage> EnqueueAsync(T message, EnqueueOptions options, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(options);
        var queue = catalog.For(typeof(T));
        return store.EnqueueAsync(new StoredMessage {
            Id = Guid.CreateVersion7(), Name = queue.Name, Body = queue.Serialize!(message, json.Options), DueAt = options.DueAt,
            Role = options.Role, Key = KeyOf(queue, message), InOrder = queue.InOrder, ContinueAfterFailure = queue.ContinueAfterFailure,
            OneWaiting = queue.OneWaiting, ExpiresAt = options.ExpiresAt ?? time.GetUtcNow() + queue.Expires
        }, ct);
    }

    /// <inheritdoc />
    public ValueTask EnqueueManyAsync(IReadOnlyCollection<T> messages, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(messages);
        var queue = catalog.For(typeof(T));
        return store.EnqueueManyAsync(queue, [.. messages.Select(message => (queue.Serialize!(message, json.Options), KeyOf(queue, message)))], ct);
    }

    /// <inheritdoc />
    public ValueTask<bool> BringForwardAsync(MessageKey key, DateTimeOffset? dueAt = null, CancellationToken ct = default) {
        var queue = catalog.For(typeof(T));
        return store.BringForwardAsync(queue.Name, QueueKeys.Of(services, queue, key), dueAt ?? time.GetUtcNow(), ct);
    }

    private string? KeyOf(QueueHandlerDescriptor queue, T message) {
        return queue.KeyOf is { } keyOf ? QueueKeys.InTenant(services, keyOf(message)) : null;
    }
}
