using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Queues;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Journals;

/// <summary>Takes a slice of a consumer through its entries, call by call (ADR-0275, points 6, 7 and 17).</summary>
/// <param name="roles">The roles this process holds.</param>
/// <param name="options">The options of the journals.</param>
/// <param name="time">The host's clock.</param>
/// <param name="logger">The worker's logger.</param>
/// <param name="stopping">Cancelled when a stopping host does not wait for its handlers any longer.</param>
/// <param name="report">Told of every call once its entries are done or failed, for the test support.</param>
internal sealed class JournalRunner(WorkerRoles roles, IOptionsMonitor<JournalsOptions> options, TimeProvider time, ILogger logger,
    CancellationToken stopping, Action<JournalCallReport>? report = null) {
    // After so many entries that failed alone, with no success between them, the consumer waits before each next one: the
    // cause is not in the entries.
    internal const int LoneFailuresBeforeWaiting = 3;
    private static readonly TimeSpan MinWait = TimeSpan.FromSeconds(1);

    public async Task RunAsync(JournalStoreWorker store, WorkerLease lease, WatchedSlice slice, EntryPage? page) {
        var regular = false;
        try {
            page ??= await store.ReadPageAsync(slice, stopping).ConfigureAwait(false);
            await RunPageAsync(store, lease, slice, page).ConfigureAwait(false);
            regular = !lease.Lost.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
            // The host stops; the entries stay where they are.
        }
        catch (SliceTakenOverException) {
            logger.LogWarning("Entries of the journal consumer '{Consumer}' belong to another node now, or its position was set; the writes of the "
                              + "call were rolled back.", slice.Consumer.Descriptor.Name);
        }
        catch (Exception ex) {
            logger.LogError(ex, "The position of the journal consumer '{Consumer}' could not be moved; its entries run again.",
                slice.Consumer.Descriptor.Name);
        }
        finally {
            store.Ended(slice, regular);
        }
    }

    private async Task RunPageAsync(JournalStoreWorker store, WorkerLease lease, WatchedSlice slice, EntryPage page) {
        var consumer = slice.Consumer;
        var entries = page.Entries;
        // Asked after the position was read, and nobody but this run adds one for the slice: see JournalStoreWorker.EndAsync.
        var failed = slice.FailedKeys = slice.HasFailed
            ? await store.FailedKeysAsync(slice, entries, stopping).ConfigureAwait(false)
            : new HashSet<string>(StringComparer.Ordinal);
        var elsewhere = await ElsewhereAsync(store, consumer.Descriptor, entries, failed).ConfigureAwait(false);
        // Where the calls of a batch that failed end, the nearest on top.
        var ends = new Stack<int>();
        for (var from = 0; from < entries.Count;) {
            // Between two calls it stops for whatever changed meanwhile.
            if (stopping.IsCancellationRequested || lease.Lost.IsCancellationRequested || consumer.Stopped || slice.LetGo || store.Yields
                || slice.HeldUntil > time.GetUtcNow()) return;

            var alone = slice.Careful > 0 || consumer.FailedInARow >= LoneFailuresBeforeWaiting;
            var size = alone ? 1 : consumer.Descriptor.BatchSize;
            var to = ends.TryPop(out var nearest) ? nearest : EndOf(entries, from, size, consumer.Descriptor, failed, elsewhere);
            var all = entries.Skip(from).Take(to - from).ToArray();
            var call = new EntryCall([.. all.Where(entry => !IsPassedOn(consumer.Descriptor, entry, failed, elsewhere))], all,
                to == entries.Count ? page.UpTo : all[^1].Number);
            if (call.Handled.Count == 0) {
                await store.EndAsync(lease, slice, call, null, 1).ConfigureAwait(false);
                JournalStoreWorker.Moved(slice, call, null);
                from = to;
                continue;
            }

            var number = call.Handled[0].Number;
            if (slice.Careful > 0 && slice.Trying == number && slice.Losses >= JournalStoreWorker.LossesBeforeDead) {
                var lost = AppError.Internal($"{slice.Losses} processes died while they ran the entry.", QueueErrors.Lost);
                logger.LogError("The entry {Number} of the journal '{Journal}' is dead for the consumer '{Consumer}': {Losses} processes died with it.",
                    number, consumer.Descriptor.Journal, consumer.Descriptor.Name, slice.Losses);
                await FailAsync(store, lease, slice, call, lost, consumer.Descriptor.MaxAttempts, failed).ConfigureAwait(false);
                from = to;
                continue;
            }

            var (error, failures) = await CallAsync(store, lease, slice, call).ConfigureAwait(false);
            if (error is null) {
                foreach (var index in failures?.Keys ?? [])
                    if (JournalPrivateQueues.KeyOf(consumer.Descriptor, call.Handled[index], failed) is { } key) failed.Add(key);
                from = to;
                if (failures is null || failures.Count < call.Handled.Count) consumer.Succeeded();
                else if (await WaitAfterFailureAsync(store, lease, slice, failures[0]).ConfigureAwait(false)) return;
                continue;
            }

            // Another node has them, or will.
            if (lease.Lost.IsCancellationRequested) return;

            // What the handler answered counts also when the host stopped meanwhile.
            if (AppError.TryGetRetryAfter(error, out var delay)) {
                // A second at least, so a service that says "now" is not asked in a loop.
                var until = time.GetUtcNow() + (delay < MinWait ? MinWait : delay);
                await store.WaitAsync(lease, slice, error.Data is RetryAfterData { HoldQueue: true }
                    ? JournalStoreWorker.Reach.Everywhere
                    : JournalStoreWorker.Reach.Slice, until, error.Message).ConfigureAwait(false);
                return;
            }

            if (stopping.IsCancellationRequested) return;

            if (call.Handled.Count > 1) {
                ends.Push(to);
                ends.Push(from + Array.IndexOf(all, call.Handled[call.Handled.Count / 2]));
                continue;
            }

            await FailAsync(store, lease, slice, call, error, 1, failed).ConfigureAwait(false);
            from = to;
            if (await WaitAfterFailureAsync(store, lease, slice, error).ConfigureAwait(false)) return;
        }

        slice.Seen = Math.Max(slice.Seen, page.UpTo);
    }

    // The entries of one tenant from an index on, until the handler would get more than its size.
    private static int EndOf(IReadOnlyList<EntryRow> entries, int from, int size, JournalConsumerDescriptor consumer, HashSet<string> failed,
        HashSet<long> elsewhere) {
        var tenant = entries[from].TenantId;
        var handled = 0;
        for (var at = from; at < entries.Count; at++) {
            if (entries[at].TenantId != tenant) return at;
            if (!IsPassedOn(consumer, entries[at], failed, elsewhere) && ++handled > size) return at;
        }

        return entries.Count;
    }

    // The numbers of the entries for a role that another node holds; their keys count as failed. Decided once for the page, so
    // the entries of a key stay together when the role changes hands meanwhile.
    private async Task<HashSet<long>> ElsewhereAsync(JournalStoreWorker store, JournalConsumerDescriptor consumer, IReadOnlyList<EntryRow> entries,
        HashSet<string> failed) {
        HashSet<long> found = [];
        if (consumer.RoleOf is null) return found;

        await using var scope = store.Scopes.CreateAsyncScope();
        foreach (var entry in entries) {
            using var tenant = TenantLabel.Enter(scope.ServiceProvider, entry.TenantId);
            if (roles.MayRun(JournalPrivateQueues.RoleOf(scope.ServiceProvider, consumer, entry))) continue;

            found.Add(entry.Number);
            if (JournalPrivateQueues.KeyOf(consumer, entry, failed) is { } key) failed.Add(key);
        }

        return found;
    }

    // Whether the private queue gets the entry in place of the handler.
    private static bool IsPassedOn(JournalConsumerDescriptor consumer, EntryRow entry, HashSet<string> failed, HashSet<long> elsewhere) {
        if (elsewhere.Contains(entry.Number)) return true;

        return failed.Count > 0 && JournalPrivateQueues.KeyOf(consumer, entry, failed) is { } key && failed.Contains(key);
    }

    // The entry goes to the private queue, which tries it again or keeps it as dead.
    private static async Task FailAsync(JournalStoreWorker store, WorkerLease lease, WatchedSlice slice, EntryCall call, AppError error,
        int attempts, HashSet<string> failed) {
        var failures = new Dictionary<int, AppError> { [0] = error };
        await store.EndAsync(lease, slice, call, failures, attempts).ConfigureAwait(false);
        JournalStoreWorker.Moved(slice, call, failures);
        if (JournalPrivateQueues.KeyOf(slice.Consumer.Descriptor, call.Handled[0], failed) is { } key) failed.Add(key);
    }

    // Whether the consumer waits now.
    private async Task<bool> WaitAfterFailureAsync(JournalStoreWorker store, WorkerLease lease, WatchedSlice slice, AppError error) {
        var consumer = slice.Consumer;
        var failures = consumer.Failed();
        if (failures < LoneFailuresBeforeWaiting) return false;

        var delay = options.CurrentValue.RetryDelay(failures - LoneFailuresBeforeWaiting + 1);
        logger.LogWarning(
            "{Failures} entries of the journal '{Journal}' failed one after the other for the consumer '{Consumer}', so it waits {Delay} before "
            + "each next one until one succeeds. The last error: {Error}", failures, consumer.Descriptor.Journal, consumer.Descriptor.Name, delay,
            error.Message);
        await store.WaitAsync(lease, slice, JournalStoreWorker.Reach.Worker, time.GetUtcNow() + delay, error.Message).ConfigureAwait(false);
        return true;
    }

    private async Task<(AppError? Error, IReadOnlyDictionary<int, AppError>? Failures)> CallAsync(JournalStoreWorker store, WorkerLease lease,
        WatchedSlice slice, EntryCall call) {
        if (slice.Careful == 0) return await TracedAsync(store, lease, slice, call, 1).ConfigureAwait(false);

        var suspect = slice.Trying == call.Handled[0].Number && slice.Losses >= JournalStoreWorker.LossesBeforeDead - 1;
        if (suspect) await store.Alone.WaitAsync(stopping).ConfigureAwait(false);
        try {
            await store.MarkAsync(lease, slice, call.Handled[0].Number).ConfigureAwait(false);
            return await TracedAsync(store, lease, slice, call, slice.Losses + 1).ConfigureAwait(false);
        }
        finally {
            if (suspect) store.Alone.Release();
        }
    }

    private async Task<(AppError? Error, IReadOnlyDictionary<int, AppError>? Failures)> TracedAsync(JournalStoreWorker store, WorkerLease lease,
        WatchedSlice slice, EntryCall call, int attempt) {
        var consumer = slice.Consumer.Descriptor;
        var started = Stopwatch.GetTimestamp();
        using var activity = JournalTelemetry.StartCall(consumer.Name, consumer.Journal, call.Handled);
        var (request, error) = await TryAsync(store, lease, slice, call, attempt).ConfigureAwait(false);
        var failures = error is null ? (request as IMessageBatch)?.Failures : null;
        if (failures is { Count: 0 }) failures = null;
        if (error is null) JournalStoreWorker.Moved(slice, call, failures);
        report?.Invoke(new JournalCallReport(consumer.Name, [.. call.Handled.Select(entry => JournalHash.MessageId(consumer.Name, entry.Id))], request, attempt, error, false));
        JournalTelemetry.EndCall(activity, consumer.Name, Stopwatch.GetElapsedTime(started), error?.Message);
        return (error, failures);
    }

    // No error when the position moved: the entries are done, or failed one by one as the batch said.
    private async Task<(object? Request, AppError? Error)> TryAsync(JournalStoreWorker store, WorkerLease lease, WatchedSlice slice, EntryCall call,
        int attempt) {
        var consumer = slice.Consumer.Descriptor;
        object? request = null;
        try {
            await using var scope = store.Scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            using var tenant = TenantLabel.Enter(services, call.All[0].TenantId);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(lease.Lost, stopping);
            var stored = call.Handled.Select(entry => entry.ToStored(consumer.Name)).ToArray();
            request = await consumer.OpenAsync(services, stored, stop.Token).ConfigureAwait(false);
            var batch = request as IMessageBatch;
            var run = services.GetRequiredService<MessageRun>();
            run.Begin(request, consumer.BatchSize == 1 ? stored[0].MessageId : null, attempt,
                token => store.EndAsync(services, lease, slice, call, batch?.Failures, 1, token), token => store.HoldAsync(services, lease, slice, token));
            run.IsTestDrain = report is not null;
            if (await consumer.DispatchAsync(services, request, stop.Token).ConfigureAwait(false) is { } error) return (request, error);
            if (run.CompletedInTransaction
                || run.CompletedByHandler && await store.IsMovedAsync(lease, slice, call).ConfigureAwait(false)) return (request, null);
        }
        catch (SliceTakenOverException) {
            throw;
        }
        catch (Exception ex) {
            if (!lease.Lost.IsCancellationRequested && !stopping.IsCancellationRequested)
                logger.LogWarning(ex, "A call of the journal consumer '{Consumer}' with {Count} entries failed.", consumer.Name, call.Handled.Count);
            return (request, AppError.Internal($"{ex.GetType().FullName}: {ex.Message}", QueueErrors.Exception));
        }

        // No transaction of the handler's own moved it, as with [NoTransaction].
        await store.EndAsync(lease, slice, call, (request as IMessageBatch)?.Failures, 1).ConfigureAwait(false);
        return (request, null);
    }
}
