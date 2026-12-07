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
/// An exception from the handler or from the commit — a deferred constraint is checked only at <c>COMMIT</c> — is
/// classified by the <see cref="IConcurrencyFailureClassifier"/>s and offered to the registered
/// <see cref="IUnitOfWorkFailureTranslator"/>s, with this handler's <see cref="HandlerMetadata"/> so a translator can
/// answer for some handlers only; the first error one returns becomes the command's failed result after the rollback.
/// When none answers, a concurrency failure becomes the framework's conflict (<see cref="ErrorCodes.ConcurrencyConflict"/>,
/// <see cref="ErrorCodes.ConcurrencyContended"/> or <see cref="ErrorCodes.ConcurrencyLocked"/>, ADR-0138), logged as a
/// warning; any other exception, the exception of an integration-event consumer, and that of a handler whose response
/// is not a result propagate. Nothing is run again.
/// </para>
/// <para>
/// A handler marked <see cref="TransactionIsolationAttribute"/> gets its unit of work at that isolation level; the
/// generator passes the handler's <see cref="HandlerMetadata"/> so the attribute is read once per pipeline, not per
/// call (ADR-0123).
/// </para>
/// </remarks>
public sealed class TransactionDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    IUnitOfWork unitOfWork,
    IEnumerable<IUnitOfWorkFailureTranslator> failureTranslators,
    IEnumerable<IConcurrencyFailureClassifier> concurrencyFailureClassifiers,
    HandlerMetadata? handler = null,
    ILoggerFactory? loggerFactory = null
) : IHandler<TRequest, TResponse> {
    private readonly UnitOfWorkOptions _options = TransactionOptionsCache.For(handler);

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
        UnitOfWorkFailureAnswer<TResponse> answer;
        try {
            // The begin is inside: SQLite reports a busy database when EF Core begins its write transaction.
            await using var scope = await unitOfWork.BeginAsync(_options, ct).ConfigureAwait(false);
            var response = await inner.HandleAsync(request, ct).ConfigureAwait(false);

            if (ResultInspection.IsSuccess(response))
                await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            else
                await scope.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            return response;
        }
        // The filter runs before the scope is disposed, while the failed transaction may still hold its locks, so it
        // does no I/O (the classifiers and translators are synchronous). Disposing the scope then rolls back what the
        // commit or the handler left open (a nested scope only to its savepoint), and only then is the answer logged.
        catch (Exception ex) when (UnitOfWorkFailureAnswers.TryAnswer(
                                       ex, Handler, _failureTranslators, _classifiers, out answer)) {
        }

        UnitOfWorkFailureAnswers.Report(answer, loggerFactory);
        return answer.Failure;
    }

    // The generated pipeline always passes the metadata; a hand-composed decorator without it falls back to the inner
    // handler's type, which is the handler itself only when this decorator is innermost. Built on the failure path only.
    private HandlerMetadata Handler => handler ?? new HandlerMetadata(inner.GetType(), typeof(TRequest), typeof(TResponse));
}

/// <summary>
/// The unit-of-work options a handler declares, read once per handler type: a pipeline is built per scope, and the
/// attribute lookup is reflection.
/// </summary>
internal static class TransactionOptionsCache {
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, UnitOfWorkOptions> Cache = new();

    public static UnitOfWorkOptions For(HandlerMetadata? handler) {
        return handler is null
            ? UnitOfWorkOptions.Default
            : Cache.GetOrAdd(handler.HandlerType, static (_, metadata) =>
                metadata.GetAttribute<TransactionIsolationAttribute>() is { } isolation
                    ? new UnitOfWorkOptions { IsolationLevel = isolation.Level }
                    : UnitOfWorkOptions.Default, handler);
    }
}
