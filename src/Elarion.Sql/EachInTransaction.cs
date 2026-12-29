using System.ComponentModel;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql;

/// <summary>
/// The loop behind <c>RunEachInTransactionAsync</c>: what counts as committed, skipped and failed, what is logged and what
/// ends the run.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class EachInTransaction {
    private static readonly Action<ILogger, object?, Exception?> ItemFailed = LoggerMessage.Define<object?>(
        LogLevel.Error,
        new EventId(1, "EachInTransactionItemFailed"),
        "The work for item {Item} failed; its transaction was rolled back and the run continues.");

    /// <summary>
    /// Calls <paramref name="runItem"/> for each item in order, which runs the item in its own transaction and answers
    /// whether it committed, and <paramref name="discard"/> before the first one, to drop what was read before its
    /// transaction, and after each one, also a failed one, to drop what the item left in the scope.
    /// </summary>
    public static async Task<EachInTransactionResult> RunAsync<TItem>(
        IEnumerable<TItem> items,
        Func<TItem, CancellationToken, Task<bool>> runItem,
        Func<ValueTask> discard,
        ILogger logger,
        CancellationToken ct) {
        // Snapshot: the work may change the rows a deferred query would still be reading.
        var snapshot = items as IReadOnlyCollection<TItem> ?? [.. items];
        int committed = 0, skipped = 0, failed = 0;
        await discard().ConfigureAwait(false);

        foreach (var item in snapshot) {
            ct.ThrowIfCancellationRequested();
            try {
                if (await runItem(item, ct).ConfigureAwait(false)) committed++;
                else skipped++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) {
                failed++;
                ItemFailed(logger, item, ex);
            }
            finally {
                await discard().ConfigureAwait(false);
            }
        }

        return new EachInTransactionResult { Committed = committed, Skipped = skipped, Failed = failed };
    }

    /// <summary>Runs one item in a unit of work of its own: commits on <see langword="true"/>, rolls back otherwise.</summary>
    public static async Task<bool> RunItemAsync<TItem>(
        IUnitOfWork unitOfWork,
        TItem item,
        Func<TItem, CancellationToken, ValueTask<bool>> work,
        CancellationToken ct) {
        var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        await using (scope.ConfigureAwait(false)) {
            if (!await work(item, ct).ConfigureAwait(false))
                return false; // disposing the scope rolls it back

            // Saves the changes of every enlisted EF Core context, then commits.
            await scope.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
    }
}
