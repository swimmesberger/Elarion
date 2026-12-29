using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Queues;

/// <summary>Sends claimed messages to their consumer and ends them by its answer (ADR-0275, points 6 and 7).</summary>
/// <param name="roles">The roles this process holds.</param>
/// <param name="options">The options of the queues.</param>
/// <param name="logger">The worker's logger.</param>
/// <param name="stopping">Cancelled when a stopping host does not wait for its handlers any longer.</param>
/// <param name="report">Told of every call once its messages ended or wait again, for the test support.</param>
internal sealed class QueueRunner(WorkerRoles roles, IOptionsMonitor<QueuesOptions> options, ILogger logger, CancellationToken stopping,
    Action<QueueCallReport>? report = null) {
    // After so many messages that failed alone, with no success between them, the rest of a batch waits instead of being
    // tried: the cause is not in the messages.
    internal const int LoneFailuresBeforeWaiting = 3;

    public async Task RunAsync(QueueStoreWorker store, WorkerLease lease, QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> claimed) {
        try {
            await HalveAsync(store, lease, queue, claimed).ConfigureAwait(false);
        }
        catch (Exception ex) {
            logger.LogError(ex, "The queue '{Queue}' could not end {Count} message(s); they run again.", claimed[0].Queue, claimed.Count);
            await store.ReleaseAsync(lease, queue, claimed, stopping).ConfigureAwait(false);
        }
        finally {
            store.LetGo(claimed);
        }
    }

    private async Task HalveAsync(QueueStoreWorker store, WorkerLease lease, QueueHandlerDescriptor queue, IReadOnlyList<MessageRow> claimed) {
        var todo = new Stack<ArraySegment<MessageRow>>();
        // A call is in one tenant, so a batch of several is as many calls, one after the other.
        foreach (var tenant in claimed.GroupBy(static row => row.TenantId, StringComparer.Ordinal).Reverse())
            todo.Push(new ArraySegment<MessageRow>([.. tenant]));

        var loneFailures = 0;
        while (todo.TryPop(out var messages)) {
            // Of a lost registration nobody may have taken them over yet: then they wait again, and no attempt is used up.
            if (stopping.IsCancellationRequested || lease.Lost.IsCancellationRequested) {
                todo.Push(messages);
                break;
            }

            // The role may have moved since the claim: its new holder takes the message.
            if (messages.Any(row => !roles.MayRun(row.Role))) {
                await store.GiveBackAsync(lease, messages, TimeSpan.Zero, null).ConfigureAwait(false);
                continue;
            }

            var (request, error, unreadable) = await CallAsync(store, lease, queue, messages).ConfigureAwait(false);
            if (lease.Lost.IsCancellationRequested) return; // Another node has them, or will.

            // No handler ran. The others of the batch do, without them.
            if (unreadable is not null) {
                await store.SetAsideAsync(lease, queue, unreadable).ConfigureAwait(false);
                if (unreadable.Count < messages.Count)
                    todo.Push(messages.Where(row => !unreadable.Exists(aside => aside.Row.Id == row.Id)).ToArray());
                continue;
            }

            if (error is null) {
                loneFailures = 0;
                continue;
            }

            // What the handler answered counts also when the host stopped meanwhile.
            if (AppError.TryGetRetryAfter(error, out var delay)) {
                await store.PostponeAsync(lease, queue, messages, delay, error, request).ConfigureAwait(false);
                continue;
            }

            if (stopping.IsCancellationRequested) {
                if (queue.RunsAgainWhenLost) todo.Push(messages);
                else await store.LoseAsync(lease, queue, messages, "The call was cut off by the end of its host.", request)
                    .ConfigureAwait(false);
                break;
            }

            if (messages.Count > 1) {
                var half = messages.Count / 2;
                todo.Push(messages[half..]);
                todo.Push(messages[..half]);
                continue;
            }

            await store.FailAsync(lease, queue, messages[0], error, request).ConfigureAwait(false);
            if (++loneFailures < LoneFailuresBeforeWaiting || todo.Count == 0) continue;

            var rest = todo.SelectMany(static segment => segment).ToArray();
            logger.LogWarning(
                "{Failures} messages of the queue '{Queue}' failed one after the other, so {Count} more wait without being tried. "
                + "The last error: {Error}", loneFailures, messages[0].Queue, rest.Length, error.Message);
            await store.GiveBackAsync(lease, rest, (queue.RetryDelay ?? options.CurrentValue.RetryDelay)(Math.Max(1, messages[0].Attempt - messages[0].Losses)), error).ConfigureAwait(false);
            return;
        }

        if (todo.Count > 0)
            await store.GiveBackAsync(lease, [.. todo.SelectMany(static segment => segment)], TimeSpan.Zero, null).ConfigureAwait(false);
    }

    private async Task<Answer> CallAsync(
        QueueStoreWorker store, WorkerLease lease, QueueHandlerDescriptor queue, ArraySegment<MessageRow> messages) {
        var started = Stopwatch.GetTimestamp();
        using var activity = QueueTelemetry.StartCall(messages);
        var answer = await TryAsync(store, lease, queue, messages).ConfigureAwait(false);
        var (request, error, _) = answer;
        report?.Invoke(new QueueCallReport(queue.Name, messages[0].Queue, [.. messages.Select(static row => row.Id)],
            request is IRequestEnvelope envelope ? envelope.Request : request,
            messages.Max(static row => row.Attempt), error));
        QueueTelemetry.EndCall(activity, messages[0].Queue, Stopwatch.GetElapsedTime(started), error?.Message);
        return answer;
    }

    // No error when the messages ended: done, or failed one by one as the batch said.
    private async Task<Answer> TryAsync(
        QueueStoreWorker store, WorkerLease lease, QueueHandlerDescriptor queue, ArraySegment<MessageRow> messages) {
        object? request = null;
        try {
            await using var scope = store.Scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            using var tenant = TenantLabel.Enter(services, messages[0].TenantId);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(lease.Lost, stopping);
            using var cancellable = messages.Count == 1 ? store.MayCancel(messages[0].Id, stop) : default;
            try {
                request = await OpenAsync(queue, services, messages, stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) {
                if (await UnreadableOfAsync(store, queue, services, messages, ex, stop.Token).ConfigureAwait(false) is { } unreadable)
                    return new Answer(null, unreadable[0].Error, unreadable);
                throw;
            }

            var opened = request;
            var count = new MessageTally(request);
            var run = services.GetRequiredService<MessageRun>();
            run.Begin(request, messages.Count == 1 && queue.BatchSize == 1 ? messages[0].Id : null,
                messages.Max(static row => row.Attempt), token => store.EndAsync(services, lease, queue, messages, opened, count, token),
                token => store.HoldAsync(services, lease, messages, token));
            run.IsTestDrain = report is not null;
            if (messages.Count == 1) services.GetRequiredService<MessageHold>().Begin(keep => store.IsHeld(lease, messages[0], keep));
            if (await queue.DispatchAsync!(services, request, stop.Token).ConfigureAwait(false) is { } error) {
                // The message reads and what it is about does not, as the state of a durable object whose alarm is due.
                if (messages.Count > 1 || error.Code != QueueErrors.Unreadable) return new Answer(request, error);

                MessageEndings.LogUnreadable(logger, messages[0], error.Message, null, store.Now);
                return new Answer(request, error, [(messages[0], error)]);
            }

            if (run.CompletedInTransaction || run.CompletedByHandler && !await store.HoldsAnyAsync(lease, messages).ConfigureAwait(false)) {
                count.Record();
                return new Answer(request, null);
            }
        }
        catch (MessagesTakenOverException) {
            logger.LogWarning("The messages of a run of the queue '{Queue}' belong to another node now; its writes were rolled back.",
                messages[0].Queue);
            return new Answer(request, null);
        }
        catch (Exception ex) {
            if (!lease.Lost.IsCancellationRequested && !stopping.IsCancellationRequested)
                logger.LogWarning(ex, "A run of the queue '{Queue}' with {Count} message(s) failed.", messages[0].Queue, messages.Count);
            return new Answer(request, AppError.Internal($"{ex.GetType().FullName}: {ex.Message}", QueueErrors.Exception));
        }

        // No transaction of the handler's own ended them, as with [NoTransaction].
        try {
            await store.EndAsync(lease, queue, messages, request).ConfigureAwait(false);
        }
        catch (MessagesTakenOverException) {
            logger.LogWarning("The messages of a run of the queue '{Queue}' belong to another node now.", messages[0].Queue);
        }

        return new Answer(request, null);
    }

    private static ValueTask<object> OpenAsync(QueueHandlerDescriptor queue, IServiceProvider services, IReadOnlyList<MessageRow> messages,
        CancellationToken ct) {
        return queue.OpenAsync!(services, [.. messages.Select(static row => row.ToStored())], ct);
    }

    // Which of the messages cannot be read, by opening each alone; null when each of them can, so something else is wrong.
    private async Task<List<(MessageRow Row, AppError Error)>?> UnreadableOfAsync(QueueStoreWorker store, QueueHandlerDescriptor queue,
        IServiceProvider services, ArraySegment<MessageRow> messages, Exception why, CancellationToken ct) {
        var json = services.GetRequiredService<IElarionJsonSerialization>().Options;
        List<(MessageRow Row, AppError Error)> unreadable = [];
        foreach (var row in messages) {
            var cause = why;
            if (messages.Count > 1)
                try {
                    await OpenAsync(queue, services, [row], ct).ConfigureAwait(false);
                    continue;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) {
                    cause = ex;
                }

            var safe = UnreadablePayloadException.Of(cause, queue.MessageType, json);
            MessageEndings.LogUnreadable(logger, row, safe.Message, safe, store.Now);
            unreadable.Add((row, MessageEndings.Unreadable(row, safe)));
        }

        return unreadable.Count > 0 ? unreadable : null;
    }

    /// <summary>What became of a call.</summary>
    /// <param name="Request">What its handler got, once the messages were read.</param>
    /// <param name="Error">Why the messages did not end.</param>
    /// <param name="Unreadable">The messages this build cannot read, when that is why.</param>
    private readonly record struct Answer(object? Request, AppError? Error, List<(MessageRow Row, AppError Error)>? Unreadable = null);
}
