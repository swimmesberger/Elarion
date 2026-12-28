using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Diagnostics;
using Elarion.Idempotency;
using Microsoft.Extensions.Logging;

namespace Elarion.Pipeline;

/// <summary>
/// Makes a command handler idempotent. It owns a single <see cref="IUnitOfWork"/> transaction in which it
/// claims the idempotency key (an atomic, unique-constrained write), runs the handler so the handler's business
/// writes commit together with the key, and — on a duplicate — replays the first request's stored result.
/// </summary>
/// <remarks>
/// <para>
/// Auto-attached by the handler generator for handlers carrying <see cref="IdempotentAttribute"/>, just inside
/// caching/feature-gate/authorization and outside the handler's own work. See the idempotency concept doc.
/// </para>
/// <para>
/// The same decorator is the <b>inbox</b> for handler-form integration-event consumers (ADR-0022): the generator
/// attaches it with a <see cref="IdempotencyScope.Consumer"/>-scoped policy whose key is the delivered message id,
/// so a redelivered event replays the recorded success instead of re-running the consumer's effect.
/// <paramref name="currentUser"/> is nullable because a delivery scope has no caller — it is only consulted for
/// <see cref="IdempotencyScope.CurrentUser"/>-scoped keys.
/// </para>
/// <para>
/// An exception anywhere from the claim to the commit — in the handler, completing the key, or the commit itself —
/// gives up the key and rolls back. It is then answered as <see cref="TransactionDecorator{TRequest,TResponse}"/>
/// answers it (ADR-0138): the registered <see cref="IUnitOfWorkFailureTranslator"/>s first, then the framework's
/// conflict for a concurrency failure; otherwise it propagates. Such an answer is never stored as the key's outcome, so
/// the same key sent again runs the command again. The inbox keeps the exception of a consumer, and with it the
/// redelivery, unless a translator answers it.
/// </para>
/// <para>
/// A stored answer this build cannot read is answered as <see cref="ErrorCodes.IdempotencyAnswerUnreadable"/>: the command was
/// carried out, so it does not run again (ADR-0315).
/// </para>
/// <para>
/// A transaction the database aborted (a serialization failure or a deadlock) runs again under the same conditions as in
/// <see cref="TransactionDecorator{TRequest,TResponse}"/> (ADR-0147): the whole run, the claim included, since the
/// claim rolled back with the transaction; the outcome stored under the key is that of the run that commits. The
/// command's <see cref="TransactionAttribute"/> sets the isolation level and the number of runs; the lock timeout stays
/// the claim's own.
/// </para>
/// </remarks>
public sealed class IdempotencyDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    IUnitOfWork unitOfWork,
    IIdempotencyStore store,
    IIdempotencyKeyAccessor keyAccessor,
    IIdempotencyPayloadPolicy<TRequest, TResponse> policy,
    ICurrentUser? currentUser,
    JsonSerializerOptions jsonOptions,
    IEnumerable<IUnitOfWorkFailureTranslator>? failureTranslators = null,
    IEnumerable<IConcurrencyFailureClassifier>? concurrencyFailureClassifiers = null,
    HandlerMetadata? handler = null,
    ILoggerFactory? loggerFactory = null,
    TransactionDeclaration declaration = default,
    TransactionOptions? transactionOptions = null,
    AfterCommitWork? afterCommit = null
) : IHandler<TRequest, TResponse>
    where TResponse : IResultFailureFactory<TResponse> {
    private readonly TransactionOptions _transactionOptions = transactionOptions ?? TransactionOptions.Default;

    private readonly int _runs = UnitOfWorkRuns.Runs(declaration, transactionOptions ?? TransactionOptions.Default);

    // The container resolves IEnumerable<T> as an array, so the common case copies nothing.
    private readonly IUnitOfWorkFailureTranslator[] _failureTranslators =
        failureTranslators as IUnitOfWorkFailureTranslator[] ?? [.. failureTranslators ?? []];

    private readonly IConcurrencyFailureClassifier[] _classifiers =
        concurrencyFailureClassifiers as IConcurrencyFailureClassifier[] ?? [.. concurrencyFailureClassifiers ?? []];

    // A short lock wait so a concurrent in-flight duplicate fast-fails to a 409 instead of blocking for the
    // whole handler; tolerant of momentary contention. Used in Conflict mode.
    private static readonly TimeSpan ConflictLockTimeout = TimeSpan.FromMilliseconds(250);

    // WaitThenReplay deliberately blocks on the in-flight winner's row to replay its result, but the wait is
    // still bounded so a stuck winner can never pin the duplicate's database connection forever. On timeout the
    // duplicate degrades to the same "in progress" 409 the fast path returns, rather than hanging. The ceiling
    // is shared with the in-memory store so both tiers bound the wait identically.
    private static readonly TimeSpan WaitLockTimeout = Idempotency.IdempotencyTimeouts.WaitThenReplayCeiling;

    private const string SavepointName = "elarion_idempotency";

    // The operation identity that discriminates the stored key so two different [Idempotent] handlers sharing a
    // client key never collide. The request type is unique per handler and stable across runs.
    private static readonly string Operation = IdempotencyStoredContracts.NameOf(typeof(TRequest));

    /// <inheritdoc />
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        var key = ResolveKey(request);
        if (string.IsNullOrEmpty(key))
            return policy.KeyRequired
                ? TResponse.Failure(AppError.Validation("An idempotency key is required for this operation.",
                    ErrorCodes.IdempotencyKeyRequired))
                : await inner.HandleAsync(request, ct).ConfigureAwait(false);

        if (policy.Scope == IdempotencyScope.CurrentUser && currentUser is not { IsAuthenticated: true })
            return TResponse.Failure(
                AppError.Unauthorized("A user-scoped idempotency key requires an authenticated caller."));

        var owner = policy.Scope switch {
            IdempotencyScope.CurrentUser => Hash(currentUser!.UserId),
            // The inbox (ADR-0022): the generated policy bakes in the consuming handler's identity so each
            // fan-out consumer of one event claims its own row. A null Owner here is a policy bug, and running
            // without it would collapse all consumers of an event onto one claim — fail loud instead.
            IdempotencyScope.Consumer => policy.Owner ?? throw new InvalidOperationException(
                $"IdempotencyScope.Consumer requires the policy for '{typeof(TRequest).Name}' to supply Owner."),
            _ => string.Empty
        };
        // A shared operation (ADR-0126) puts several handlers in one key space; otherwise the request type is the space.
        var storeKey = new IdempotencyStoreKey(policy.Operation ?? Operation, policy.Scope, owner, key);
        var fingerprint = policy.Fingerprint ? ComputeFingerprint(request) : string.Empty;

        var options = new UnitOfWorkOptions {
            // Both paths bound the wait on a concurrent in-flight duplicate's row: Conflict fast-fails to a 409,
            // WaitThenReplay blocks (to replay) but only up to a longer ceiling so a stuck winner cannot pin the
            // connection indefinitely. On timeout the store surfaces the "in progress" 409 either way.
            LockTimeout = policy.ConflictBehavior == IdempotencyConflictBehavior.Conflict
                ? ConflictLockTimeout
                : WaitLockTimeout,
            IsolationLevel = declaration.IsolationLevel
        };

        for (var run = 1;; run++) {
            var afterCommitMark = afterCommit?.Mark() ?? 0;
            var (completed, response, abandonClaim, aborted) =
                await RunAsync(request, storeKey, fingerprint, options, run, ct).ConfigureAwait(false);
            if (completed)
                return response!;

            if (abandonClaim) {
                // The commit failed after the claim: on a transactional store the claim went with the rollback; on any
                // other it is given up, so the next run can claim the key again.
                RecordOutcome("abandoned");
                await store.AbandonAsync(storeKey, CancellationToken.None).ConfigureAwait(false);
            }

            await UnitOfWorkRuns.PrepareAsync(
                    unitOfWork, Handler, aborted, run, afterCommit, afterCommitMark, _transactionOptions, ct)
                .ConfigureAwait(false);
        }
    }

    // One run of the unit of work. Completed with the response, or not completed when the database aborted the
    // transaction and the run may be repeated, saying whether a claim is still to be given up.
    private async ValueTask<(bool Completed, TResponse? Response, bool AbandonClaim, ConcurrencyFailureKind Aborted)>
        RunAsync(TRequest request, IdempotencyStoreKey storeKey, string fingerprint, UnitOfWorkOptions options, int run,
            CancellationToken ct) {
        UnitOfWorkFailureAnswer<TResponse> answer;
        ConcurrencyFailureKind aborted;
        // Where the run got to when an exception ended it: a claim to give up, or one the handler path gave up.
        var claimed = false;
        var abandoned = false;
        var ownsTransaction = false;
        try {
            // The begin is inside: SQLite reports a busy database when EF Core begins its write transaction.
            await using var scope = await unitOfWork.BeginAsync(options, ct).ConfigureAwait(false);
            ownsTransaction = scope.OwnsTransaction;
            var begin = await store.TryBeginAsync(storeKey, fingerprint, policy.ConflictBehavior, ct)
                .ConfigureAwait(false);
            switch (begin.Status) {
                case IdempotencyBeginStatus.Replay:
                    await scope.RollbackAsync(ct).ConfigureAwait(false);
                    return Done(Replay(begin.Payload!));
                case IdempotencyBeginStatus.InProgress:
                    RecordOutcome("conflict");
                    await scope.RollbackAsync(ct).ConfigureAwait(false);
                    return Done(TResponse.Failure(
                        AppError.Conflict("A request with this idempotency key is already being processed.",
                            ErrorCodes.IdempotencyInProgress)));
                case IdempotencyBeginStatus.FingerprintMismatch:
                    RecordOutcome("fingerprint_mismatch");
                    await scope.RollbackAsync(ct).ConfigureAwait(false);
                    return Done(TResponse.Failure(
                        AppError.BusinessRule("This idempotency key was already used with a different request.",
                            ErrorCodes.IdempotencyKeyReused)));
            }

            // Began — run the handler inside the claimed transaction.
            claimed = true;
            var storeFailures = policy.StoreFailures == IdempotencyFailureStorage.Definitive;
            if (storeFailures) await scope.CreateSavepointAsync(SavepointName, ct).ConfigureAwait(false);

            TResponse response;
            try {
                response = await inner.HandleAsync(request, ct).ConfigureAwait(false);
            }
            catch {
                abandoned = true;
                RecordOutcome("abandoned");
                await store.AbandonAsync(storeKey, ct).ConfigureAwait(false);
                await scope.RollbackAsync(ct).ConfigureAwait(false);
                throw;
            }

            if (ResultInspection.IsSuccess(response)) {
                RecordOutcome("completed");
                // The handler succeeded: finalize the key and commit uncancellably. A cancellation arriving now
                // must not roll back completed work and leave the key claimable again — that would re-run a done
                // command.
                await store.CompleteAsync(storeKey, policy.Serialize(response, jsonOptions), false,
                        policy.Retention, CancellationToken.None)
                    .ConfigureAwait(false);
                await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return Done(response);
            }

            if (storeFailures && IsDefinitiveFailure(response)) {
                // Discard the handler's business writes but keep the key row (claimed before the savepoint),
                // then record the definitive failure so a retry replays it — all in the one transaction. The
                // outcome is decided, so finalize uncancellably (see the success path above).
                RecordOutcome("completed");
                await scope.RollbackToSavepointAsync(SavepointName, CancellationToken.None).ConfigureAwait(false);
                await store.CompleteAsync(storeKey, policy.Serialize(response, jsonOptions), true,
                        policy.Retention, CancellationToken.None)
                    .ConfigureAwait(false);
                await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return Done(response);
            }

            // Transient / non-stored failure — discard the key so the same key stays retryable.
            abandoned = true;
            RecordOutcome("abandoned");
            await store.AbandonAsync(storeKey, ct).ConfigureAwait(false);
            await scope.RollbackAsync(ct).ConfigureAwait(false);
            return Done(response);
        }
        // A concurrency failure can end the run at the begin, the claim, in the handler, while completing the key or at
        // the commit. The filter does no I/O: on the handler path the rollback already ran, and on the others the failed
        // transaction may still hold its locks until the scope is disposed, which happens before the catch body runs.
        catch (Exception ex) when (UnitOfWorkRuns.RunAgain(
                                       ex, ownsTransaction, run, _runs, _classifiers, ct, out aborted)) {
            return (false, default, claimed && !abandoned, aborted);
        }
        catch (Exception ex) when (UnitOfWorkFailureAnswers.TryAnswer(
                                       ex, Handler, _failureTranslators, _classifiers, ownsTransaction, out answer)) {
            if (claimed && !abandoned) {
                // The answer is never the key's outcome: give the claim up (on a transactional store it already went with
                // the rollback), so the same key runs the command again.
                RecordOutcome("abandoned");
                await store.AbandonAsync(storeKey, CancellationToken.None).ConfigureAwait(false);
            }
        }

        UnitOfWorkFailureAnswers.Report(answer, loggerFactory);
        return Done(answer.Failure);

        static (bool, TResponse?, bool, ConcurrencyFailureKind) Done(TResponse response) {
            return (true, response, false, default);
        }
    }

    // The generated pipeline passes the metadata; a hand-composed decorator falls back to the inner handler's type.
    private HandlerMetadata Handler => handler ?? new HandlerMetadata(inner.GetType(), typeof(TRequest), typeof(TResponse));

    // An answer a node of another build stored may not fit the type of this one. The command ran, so it does not run again.
    private TResponse Replay(string payload) {
        try {
            var response = policy.Deserialize(payload, jsonOptions);
            RecordOutcome("replayed");
            return response;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) {
            RecordOutcome("answer_unreadable");
            Activity.Current?.AddException(ex);
            return TResponse.Failure(AppError.Conflict(
                "The request with this idempotency key was carried out, but the answer stored for it cannot be read. Read what it changed instead of "
                + "sending it again.", ErrorCodes.IdempotencyAnswerUnreadable));
        }
    }

    /// <summary>
    /// Surfaces the key resolution on the handler span and the idempotency counter — replays and conflicts are
    /// otherwise invisible, since the transport sees an ordinary success/409.
    /// </summary>
    private static void RecordOutcome(string outcome) {
        Activity.Current?.SetTag("elarion.idempotency.outcome", outcome);
        HandlerTelemetry.RecordIdempotency(typeof(TRequest).Name, outcome);
    }

    private string? ResolveKey(TRequest request) {
        if (keyAccessor.TryGetKey(out var captured)) return captured;

        return request is IIdempotentRequest { IdempotencyKey: { Length: > 0 } inBand } ? inBand : null;
    }

    private string ComputeFingerprint(TRequest request) {
        var json = JsonSerializer.Serialize(request, jsonOptions.GetTypeInfo(typeof(TRequest)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    private static bool IsDefinitiveFailure(TResponse response) {
        return ResultInspection.TryGetError(response, out var error)
               && error.Kind is ErrorKind.Validation or ErrorKind.BusinessRule or ErrorKind.NotFound or ErrorKind.Forbidden;
    }

    private static string Hash(string value) {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
