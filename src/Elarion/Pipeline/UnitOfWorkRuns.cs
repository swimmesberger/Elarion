using System.ComponentModel;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;

namespace Elarion.Pipeline;

/// <summary>
/// When the owner of a command's unit of work runs it again (ADR-0147): the database aborted the transaction (a
/// serialization failure or a deadlock, as the concurrency classifiers say), so nothing of it was committed; the scope
/// owned the transaction, so the whole of it is repeated from its first read; a run is left; and the caller has not
/// cancelled. One helper, so the owners cannot drift: the pipeline's decorators, a workflow's step and a durable object's turn.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class UnitOfWorkRuns {
    /// <summary>The number of runs in all a declaration and the host's options allow.</summary>
    public static int Runs(in TransactionDeclaration declaration, TransactionOptions options) {
        var retries = declaration.Retries ?? options.Retries;
        return 1 + Math.Max(0, retries);
    }

    /// <summary>
    /// Whether <paramref name="exception"/> ended a transaction that may run again. Runs in an exception filter, before
    /// the scope rolled back, so it is synchronous and free of I/O.
    /// </summary>
    public static bool RunAgain(
        Exception exception,
        bool ownsTransaction,
        int run,
        int runs,
        IConcurrencyFailureClassifier[] classifiers,
        CancellationToken ct,
        out ConcurrencyFailureKind kind) {
        kind = default;
        if (run >= runs || !ownsTransaction || ct.IsCancellationRequested || exception is OperationCanceledException)
            return false;

        if (UnitOfWorkFailureAnswers.Classify(exception, classifiers) is not { } classified || !IsAborted(classified))
            return false;

        kind = classified;
        return true;
    }

    /// <summary>A serialization failure or a deadlock: the database rolled the transaction back so another could finish.</summary>
    public static bool IsAborted(ConcurrencyFailureKind kind) {
        return kind is ConcurrencyFailureKind.SerializationFailure or ConcurrencyFailureKind.Deadlock;
    }

    /// <summary>
    /// Records the repeated run, discards what the failed run left in the scope (the after-commit work it enqueued in
    /// <paramref name="afterCommit"/> since <paramref name="afterCommitMark"/>, the change trackers of the enlisted
    /// contexts) and waits a random delay.
    /// </summary>
    public static async ValueTask PrepareAsync(
        IUnitOfWork unitOfWork,
        HandlerMetadata handler,
        ConcurrencyFailureKind kind,
        int run,
        AfterCommitWork? afterCommit,
        int afterCommitMark,
        TransactionOptions options,
        CancellationToken ct) {
        var tag = HandlerTelemetry.ConcurrencyFailureKindTag(kind);
        Activity.Current?.AddEvent(new ActivityEvent("elarion.transaction.run_again",
            tags: new ActivityTagsCollection { { "elarion.concurrency.kind", tag }, { "elarion.transaction.run", run } }));
        HandlerTelemetry.RecordConcurrencyFailure(handler.HandlerType.Name, tag);
        HandlerTelemetry.RecordTransactionRetry(handler.HandlerType.Name, tag);

        afterCommit?.DiscardTo(afterCommitMark);
        await unitOfWork.ResetAsync(ct).ConfigureAwait(false);

        var ceiling = options.RetryDelay * (1 << Math.Min(run - 1, 10));
        if (ceiling > TimeSpan.Zero)
            await Task.Delay(ceiling * Random.Shared.NextDouble(), ct).ConfigureAwait(false);
    }
}
