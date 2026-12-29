using System.ComponentModel;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Elarion.Pipeline;

/// <summary>
/// What the owners of a command's unit of work (<see cref="TransactionDecorator{TRequest,TResponse}"/> and
/// <see cref="IdempotencyDecorator{TRequest,TResponse}"/>) do with an exception that ended it (ADR-0138): classify it,
/// ask the application's translators, and answer a concurrency failure no translator answered with a conflict. One
/// helper, so the two owners cannot drift.
/// </summary>
/// <remarks>
/// <see cref="TryAnswer{TResponse}"/> runs while the exception is in flight, possibly in an exception filter before the
/// unit of work rolled back, so it is synchronous and free of I/O; it records the counter, an in-memory add. The
/// warning is written by <see cref="Report{TResponse}"/>, after the rollback.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class UnitOfWorkFailureAnswers {
    internal const string StaleRowMessage = "The record was changed by someone else. Reload it and try again.";

    internal const string ContendedMessage =
        "The request could not be completed because of concurrent activity. Try again.";

    internal const string LockedMessage = "The record is in use. Try again in a moment.";

    internal const string LoggerCategory = "Elarion.Pipeline.ConcurrencyFailures";

    private static readonly Action<ILogger, string, string, Exception?> LogAnswered =
        LoggerMessage.Define<string, string>(
            LogLevel.Warning, new EventId(1, "ConcurrencyFailureAnswered"),
            "Handler {Handler} lost to a concurrent command ({ConcurrencyFailureKind}); answered with a conflict.");

    /// <summary>
    /// Classifies <paramref name="exception"/>, asks <paramref name="translators"/> and, when none answers, answers a
    /// classified failure with the framework's conflict. Returns <see langword="false"/> when the exception keeps
    /// propagating: a cancellation, an exception nobody answered, a response that is not a result, an
    /// integration-event consumer's failure that no translator answered, or an aborted transaction (a serialization
    /// failure or a deadlock) in a scope that does not own it, which the owner of the transaction answers or runs again
    /// (ADR-0147).
    /// </summary>
    public static bool TryAnswer<TResponse>(
        Exception exception,
        HandlerMetadata handler,
        IUnitOfWorkFailureTranslator[] translators,
        IConcurrencyFailureClassifier[] classifiers,
        bool ownsTransaction,
        out UnitOfWorkFailureAnswer<TResponse> answer) {
        answer = default;
        if (exception is OperationCanceledException)
            return false;

        var kind = Classify(exception, classifiers);
        if (kind is { } aborted && !ownsTransaction && UnitOfWorkRuns.IsAborted(aborted))
            return false;

        if (kind is { } classified)
            Record(handler, classified);

        if (translators.Length > 0) {
            var context = new UnitOfWorkFailureContext {
                Exception = exception, Handler = handler, ConcurrencyFailure = kind
            };
            foreach (var translator in translators)
                if (translator.Translate(context) is { } error) {
                    if (!ResultInspection.TryCreateFailure<TResponse>(error, out var translated))
                        return false;

                    answer = new UnitOfWorkFailureAnswer<TResponse>(translated, kind, handler, false);
                    return true;
                }
        }

        // An integration-event consumer keeps its exception, and with it the redelivery (FR-020).
        if (kind is not { } failure || handler.RequestType.IsAssignableTo(typeof(IIntegrationEvent))
                                    || !ResultInspection.TryCreateFailure<TResponse>(ErrorFor(failure), out var conflict))
            return false;

        answer = new UnitOfWorkFailureAnswer<TResponse>(conflict, kind, handler, true);
        return true;
    }

    /// <summary>
    /// The kind of concurrency failure <paramref name="exception"/> is. The SQLSTATE classifier is asked first, so a
    /// database's code wins over a type another classifier reads; then the registered ones, in registration order.
    /// </summary>
    public static ConcurrencyFailureKind? Classify(Exception exception, IConcurrencyFailureClassifier[] classifiers) {
        if (SqlStateConcurrencyFailureClassifier.Instance.Classify(exception) is { } fromCode)
            return fromCode;

        foreach (var classifier in classifiers)
            if (classifier.Classify(exception) is { } kind)
                return kind;

        return null;
    }

    /// <summary>The framework's answer to <paramref name="kind"/>: a conflict with a fixed message and the kind's code.</summary>
    public static AppError ErrorFor(ConcurrencyFailureKind kind) {
        return kind switch {
            ConcurrencyFailureKind.StaleRow => AppError.Conflict(StaleRowMessage, ErrorCodes.ConcurrencyConflict),
            ConcurrencyFailureKind.LockNotAvailable => AppError.Conflict(LockedMessage, ErrorCodes.ConcurrencyLocked),
            _ => AppError.Conflict(ContendedMessage, ErrorCodes.ConcurrencyContended)
        };
    }

    /// <summary>Writes the warning of a default answer; called once the unit of work has rolled back.</summary>
    public static void Report<TResponse>(in UnitOfWorkFailureAnswer<TResponse> answer, ILoggerFactory? loggerFactory) {
        if (!answer.ByDefault || answer.Kind is not { } kind || loggerFactory is null)
            return;

        var logger = loggerFactory.CreateLogger(LoggerCategory);
        if (logger.IsEnabled(LogLevel.Warning))
            LogAnswered(logger, answer.Handler.HandlerType.Name, HandlerTelemetry.ConcurrencyFailureKindTag(kind), null);
    }

    private static void Record(HandlerMetadata handler, ConcurrencyFailureKind kind) {
        var tag = HandlerTelemetry.ConcurrencyFailureKindTag(kind);
        Activity.Current?.SetTag("elarion.concurrency.kind", tag);
        HandlerTelemetry.RecordConcurrencyFailure(handler.HandlerType.Name, tag);
    }
}

/// <summary>
/// The answer to an exception that ended a unit of work: the failed result, the concurrency failure kind if it was one,
/// and whether the framework's default gave it (rather than an application's translator).
/// </summary>
/// <param name="Failure">The failed result.</param>
/// <param name="Kind">The concurrency failure, or <see langword="null"/>.</param>
/// <param name="Handler">The handler whose unit of work ended.</param>
/// <param name="ByDefault">Whether the framework answered, and no translator.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct UnitOfWorkFailureAnswer<TResponse>(
    TResponse Failure,
    ConcurrencyFailureKind? Kind,
    HandlerMetadata Handler,
    bool ByDefault);
