using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.Logging;

namespace Elarion.Pipeline;

/// <summary>
/// Wraps a handler in a single <see cref="IUnitOfWork"/> transaction: the inner handler and every write it
/// makes commit atomically on a successful <see cref="IResultLike"/> result and roll back otherwise.
/// </summary>
/// <remarks>
/// The transaction stage of the handler pipeline (ADR-0146). The generator attaches it, when the host registers a unit
/// of work, to every command and every <c>[AllowDuplicates]</c> integration-event consumer, except those whose pipeline
/// already owns the unit of work (<c>[Idempotent]</c> commands and inboxed consumers, so a handler is never wrapped in
/// two nested transactions) and those marked <see cref="NoTransactionAttribute"/>. It sits inside the preview,
/// idempotency and resilience stages and outside the <c>Inner</c> slot.
/// <para>
/// The transaction is opened as the command's <see cref="TransactionAttribute"/> declares, the generator passing the
/// declaration as a constant, and otherwise with the host's <see cref="TransactionOptions"/>: the provider's isolation
/// level and the host's lock timeout (ADR-0147).
/// </para>
/// <para>
/// When the database aborted the transaction (a serialization failure or a deadlock), nothing of it was committed, and
/// this scope owned the transaction, the handler runs again from its first read, up to the declared number of runs,
/// after a short random delay; the after-commit work and the tracked changes of the failed run are discarded first
/// (ADR-0147); the after-commit work is the scope's queue, which the generator passes. A scope that joined an open transaction leaves such a failure to the owner of that transaction, which
/// runs the whole of it again.
/// </para>
/// <para>
/// Any other exception from the handler or from the commit — a deferred constraint is checked only at <c>COMMIT</c> —
/// and an aborted transaction with no run left are classified by the <see cref="IConcurrencyFailureClassifier"/>s and
/// offered to the registered <see cref="IUnitOfWorkFailureTranslator"/>s, with this handler's
/// <see cref="HandlerMetadata"/> so a translator can answer for some handlers only; the first error one returns becomes
/// the command's failed result after the rollback. When none answers, a concurrency failure becomes the framework's
/// conflict (<see cref="ErrorCodes.ConcurrencyConflict"/>, <see cref="ErrorCodes.ConcurrencyContended"/> or
/// <see cref="ErrorCodes.ConcurrencyLocked"/>, ADR-0138), logged as a warning; any other exception, the exception of an
/// integration-event consumer, and that of a handler whose response is not a result propagate.
/// </para>
/// </remarks>
public sealed class TransactionDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    IUnitOfWork unitOfWork,
    IEnumerable<IUnitOfWorkFailureTranslator> failureTranslators,
    IEnumerable<IConcurrencyFailureClassifier> concurrencyFailureClassifiers,
    HandlerMetadata? handler = null,
    ILoggerFactory? loggerFactory = null,
    TransactionDeclaration declaration = default,
    TransactionOptions? options = null,
    AfterCommitWork? afterCommit = null
) : IHandler<TRequest, TResponse> {
    private readonly TransactionOptions _options = options ?? TransactionOptions.Default;

    private readonly UnitOfWorkOptions _unitOfWorkOptions = new() {
        IsolationLevel = declaration.IsolationLevel,
        LockTimeout = declaration.LockTimeout ?? (options ?? TransactionOptions.Default).LockTimeout
    };

    private readonly int _runs = UnitOfWorkRuns.Runs(declaration, options ?? TransactionOptions.Default);

    // The container resolves IEnumerable<T> as an array, so the common case copies nothing; translators and
    // classifiers are asked only on the exception path.
    private readonly IUnitOfWorkFailureTranslator[] _failureTranslators =
        failureTranslators as IUnitOfWorkFailureTranslator[] ?? [.. failureTranslators];

    private readonly IConcurrencyFailureClassifier[] _classifiers =
        concurrencyFailureClassifiers as IConcurrencyFailureClassifier[] ?? [.. concurrencyFailureClassifiers];

    /// <inheritdoc />
    /// <remarks>
    /// Once the handler has returned a successful result the command is logically done, so the commit runs with
    /// <see cref="CancellationToken.None"/>: a cancellation that arrives in the gap between success and commit
    /// must not silently roll back completed work (it would be indistinguishable from cancelling the handler).
    /// The request token still cancels the handler itself; only the finalizing commit is uncancellable.
    /// </remarks>
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        for (var run = 1;; run++) {
            var afterCommitMark = afterCommit?.Mark() ?? 0;
            var ownsTransaction = false;
            ConcurrencyFailureKind aborted;
            UnitOfWorkFailureAnswer<TResponse> answer;
            try {
                // The begin is inside: SQLite reports a busy database when EF Core begins its write transaction.
                await using var scope = await unitOfWork.BeginAsync(_unitOfWorkOptions, ct).ConfigureAwait(false);
                ownsTransaction = scope.OwnsTransaction;
                var response = await inner.HandleAsync(request, ct).ConfigureAwait(false);

                if (ResultInspection.IsSuccess(response))
                    await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                else
                    await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

                return response;
            }
            // The filters run before the scope is disposed, while the failed transaction may still hold its locks, so
            // they do no I/O (the classifiers and translators are synchronous). Disposing the scope then rolls back what
            // the commit or the handler left open (a nested scope only to its savepoint), and only then is the answer
            // logged or the run repeated.
            catch (Exception ex) when (UnitOfWorkRuns.RunAgain(
                                           ex, ownsTransaction, run, _runs, _classifiers, ct, out aborted)) { }
            catch (Exception ex) when (UnitOfWorkFailureAnswers.TryAnswer(
                                           ex, Handler, _failureTranslators, _classifiers, ownsTransaction, out answer)) {
                UnitOfWorkFailureAnswers.Report(answer, loggerFactory);
                return answer.Failure;
            }

            await UnitOfWorkRuns.PrepareAsync(
                    unitOfWork, Handler, aborted, run, afterCommit, afterCommitMark, _options, ct)
                .ConfigureAwait(false);
        }
    }

    // The generated pipeline always passes the metadata; a hand-composed decorator without it falls back to the inner
    // handler's type, which is the handler itself only when this decorator is innermost. Built on the failure path only.
    private HandlerMetadata Handler => handler ?? new HandlerMetadata(inner.GetType(), typeof(TRequest), typeof(TResponse));
}
