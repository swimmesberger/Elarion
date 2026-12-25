using System.Collections.Concurrent;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Queues;

/// <summary>
/// Runs the messages of every queue on this node (ADR-0268). It claims what is due for a free place, sends it to its
/// handler, and ends it in the handler's transaction; its lease tells the other nodes that it lives.
/// </summary>
internal sealed class QueueWorker(
    IServiceScopeFactory scopes, QueueCatalog catalog, QueuesOptions options, TimeProvider time, ILogger<QueueWorker> logger)
    : BackgroundService {
    // After so many messages that failed alone, with no success between them, the rest of a batch waits instead of being
    // tried: the cause is not in the messages.
    internal const int LoneFailuresBeforeWaiting = 3;

    // A message whose worker died so often is dead, however many attempts it has left: each one cost a process.
    internal const int LossesBeforeDead = 3;

    private readonly ConcurrentDictionary<long, Task> _running = new();
    private readonly SemaphoreSlim _freed = new(0);
    private Node _node = new();
    private long _runs;
    private int _busy;
    private int _aloneRunning;

    // One registration of this node: its id, and the token its runs stop with when the registration is lost.
    private sealed class Node {
        public Guid Id { get; } = Guid.CreateVersion7();
        public CancellationTokenSource Lost { get; } = new();
        public long RenewedAt = Stopwatch.GetTimestamp();
    }

    internal Guid WorkerId => _node.Id;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (catalog.Names.Count == 0) return;

        await RegisterAsync(_node, stoppingToken).ConfigureAwait(false);
        using var ended = new CancellationTokenSource();
        var renewing = RenewAsync(ended.Token);
        try {
            await ClaimAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stops: the runs below give back what they did not end.
        }

        await Task.WhenAll(_running.Values).ConfigureAwait(false);
        await ended.CancelAsync().ConfigureAwait(false);
        await renewing.ConfigureAwait(false);
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"""
                 DELETE FROM elarion_queue_workers w WHERE id = {_node.Id}
                   AND NOT EXISTS (SELECT 1 FROM elarion_queue_messages WHERE worker_id = w.id AND state = 'running')
                 """, CancellationToken.None)
            .ConfigureAwait(false);
    }

    // ---- Claiming ---------------------------------------------------------------------------------

    private async Task ClaimAsync(CancellationToken ct) {
        // The names whose last claim was full have more, so they are claimed again without asking what is due.
        var full = new List<string>();
        var asked = 0L;
        while (true) {
            ct.ThrowIfCancellationRequested();
            var free = options.MaxConcurrency - Volatile.Read(ref _busy);
            if (free <= 0) {
                await _freed.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }

            var claimed = false;
            try {
                IReadOnlyList<DueName> due;
                if (full.Count > 0 && Stopwatch.GetElapsedTime(asked) < options.PollingInterval) {
                    due = [.. full.Select(static name => new DueName { Name = name, Fresh = true, Suspect = false, Alone = false })];
                }
                else {
                    due = await DueAsync(ct).ConfigureAwait(false);
                    asked = Stopwatch.GetTimestamp();
                }

                full.Clear();
                foreach (var name in due) {
                    free = options.MaxConcurrency - Volatile.Read(ref _busy);
                    if (free <= 0) break;

                    var queue = catalog.Find(name.Name)!;
                    // Lost with its worker twice: one at a time, so it is the one that is found when it happens again.
                    if (name.Alone && Interlocked.CompareExchange(ref _aloneRunning, 1, 0) == 0) {
                        var alone = await ClaimAsync(name.Name, Losses.More, 1, ct).ConfigureAwait(false);
                        if (alone.Count == 0) Volatile.Write(ref _aloneRunning, 0);
                        else {
                            Start(queue, alone, true);
                            claimed = true;
                            free--;
                        }
                    }

                    // Lost once: each in a call of its own, as many at once as there are places.
                    if (name.Suspect && free > 0) {
                        var suspects = await ClaimAsync(name.Name, Losses.One, free, ct).ConfigureAwait(false);
                        foreach (var suspect in suspects) Start(queue, [suspect], false);
                        claimed |= suspects.Count > 0;
                        free -= suspects.Count;
                    }

                    if (!name.Fresh || free <= 0) continue;

                    var wanted = free * queue.BatchSize;
                    var messages = await ClaimAsync(name.Name, Losses.None, wanted, ct).ConfigureAwait(false);
                    foreach (var batch in messages.Chunk(queue.BatchSize)) Start(queue, batch, false);
                    claimed |= messages.Count > 0;
                    if (messages.Count == wanted) full.Add(name.Name);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) {
                logger.LogError(ex, "The queue could not claim messages; it tries again at the next poll.");
                full.Clear();
                claimed = false;
            }

            // A place that got free may mean more work, since a run can end a message's follow-up; otherwise the next poll.
            if (!claimed) await _freed.WaitAsync(options.PollingInterval, ct).ConfigureAwait(false);
        }
    }

    private enum Losses { None, One, More }

    private async Task<List<DueName>> DueAsync(CancellationToken ct) {
        var now = time.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryAsync<DueName>(
                $"""
                 SELECT * FROM (
                     SELECT n.name,
                            EXISTS (SELECT 1 FROM elarion_queue_messages m
                                    WHERE m.name = n.name AND m.state = 'waiting' AND m.losses = 0 AND m.due_on_utc <= {now}) AS fresh,
                            EXISTS (SELECT 1 FROM elarion_queue_messages m
                                    WHERE m.name = n.name AND m.state = 'waiting' AND m.losses = 1 AND m.due_on_utc <= {now}) AS suspect,
                            EXISTS (SELECT 1 FROM elarion_queue_messages m
                                    WHERE m.name = n.name AND m.state = 'waiting' AND m.losses > 1 AND m.due_on_utc <= {now}) AS alone
                     FROM unnest({SqlArray.Of(catalog.Names)}) AS n(name)) due
                 WHERE fresh OR suspect OR alone
                 """, ct)
            .ConfigureAwait(false);
    }

    private async Task<List<MessageRow>> ClaimAsync(string name, Losses lost, int count, CancellationToken ct) {
        var node = _node;
        var losses = lost switch {
            Losses.None => SqlStatement.Verbatim("losses = 0"),
            Losses.One => SqlStatement.Verbatim("losses = 1"),
            _ => SqlStatement.Verbatim("losses > 1")
        };
        if (catalog.Find(name)!.ExclusiveKeys) return await ClaimByKeyAsync(node, name, losses, count, ct).ConfigureAwait(false);

        await using var scope = scopes.CreateAsyncScope();
        // The lock on its own row: a node that was taken over claims nothing, and one that is claiming is not taken over
        // before its claim shows. Without it a message would belong to a worker that no longer exists, for ever.
        // Not cancelled half-way: a claim the server made and this node never saw would wait for the lease.
        var rows = await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryAsync<MessageRow>(
                $"""
                 WITH me AS MATERIALIZED (
                     SELECT id FROM elarion_queue_workers WHERE id = {node.Id} FOR KEY SHARE),
                 due AS MATERIALIZED (
                     SELECT id FROM elarion_queue_messages
                     WHERE EXISTS (SELECT 1 FROM me) AND name = {name} AND state = 'waiting' AND {losses} AND due_on_utc <= {time.GetUtcNow()}
                     ORDER BY due_on_utc, id LIMIT {count} FOR UPDATE SKIP LOCKED)
                 UPDATE elarion_queue_messages m
                 SET state = 'running', worker_id = {node.Id}, attempt = m.attempt + 1
                 FROM due WHERE m.id = due.id
                 RETURNING m.*
                 """, CancellationToken.None)
            .ConfigureAwait(false);
        Sort(rows);
        return rows;
    }

    // Messages of one key never run beside each other, and a key's order would say so by itself. Without one the claim has to:
    // it takes the locks of the keys it finds, and only then, in a statement with a snapshot of its own, looks which of them
    // run. A key another claim holds is passed over, so no claim waits for another.
    private async Task<List<MessageRow>> ClaimByKeyAsync(Node node, string name, SqlStatement losses, int count, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        await using var tx = await scope.ServiceProvider.GetRequiredService<ISqlDatabase>().BeginTransactionAsync(ct).ConfigureAwait(false);
        // More than there is room for, since the messages of one key take one place between them.
        var window = Math.Max(count, Math.Min(count * 4, 1000));
        var candidates = await tx.QueryAsync<Candidate>(
                $"""
                 WITH me AS MATERIALIZED (
                     SELECT id FROM elarion_queue_workers WHERE id = {node.Id} FOR KEY SHARE),
                 due AS MATERIALIZED (
                     SELECT m.id, m.key, m.due_on_utc FROM elarion_queue_messages m
                     WHERE EXISTS (SELECT 1 FROM me) AND m.name = {name} AND m.state = 'waiting' AND {losses} AND m.due_on_utc <= {time.GetUtcNow()}
                       AND NOT EXISTS (SELECT 1 FROM elarion_queue_messages r WHERE r.key = m.key AND r.state = 'running')
                     ORDER BY m.due_on_utc, m.id LIMIT {window} FOR UPDATE OF m SKIP LOCKED)
                 SELECT id, key FROM due
                 WHERE key IS NULL OR pg_try_advisory_xact_lock(hashtextextended('elarion.queue.claim:' || key, 0))
                 ORDER BY due_on_utc, id
                 """, ct)
            .ConfigureAwait(false);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var ids = candidates.Where(candidate => candidate.Key is null || keys.Add(candidate.Key)).Take(count)
            .Select(static candidate => candidate.Id).ToArray();
        if (ids.Length == 0) return [];

        var rows = await tx.QueryAsync<MessageRow>(
                $"""
                 UPDATE elarion_queue_messages m
                 SET state = 'running', worker_id = {node.Id}, attempt = m.attempt + 1
                 WHERE m.id = ANY({SqlArray.Of(ids)})
                   AND NOT EXISTS (SELECT 1 FROM elarion_queue_messages r WHERE r.key = m.key AND r.state = 'running')
                 RETURNING m.*
                 """, CancellationToken.None)
            .ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        Sort(rows);
        return rows;
    }

    // UPDATE answers in no order.
    private static void Sort(List<MessageRow> rows) {
        rows.Sort(static (a, b) => a.DueOnUtc != b.DueOnUtc ? a.DueOnUtc.CompareTo(b.DueOnUtc) : a.Id.CompareTo(b.Id));
    }

    private void Start(QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> messages, bool alone) {
        var node = _node;
        var run = Interlocked.Increment(ref _runs);
        Interlocked.Increment(ref _busy);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running[run] = done.Task;
        // The loop's own flow does not travel into the handlers.
        ThreadPool.UnsafeQueueUserWorkItem(
            static state => _ = state.Worker.RunAndFreeAsync(state.Node, state.Queue, state.Messages, state.Alone, state.Run, state.Done),
            (Worker: this, Node: node, Queue: queue, Messages: messages, Alone: alone, Run: run, Done: done), false);
    }

    private async Task RunAndFreeAsync(Node node, QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> messages, bool alone,
        long run, TaskCompletionSource done) {
        try {
            await RunAsync(node, queue, messages).ConfigureAwait(false);
        }
        catch (Exception ex) {
            logger.LogError(ex, "The queue '{Queue}' could not end {Count} message(s); they run again.", queue.Name, messages.Count);
            await ReleaseAsync(node, messages).ConfigureAwait(false);
        }
        finally {
            if (alone) Volatile.Write(ref _aloneRunning, 0);
            Interlocked.Decrement(ref _busy);
            _running.TryRemove(run, out _);
            _freed.Release();
            done.SetResult();
        }
    }

    // ---- Running ----------------------------------------------------------------------------------

    private async Task RunAsync(Node node, QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> claimed) {
        var ct = node.Lost.Token;
        var todo = new Stack<ArraySegment<MessageRow>>();
        todo.Push(new ArraySegment<MessageRow>([.. claimed]));
        var loneFailures = 0;
        while (todo.TryPop(out var messages)) {
            if (_stopping.IsCancellationRequested) {
                todo.Push(messages);
                break;
            }

            var error = await TryAsync(node, queue, messages, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return; // Another node has them.

            if (error is null) {
                loneFailures = 0;
                continue;
            }

            if (_stopping.IsCancellationRequested) {
                todo.Push(messages);
                break;
            }

            if (JobError.TryGetRetryAfter(error, out var delay)) {
                await GiveBackAsync(node, messages, delay, error).ConfigureAwait(false);
                continue;
            }

            if (messages.Count > 1) {
                var half = messages.Count / 2;
                todo.Push(messages[half..]);
                todo.Push(messages[..half]);
                continue;
            }

            await FailAsync(node, queue, messages[0], error).ConfigureAwait(false);
            if (++loneFailures < LoneFailuresBeforeWaiting || todo.Count == 0) continue;

            var rest = todo.SelectMany(static segment => segment).ToArray();
            logger.LogWarning(
                "{Failures} messages of the queue '{Queue}' failed one after the other, so {Count} more wait without being tried. "
                + "The last error: {Error}", loneFailures, queue.Name, rest.Length, error.Message);
            await GiveBackAsync(node, rest, options.RetryDelay(messages[0].Attempt), error).ConfigureAwait(false);
            return;
        }

        if (todo.Count > 0)
            await GiveBackAsync(node, [.. todo.SelectMany(static segment => segment)], TimeSpan.Zero, null).ConfigureAwait(false);
    }

    // Null when the messages ended: done, or failed one by one as the batch said.
    private async Task<AppError?> TryAsync(
        Node node, QueueHandlerDescriptor queue, ArraySegment<MessageRow> messages, CancellationToken ct) {
        object? request = null;
        try {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
            request = await queue.OpenAsync(services, [
                .. messages.Select(static row => new StoredMessage { Id = row.Id, Name = row.Name, Body = row.Body, DueAt = row.DueOnUtc })
            ], stop.Token).ConfigureAwait(false);
            var opened = request;
            var run = services.GetRequiredService<MessageRun>();
            run.Begin(request, messages.Count == 1 && queue.BatchSize == 1 ? messages[0].Id : null,
                messages.Max(static row => row.Attempt), token => EndAsync(services, node, queue, messages, opened, token));
            if (await queue.DispatchAsync(services, request, stop.Token).ConfigureAwait(false) is { } error) return error;
            if (run.CompletedInTransaction) return null;
        }
        catch (MessagesTakenOverException) {
            logger.LogWarning("The messages of a run of the queue '{Queue}' belong to another node now; its writes were rolled back.", queue.Name);
            return null;
        }
        catch (Exception ex) {
            if (!ct.IsCancellationRequested && !_stopping.IsCancellationRequested)
                logger.LogWarning(ex, "A run of the queue '{Queue}' with {Count} message(s) failed.", queue.Name, messages.Count);
            return AppError.Internal($"{ex.GetType().Name}: {ex.Message}");
        }

        // No transaction of the handler's own ended them, as with [NoTransaction].
        try {
            await InTransactionAsync(services => EndAsync(services, node, queue, messages, request, CancellationToken.None))
                .ConfigureAwait(false);
        }
        catch (MessagesTakenOverException) {
            logger.LogWarning("The messages of a run of the queue '{Queue}' belong to another node now.", queue.Name);
        }

        return null;
    }

    // ---- Ending -----------------------------------------------------------------------------------

    // Every write names the worker and the attempt, so a run that lost its messages changes nothing.
    private async ValueTask EndAsync(IServiceProvider services, Node node, QueueHandlerDescriptor queue,
        ArraySegment<MessageRow> messages, object request, CancellationToken ct) {
        var failures = (request as IMessageBatch)?.Failures;
        var done = failures is { Count: > 0 }
            ? messages.Where((_, index) => !failures.ContainsKey(index)).ToArray()
            : [.. messages];
        if (done.Length > 0) {
            var ended = await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                    $"""
                     DELETE FROM elarion_queue_messages m
                     USING unnest({SqlArray.Of(done.Select(static row => row.Id))}, {SqlArray.Of(done.Select(static row => row.Attempt))}) AS e(id, attempt)
                     WHERE m.id = e.id AND m.attempt = e.attempt AND m.worker_id = {node.Id} AND m.state = 'running'
                     """, ct)
                .ConfigureAwait(false);
            if (ended != done.Length) throw new MessagesTakenOverException();

            if (queue.EndedAsync is { } endedAsync)
                foreach (var row in done)
                    await endedAsync(services, new MessageEnd(row.Id, row.Name, MessageOutcome.Done, row.Attempt, null), ct)
                        .ConfigureAwait(false);
        }

        if (failures is null) return;

        foreach (var (index, error) in failures)
            await FailInAsync(services, node, queue, messages[index], error, ct).ConfigureAwait(false);
    }

    private Task FailAsync(Node node, QueueHandlerDescriptor queue, MessageRow message, AppError error) {
        return InTransactionAsync(services => FailInAsync(services, node, queue, message, error, CancellationToken.None));
    }

    private async ValueTask FailInAsync(IServiceProvider services, Node node, QueueHandlerDescriptor queue, MessageRow message,
        AppError error, CancellationToken ct) {
        var session = services.GetRequiredService<ISqlSession>();
        var text = TextOf(error);
        if (IsRetryable(error) && message.Attempt < queue.MaxAttempts) {
            await SupersedeAsync(services, node.Id, [message], ct).ConfigureAwait(false);
            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_queue_messages
                     SET state = 'waiting', worker_id = NULL, error = {text}, due_on_utc = {time.GetUtcNow() + options.RetryDelay(message.Attempt)}
                     WHERE id = {message.Id} AND attempt = {message.Attempt} AND worker_id = {node.Id} AND state = 'running'
                     """, ct)
                .ConfigureAwait(false);
            return;
        }

        var dead = await session.ExecuteAsync(
                $"""
                 UPDATE elarion_queue_messages SET state = 'dead', worker_id = NULL, error = {text}
                 WHERE id = {message.Id} AND attempt = {message.Attempt} AND worker_id = {node.Id} AND state = 'running'
                 """, ct)
            .ConfigureAwait(false);
        if (dead > 0 && queue.EndedAsync is { } endedAsync)
            await endedAsync(services, new MessageEnd(message.Id, message.Name, MessageOutcome.Dead, message.Attempt, text), ct)
                .ConfigureAwait(false);
    }

    // What a run could not end waits again, with its attempt used. This worker lives and renews its lease, so nobody else
    // would ever take it: it goes on until the write succeeds or the messages belong to another node.
    // Messages that would wait again while a newer one of their key waits, of which only one may: they end instead, before
    // the others are written. The unique index decides a race with a send: the write that loses rolls back and is repeated.
    private async ValueTask SupersedeAsync(IServiceProvider services, Guid workerId, IReadOnlyList<MessageRow> messages, CancellationToken ct) {
        if (!messages.Any(static row => row.OneWaiting)) return;

        var superseded = await services.GetRequiredService<ISqlSession>().QueryAsync<MessageRow>(
                $"""
                 DELETE FROM elarion_queue_messages m
                 WHERE m.id = ANY({SqlArray.Of(messages.Select(static row => row.Id))}) AND m.worker_id = {workerId} AND m.state = 'running'
                   AND m.one_waiting AND EXISTS (
                       SELECT 1 FROM elarion_queue_messages w WHERE w.name = m.name AND coalesce(w.key, '') = coalesce(m.key, '')
                         AND w.state = 'waiting' AND w.one_waiting)
                 RETURNING m.*
                 """, ct)
            .ConfigureAwait(false);
        foreach (var row in superseded)
            if (catalog.Find(row.Name)?.EndedAsync is { } endedAsync)
                await endedAsync(services, new MessageEnd(row.Id, row.Name, MessageOutcome.Superseded, row.Attempt, row.Error), ct)
                    .ConfigureAwait(false);
    }

    private async Task ReleaseAsync(Node node, IReadOnlyList<MessageRow> messages) {
        while (!node.Lost.IsCancellationRequested) {
            try {
                await InTransactionAsync(async services => {
                    await SupersedeAsync(services, node.Id, messages, CancellationToken.None).ConfigureAwait(false);
                    await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                            $"""
                             UPDATE elarion_queue_messages
                             SET state = 'waiting', worker_id = NULL, due_on_utc = {time.GetUtcNow() + options.RetryDelay(messages[0].Attempt)}
                             WHERE id = ANY({SqlArray.Of(messages.Select(static row => row.Id))}) AND worker_id = {node.Id} AND state = 'running'
                             """, CancellationToken.None)
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) {
                logger.LogWarning(ex, "{Count} message(s) could not be released; trying again.", messages.Count);
                // A stopping host leaves them to its lease, which ends with it.
                if (_stopping.IsCancellationRequested) return;
                await Task.Delay(options.PollingInterval, _stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    // Back to waiting with the attempt the claim counted given back.
    private Task GiveBackAsync(Node node, IReadOnlyList<MessageRow> messages, TimeSpan delay, AppError? error) {
        var text = error is null ? null : TextOf(error);
        return InTransactionAsync(async services => {
            await SupersedeAsync(services, node.Id, messages, CancellationToken.None).ConfigureAwait(false);
            await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                    $"""
                     UPDATE elarion_queue_messages
                     SET state = 'waiting', worker_id = NULL, attempt = attempt - 1, error = coalesce({text}, error),
                         due_on_utc = CASE WHEN {delay > TimeSpan.Zero} THEN {time.GetUtcNow() + delay} ELSE due_on_utc END
                     WHERE id = ANY({SqlArray.Of(messages.Select(static row => row.Id))}) AND worker_id = {node.Id} AND state = 'running'
                     """, CancellationToken.None)
                .ConfigureAwait(false);
        });
    }

    private async Task InTransactionAsync(Func<IServiceProvider, ValueTask> write) {
        for (var round = 1;; round++)
            try {
                await using var scope = scopes.CreateAsyncScope();
                await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, CancellationToken.None).ConfigureAwait(false);
                await write(scope.ServiceProvider).ConfigureAwait(false);
                await unit.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (round < 3 && SqlQueueStore.IsUniqueViolation(ex)) {
                // A message of the key was sent meanwhile; the next round sees it.
            }
    }

    private static bool IsRetryable(AppError error) {
        return error.Kind == ErrorKind.Internal
               || (error.Kind == ErrorKind.Conflict && error.Code.StartsWith("concurrency.", StringComparison.Ordinal));
    }

    private static string TextOf(AppError error) {
        var text = $"{error.Code}: {error.Message}";
        return text.Length <= 2000 ? text : text[..2000];
    }

    // ---- The lease --------------------------------------------------------------------------------

    private async Task RegisterAsync(Node node, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"""
                 INSERT INTO elarion_queue_workers (id, node, lease_until)
                 VALUES ({node.Id}, {Environment.MachineName}, now() + {options.LeaseDuration})
                 """, ct)
            .ConfigureAwait(false);
        Volatile.Write(ref node.RenewedAt, Stopwatch.GetTimestamp());
    }

    // It goes on while the runs of a stopping host end, so their messages stay theirs.
    private async Task RenewAsync(CancellationToken ended) {
        var repaired = Stopwatch.GetTimestamp();
        while (true) {
            await Task.Delay(options.LeaseDuration / 5, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ended.IsCancellationRequested) return;

            var node = _node;
            try {
                bool renewed;
                await using (var scope = scopes.CreateAsyncScope())
                    renewed = await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                        $"UPDATE elarion_queue_workers SET lease_until = now() + {options.LeaseDuration} WHERE id = {node.Id}",
                        CancellationToken.None).ConfigureAwait(false) > 0;
                if (renewed) Volatile.Write(ref node.RenewedAt, Stopwatch.GetTimestamp());
                else await StartAnewAsync(node).ConfigureAwait(false);

                await TakeOverAsync().ConfigureAwait(false);
                if (Stopwatch.GetElapsedTime(repaired) >= MessageOrder.RepairInterval) {
                    await using var scope = scopes.CreateAsyncScope();
                    await MessageOrder.FreeBlockedAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), CancellationToken.None)
                        .ConfigureAwait(false);
                    repaired = Stopwatch.GetTimestamp();
                }
            }
            catch (Exception ex) {
                logger.LogWarning(ex, "The queue's lease could not be renewed.");
                if (Stopwatch.GetElapsedTime(Volatile.Read(ref node.RenewedAt)) > options.LeaseDuration)
                    await node.Lost.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task StartAnewAsync(Node lost) {
        logger.LogWarning("Another node took this node's messages over, because its lease had ended; it starts anew.");
        var next = new Node();
        await RegisterAsync(next, CancellationToken.None).ConfigureAwait(false);
        _node = next;
        await lost.Lost.CancelAsync().ConfigureAwait(false);
    }

    /// <summary>Takes the messages of the workers whose lease ended: they wait again as suspects, or are dead.</summary>
    internal Task TakeOverAsync() {
        return InTransactionAsync(async services => {
            var session = services.GetRequiredService<ISqlSession>();
            var gone = await session.QueryValuesAsync<Guid>(
                $"SELECT id FROM elarion_queue_workers WHERE lease_until < now() FOR UPDATE SKIP LOCKED", CancellationToken.None)
                .ConfigureAwait(false);
            if (gone.Count == 0) return;

            var messages = await session.QueryAsync<MessageRow>(
                    $"{MessageRow.Select} WHERE worker_id = ANY({SqlArray.Of(gone)}) AND state = 'running' FOR UPDATE", CancellationToken.None)
                .ConfigureAwait(false);
            var dead = messages.Where(row => catalog.Find(row.Name) is { } queue
                                                 && (row.Attempt >= queue.MaxAttempts || row.Losses + 1 >= LossesBeforeDead)).ToArray();
            const string lost = "worker.lost: The process that ran the message died or lost its lease.";
            foreach (var worker in messages.Except(dead).GroupBy(static row => row.WorkerId!.Value))
                await SupersedeAsync(services, worker.Key, [.. worker], CancellationToken.None).ConfigureAwait(false);
            await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_queue_messages
                     SET state = CASE WHEN id = ANY({SqlArray.Of(dead.Select(static row => row.Id))}) THEN 'dead' ELSE 'waiting' END,
                         worker_id = NULL, losses = losses + 1, error = {lost}
                     WHERE id = ANY({SqlArray.Of(messages.Select(static row => row.Id))})
                     """, CancellationToken.None)
                .ConfigureAwait(false);
            foreach (var row in dead)
                if (catalog.Find(row.Name)!.EndedAsync is { } endedAsync)
                    await endedAsync(services, new MessageEnd(row.Id, row.Name, MessageOutcome.WorkerLost, row.Attempt, lost),
                        CancellationToken.None).ConfigureAwait(false);

            await session.ExecuteAsync($"DELETE FROM elarion_queue_workers WHERE id = ANY({SqlArray.Of(gone)})", CancellationToken.None)
                .ConfigureAwait(false);
            logger.LogWarning("Took over {Count} message(s) of {Workers} lost worker(s).", messages.Count, gone.Count);
        });
    }

    private CancellationToken _stopping;

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken) {
        _stop = new CancellationTokenSource();
        _stopping = _stop.Token;
        return base.StartAsync(cancellationToken);
    }

    private CancellationTokenSource? _stop;

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken) {
        if (_stop is { } stop) await stop.CancelAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    // The messages of a run belong to another worker: the handler's transaction rolls back.
    private sealed class MessagesTakenOverException() : Exception("The messages belong to another worker.");
}
