using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Idempotency;
using Elarion.Pipeline;
using Elarion.Tests.Pipeline;
using Npgsql;
using Xunit;
using static Elarion.Tests.Pipeline.ConcurrencyFailureClassifierTests;

namespace Elarion.Tests.Idempotency;

/// <summary>
/// An <c>[Idempotent]</c> command that loses to a concurrent one is answered as any other command is (spec 0011,
/// FR-009, FR-010, FR-014), and the answer is not stored as the key's outcome.
/// </summary>
public sealed class IdempotencyConcurrencyFailureTests {
    private static readonly JsonSerializerOptions Json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AConcurrencyFailureOfTheHandler_IsTheSameConflictACommandWithoutTheAttributeGets() {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.SerializationFailure));

        var result = await Decorate(handler, store, new InMemoryUnitOfWork()).HandleAsync(new Pay("k1"), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
    }

    [Fact]
    public async Task TheConflictIsNotTheKeysOutcome_SoTheSameKeyRunsTheCommandAgain() {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.DeadlockDetected));

        var first = await Decorate(handler, store, new InMemoryUnitOfWork()).HandleAsync(new Pay("k1"), Ct);
        var second = await Decorate(handler, store, new InMemoryUnitOfWork()).HandleAsync(new Pay("k1"), Ct);

        first.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
        second.Value.Should().Be("paid");
        handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task AConcurrencyFailureOfTheCommit_IsAnswered_AndGivesTheKeyUp() {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var failing = new TransactionDecoratorConcurrencyTests.FakeUnitOfWork {
            CommitFailure = Postgres(PostgresErrorCodes.SerializationFailure)
        };
        var handler = new ScriptedHandler();

        var first = await Decorate(handler, store, failing).HandleAsync(new Pay("k1"), Ct);
        var second = await Decorate(handler, store, new InMemoryUnitOfWork()).HandleAsync(new Pay("k1"), Ct);

        first.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
        second.Value.Should().Be("paid");
        handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task ATranslatorsAnswer_IsTheCallersAnswer_AsForAnyOtherCommand() {
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.UniqueViolation));

        var result = await Decorate(handler, new InMemoryIdempotencyStore(TimeProvider.System), new InMemoryUnitOfWork(),
                [new Translator(c => c.Exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
                    ? AppError.Conflict("Already paid.", "payments.duplicate")
                    : null)])
            .HandleAsync(new Pay("k1"), Ct);

        result.Error.Code.Should().Be("payments.duplicate");
    }

    [Fact]
    public async Task AnAbortedRun_RunsAgain_ClaimsTheKeyAgain_AndStoresTheCommittedOutcome() {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.DeadlockDetected));

        var first = await Decorate(handler, store, new InMemoryUnitOfWork(), retries: 2).HandleAsync(new Pay("k1"), Ct);
        var replayed = await Decorate(handler, store, new InMemoryUnitOfWork(), retries: 2).HandleAsync(new Pay("k1"), Ct);

        first.Value.Should().Be("paid");
        replayed.Value.Should().Be("paid");
        handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task AnAbortedCommit_GivesTheClaimUp_SoTheRepeatedRunClaimsTheKeyAgain() {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var handler = new ScriptedHandler();
        var unitOfWork = new CommitFailsOnce(Postgres(PostgresErrorCodes.SerializationFailure));

        var result = await Decorate(handler, store, unitOfWork, retries: 2).HandleAsync(new Pay("k1"), Ct);

        result.Value.Should().Be("paid");
        handler.Calls.Should().Be(2);
        unitOfWork.Commits.Should().Be(1);
    }

    [Fact]
    public async Task AnExceptionThatIsNoConcurrencyFailure_StillPropagates() {
        var handler = new ScriptedHandler(new InvalidOperationException("boom"));

        var act = async () => await Decorate(handler, new InMemoryIdempotencyStore(TimeProvider.System),
            new InMemoryUnitOfWork()).HandleAsync(new Pay("k1"), Ct);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task TheInbox_KeepsTheConsumersException_SoTheEventIsDeliveredAgain() {
        var decorator = new IdempotencyDecorator<Settled, Result<Unit>>(
            new ThrowingConsumer(), new InMemoryUnitOfWork(), new InMemoryIdempotencyStore(TimeProvider.System),
            new FixedKey("message-1"), new InboxPolicy(), null, Json);

        var act = async () => await decorator.HandleAsync(new Settled(), Ct);

        await act.Should().ThrowAsync<PostgresException>();
    }

    private static IdempotencyDecorator<Pay, Result<string>> Decorate(
        IHandler<Pay, Result<string>> inner, IIdempotencyStore store, IUnitOfWork unitOfWork,
        IUnitOfWorkFailureTranslator[]? translators = null, int retries = 0) {
        // Retries = 0: the answers of spec 0011 after the last run; the repeated runs of spec 0020 below.
        return new IdempotencyDecorator<Pay, Result<string>>(
            inner, unitOfWork, store, new FixedKey(null), new PayPolicy(), null, Json, translators ?? [], [],
            declaration: new TransactionDeclaration(Retries: retries),
            transactionOptions: new TransactionOptions { RetryDelay = TimeSpan.Zero });
    }

    private sealed record Pay(string IdempotencyKey) : ICommand, IIdempotentRequest;

    private sealed record Settled : IIntegrationEvent;

    // Throws the scripted exception once, then succeeds.
    private sealed class ScriptedHandler(Exception? firstFailure = null) : IHandler<Pay, Result<string>> {
        public int Calls { get; private set; }

        public ValueTask<Result<string>> HandleAsync(Pay request, CancellationToken ct) {
            Calls++;
            if (Calls == 1 && firstFailure is not null) throw firstFailure;

            return ValueTask.FromResult(Result<string>.Success("paid"));
        }
    }

    // A unit of work whose first commit fails with the given exception; every scope owns its transaction.
    private sealed class CommitFailsOnce(Exception failure) : IUnitOfWork {
        private bool _failed;

        public int Commits { get; private set; }

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) =>
            new(new Scope(this, failure));

        private sealed class Scope(CommitFailsOnce owner, Exception failure) : IUnitOfWorkScope {
            public bool OwnsTransaction => true;

            public ValueTask CommitAsync(CancellationToken ct) {
                if (!owner._failed) {
                    owner._failed = true;
                    throw failure;
                }

                owner.Commits++;
                return default;
            }

            public ValueTask RollbackAsync(CancellationToken ct) => default;

            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) => default;

            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) => default;

            public ValueTask DisposeAsync() => default;
        }
    }

    private sealed class ThrowingConsumer : IHandler<Settled> {
        public ValueTask<Result> HandleAsync(Settled request, CancellationToken ct) =>
            throw Postgres(PostgresErrorCodes.DeadlockDetected);
    }

    private sealed class Translator(Func<UnitOfWorkFailureContext, AppError?> translate) : IUnitOfWorkFailureTranslator {
        public AppError? Translate(UnitOfWorkFailureContext context) => translate(context);
    }

    private sealed class FixedKey(string? key) : IIdempotencyKeyAccessor {
        public bool TryGetKey([NotNullWhen(true)] out string? resolvedKey) {
            resolvedKey = key;
            return key is not null;
        }
    }

    private sealed class PayPolicy : IIdempotencyPayloadPolicy<Pay, Result<string>> {
        public IdempotencyScope Scope => IdempotencyScope.Global;
        public bool KeyRequired => true;
        public bool Fingerprint => false;
        public IdempotencyConflictBehavior ConflictBehavior => IdempotencyConflictBehavior.Conflict;
        public IdempotencyFailureStorage StoreFailures => IdempotencyFailureStorage.Definitive;
        public TimeSpan Retention => TimeSpan.FromHours(1);

        public string Serialize(Result<string> response, JsonSerializerOptions options) =>
            response.IsSuccess ? "ok:" + response.Value : "failed";

        public Result<string> Deserialize(string payload, JsonSerializerOptions options) =>
            payload.StartsWith("ok:", StringComparison.Ordinal)
                ? Result<string>.Success(payload[3..])
                : Result<string>.Failure(AppError.Internal("stored failure"));
    }

    private sealed class InboxPolicy : IIdempotencyPayloadPolicy<Settled, Result<Unit>> {
        public IdempotencyScope Scope => IdempotencyScope.Consumer;
        public bool KeyRequired => false;
        public bool Fingerprint => false;
        public IdempotencyConflictBehavior ConflictBehavior => IdempotencyConflictBehavior.WaitThenReplay;
        public IdempotencyFailureStorage StoreFailures => IdempotencyFailureStorage.None;
        public TimeSpan Retention => TimeSpan.FromHours(1);
        public string? Owner => "settlement-consumer";

        public string Serialize(Result<Unit> response, JsonSerializerOptions options) => "ok";

        public Result<Unit> Deserialize(string payload, JsonSerializerOptions options) => Result<Unit>.Success(Unit.Value);
    }
}
