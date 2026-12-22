using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using Elarion.Pipeline;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Elarion.Tests.Pipeline.ConcurrencyFailureClassifierTests;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// A transaction the database aborted runs again (spec 0020, ADR-0147): only a serialization failure or a deadlock, only
/// in the scope that owns the transaction, up to the declared or the host's number of runs, from a clean start.
/// </summary>
public sealed class TransactionRunTests {
    private static readonly TransactionOptions NoDelay = new() { RetryDelay = TimeSpan.Zero };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAbortedRun_RunsAgain_AndTheCallerGetsTheOutcomeOfTheRunThatCommits() {
        var unitOfWork = new RunUnitOfWork();
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.DeadlockDetected));

        var result = await Decorate(handler, unitOfWork).HandleAsync(new Command(), Ct);

        result.Value.Should().Be("done");
        handler.Calls.Should().Be(2);
        unitOfWork.Commits.Should().Be(1);
        unitOfWork.Resets.Should().Be(1);
    }

    [Fact]
    public async Task EveryRunAborted_RunsThreeTimes_ThenAnswersContended_AskingTheTranslatorOnce() {
        var handler = new ScriptedHandler(failures: int.MaxValue, failure: Postgres(PostgresErrorCodes.SerializationFailure));
        var translator = new CountingTranslator();

        var result = await Decorate(handler, new RunUnitOfWork(), translators: [translator]).HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
        handler.Calls.Should().Be(3);
        translator.Asked.Should().Be(1);
    }

    [Fact]
    public async Task ADeclarationWithoutRetries_RunsOnce() {
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.SerializationFailure));

        var result = await Decorate(handler, new RunUnitOfWork(), new TransactionDeclaration(Retries: 0))
            .HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task TheHostsRetries_SetTheNumberOfRuns_AndADeclarationWins() {
        var host = new TransactionOptions { Retries = 4, RetryDelay = TimeSpan.Zero };
        var always = new ScriptedHandler(failures: int.MaxValue, failure: Postgres(PostgresErrorCodes.DeadlockDetected));
        var declared = new ScriptedHandler(failures: int.MaxValue, failure: Postgres(PostgresErrorCodes.DeadlockDetected));

        await Decorate(always, new RunUnitOfWork(), options: host).HandleAsync(new Command(), Ct);
        await Decorate(declared, new RunUnitOfWork(), new TransactionDeclaration(Retries: 1), host)
            .HandleAsync(new Command(), Ct);

        always.Calls.Should().Be(5);
        declared.Calls.Should().Be(2);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.LockNotAvailable, ErrorCodes.ConcurrencyLocked)]
    [InlineData(PostgresErrorCodes.UniqueViolation, null)]
    public async Task ALockOrAnotherException_RunsOnce(string sqlState, string? code) {
        var handler = new ScriptedHandler(Postgres(sqlState));

        var act = async () => await Decorate(handler, new RunUnitOfWork()).HandleAsync(new Command(), Ct);

        if (code is null)
            await act.Should().ThrowAsync<PostgresException>();
        else
            (await act()).Error.Code.Should().Be(code);
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task AStaleRow_RunsOnce() {
        var handler = new ScriptedHandler(new StaleRow());

        var result = await Decorate(handler, new RunUnitOfWork(), classifiers: [new StaleRowClassifier()])
            .HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ARepeatedRun_DiscardsTheAfterCommitWorkOfTheFailedRun() {
        var work = new AfterCommitWork();
        var ran = new List<int>();
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.DeadlockDetected)) {
            BeforeOutcome = call => work.Enqueue(_ => {
                ran.Add(call);
                return ValueTask.CompletedTask;
            })
        };
        var pipeline = new AfterCommitDecorator<Command, Result<string>>(
            Decorate(handler, new RunUnitOfWork(), afterCommit: work), work,
            new HandlerMetadata(typeof(ScriptedHandler), typeof(Command), typeof(Result<string>)));

        var result = await pipeline.HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
        ran.Should().Equal(2);
    }

    [Fact]
    public async Task AJoinedScope_LetsTheAbortedTransactionThrough_AndTheOwnerRunsTheWholeOfItAgain() {
        var unitOfWork = new RunUnitOfWork();
        var inner = new ScriptedHandler(Postgres(PostgresErrorCodes.DeadlockDetected));
        var innerPipeline = Decorate(inner, unitOfWork);
        var outer = new ScriptedHandler { Inner = innerPipeline };

        var result = await Decorate(outer, unitOfWork).HandleAsync(new Command(), Ct);

        result.Value.Should().Be("done");
        outer.Calls.Should().Be(2);
        inner.Calls.Should().Be(2);
        unitOfWork.Resets.Should().Be(1);
    }

    [Fact]
    public async Task AScopeThatDoesNotSayItOwnsTheTransaction_IsNeverRunAgain_AndLetsTheFailureThrough() {
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.DeadlockDetected));

        var act = async () =>
            await Decorate(handler, new RunUnitOfWork { Owns = false }).HandleAsync(new Command(), Ct);

        await act.Should().ThrowAsync<PostgresException>();
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ACancelledCaller_IsNotRunAgain() {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var handler = new ScriptedHandler(Postgres(PostgresErrorCodes.SerializationFailure)) {
            BeforeOutcome = _ => cancellation.Cancel()
        };

        var result = await Decorate(handler, new RunUnitOfWork()).HandleAsync(new Command(), cancellation.Token);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task EveryRepeatedRun_IsCountedByHandlerAndKind() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        var handler = new ScriptedHandler(failures: 2, failure: Postgres(PostgresErrorCodes.SerializationFailure));

        await Decorate(handler, new RunUnitOfWork(),
                handler: new HandlerMetadata(typeof(CountedRuns), typeof(Command), typeof(Result<string>)))
            .HandleAsync(new Command(), Ct);

        meters.Measurements
            .Where(m => m.InstrumentName == "elarion.handler.transaction_retries"
                        && m.HasTag("elarion.handler", nameof(CountedRuns)))
            .Should().HaveCount(2)
            .And.AllSatisfy(m => m.HasTag("elarion.concurrency.kind", "serialization_failure").Should().BeTrue());
    }

    [Fact]
    public void ConfigureElarionTransactions_RefusesANegativeNumberOfRetries() {
        var act = () => new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .ConfigureElarionTransactions(o => o.Retries = -1);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static TransactionDecorator<Command, Result<string>> Decorate(
        IHandler<Command, Result<string>> inner,
        IUnitOfWork unitOfWork,
        TransactionDeclaration declaration = default,
        TransactionOptions? options = null,
        IUnitOfWorkFailureTranslator[]? translators = null,
        IConcurrencyFailureClassifier[]? classifiers = null,
        HandlerMetadata? handler = null,
        AfterCommitWork? afterCommit = null) {
        return new TransactionDecorator<Command, Result<string>>(
            inner, unitOfWork, translators ?? [], classifiers ?? [], handler, null, declaration, options ?? NoDelay,
            afterCommit);
    }

    private sealed record Command : ICommand;

    private sealed class CountedRuns;

    private sealed class StaleRow : Exception;

    private sealed class StaleRowClassifier : IConcurrencyFailureClassifier {
        public ConcurrencyFailureKind? Classify(Exception exception) =>
            exception is StaleRow ? ConcurrencyFailureKind.StaleRow : null;
    }

    private sealed class CountingTranslator : IUnitOfWorkFailureTranslator {
        public int Asked { get; private set; }

        public AppError? Translate(UnitOfWorkFailureContext context) {
            Asked++;
            return null;
        }
    }

    // Fails its first `failures` calls with `failure` after running its side effects, then succeeds. With an inner
    // pipeline, it calls that instead (a command dispatching another on the same scope).
    private sealed class ScriptedHandler(Exception? failure = null, int failures = 1) : IHandler<Command, Result<string>> {
        public int Calls { get; private set; }

        public Action<int>? BeforeOutcome { get; init; }

        public IHandler<Command, Result<string>>? Inner { get; init; }

        public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
            Calls++;
            BeforeOutcome?.Invoke(Calls);
            if (Inner is not null)
                return await Inner.HandleAsync(request, ct);

            if (failure is not null && Calls <= failures) throw failure;

            return Result<string>.Success("done");
        }
    }

    // A unit of work whose first open scope owns the transaction and whose scopes begun while it is open join it.
    private sealed class RunUnitOfWork : IUnitOfWork {
        private int _open;

        public bool Owns { get; init; } = true;

        public int Commits { get; private set; }

        public int Resets { get; private set; }

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            return new ValueTask<IUnitOfWorkScope>(new Scope(this, Owns && _open++ == 0));
        }

        public ValueTask ResetAsync(CancellationToken ct) {
            Resets++;
            return ValueTask.CompletedTask;
        }

        private sealed class Scope(RunUnitOfWork owner, bool ownsTransaction) : IUnitOfWorkScope {
            private bool _disposed;

            public bool OwnsTransaction => ownsTransaction;

            public ValueTask CommitAsync(CancellationToken ct) {
                if (ownsTransaction) owner.Commits++;
                return default;
            }

            public ValueTask RollbackAsync(CancellationToken ct) => default;

            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) => default;

            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) => default;

            public ValueTask DisposeAsync() {
                if (!_disposed && owner.Owns) owner._open--;
                _disposed = true;
                return default;
            }
        }
    }
}
