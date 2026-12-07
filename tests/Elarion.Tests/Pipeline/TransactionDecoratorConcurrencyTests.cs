using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Diagnostics;
using Elarion.Pipeline;
using Elarion.Tests.Services;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using static Elarion.Tests.Pipeline.ConcurrencyFailureClassifierTests;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// How <see cref="TransactionDecorator{TRequest,TResponse}"/> answers a concurrency failure (spec 0011, FR-007 to FR-021):
/// a conflict with the kind's code and a fixed message when no translator answers, counted and logged as a warning.
/// </summary>
public sealed class TransactionDecoratorConcurrencyTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(PostgresErrorCodes.SerializationFailure, ErrorCodes.ConcurrencyContended)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, ErrorCodes.ConcurrencyContended)]
    [InlineData(PostgresErrorCodes.LockNotAvailable, ErrorCodes.ConcurrencyLocked)]
    public async Task AConcurrencyFailureOfTheHandler_IsAConflictWithTheKindsCode(string sqlState, string code) {
        var uow = new FakeUnitOfWork();
        var handler = new ThrowingHandler(new InvalidOperationException("wrapped", Postgres(sqlState)));

        var result = await Decorate(handler, uow).HandleAsync(new Command(), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(code);
        uow.Scope!.Commits.Should().Be(0);
        uow.Scope.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task AStaleRow_IsAConflictTellingTheCallerToReload() {
        var result = await Decorate(new ThrowingHandler(new StaleRowException()), new FakeUnitOfWork(),
            classifiers: [new StaleRowClassifier()]).HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        result.Error.Message.Should().Be("The record was changed by someone else. Reload it and try again.");
    }

    [Fact]
    public async Task AConcurrencyFailureOfTheCommit_IsAnsweredTheSameWay() {
        var uow = new FakeUnitOfWork { CommitFailure = Postgres(PostgresErrorCodes.SerializationFailure) };

        var result = await Decorate(new SucceedingHandler(), uow).HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
    }

    [Fact]
    public async Task AConcurrencyFailureOfTheBegin_IsAnsweredTheSameWay() {
        var uow = new FakeUnitOfWork { BeginFailure = Postgres(PostgresErrorCodes.LockNotAvailable) };

        var result = await Decorate(new SucceedingHandler(), uow).HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyLocked);
    }

    [Fact]
    public async Task TheAnswersMessage_ContainsNoTextOfTheException() {
        var result = await Decorate(new ThrowingHandler(Postgres(PostgresErrorCodes.DeadlockDetected)), new FakeUnitOfWork())
            .HandleAsync(new Command(), Ct);

        result.Error.Message.Should().Be(
            "The request could not be completed because of concurrent activity. Try again.");
        result.Error.Message.Should().NotContain("table");
    }

    [Fact]
    public async Task WithoutRetries_TheCommandIsNotRunAgain() {
        var handler = new ThrowingHandler(Postgres(PostgresErrorCodes.SerializationFailure));

        await Decorate(handler, new FakeUnitOfWork()).HandleAsync(new Command(), Ct);

        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ATranslatorsAnswer_WinsOverTheDefault() {
        var result = await Decorate(new ThrowingHandler(Postgres(PostgresErrorCodes.DeadlockDetected)), new FakeUnitOfWork(),
                [new Translator(c => c.ConcurrencyFailure == ConcurrencyFailureKind.Deadlock
                    ? AppError.Conflict("Busy, try later.", "orders.busy")
                    : null)])
            .HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be("orders.busy");
    }

    [Fact]
    public async Task ATranslatorIsToldTheKind_WithoutReadingAProviderException() {
        UnitOfWorkFailureContext? seen = null;

        await Decorate(new ThrowingHandler(new InvalidOperationException("x", Postgres(PostgresErrorCodes.LockNotAvailable))),
                new FakeUnitOfWork(), [new Translator(c => { seen = c; return null; })])
            .HandleAsync(new Command(), Ct);

        seen!.ConcurrencyFailure.Should().Be(ConcurrencyFailureKind.LockNotAvailable);
    }

    [Fact]
    public async Task ATranslatorIsToldNoKind_ForAnExceptionThatIsNoConcurrencyFailure() {
        UnitOfWorkFailureContext? seen = null;

        await Decorate(new ThrowingHandler(Postgres(PostgresErrorCodes.UniqueViolation)), new FakeUnitOfWork(),
                [new Translator(c => { seen = c; return AppError.Conflict("taken"); })])
            .HandleAsync(new Command(), Ct);

        seen!.ConcurrencyFailure.Should().BeNull();
    }

    [Fact]
    public async Task ATranslatorThatReturnsNothing_LeavesTheDefaultAnswer() {
        var result = await Decorate(new ThrowingHandler(Postgres(PostgresErrorCodes.SerializationFailure)),
                new FakeUnitOfWork(), [new Translator(_ => null)])
            .HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
    }

    [Fact]
    public async Task AnExceptionThatIsNoConcurrencyFailure_StillPropagates() {
        var act = async () => await Decorate(new ThrowingHandler(Postgres(PostgresErrorCodes.UniqueViolation)),
            new FakeUnitOfWork()).HandleAsync(new Command(), Ct);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task AnApplicationsClassifierForAnotherDatabase_GivesTheDefaultAnswer() {
        var result = await Decorate(new ThrowingHandler(new OtherDatabaseDeadlock()), new FakeUnitOfWork(),
            classifiers: [new OtherDatabaseClassifier()]).HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
    }

    [Fact]
    public async Task AHandlerWhoseResponseIsNoResult_KeepsTheException() {
        var decorator = new TransactionDecorator<PlainCommand, string>(
            new PlainThrowingHandler(), new FakeUnitOfWork(), [], []);

        var act = async () => await decorator.HandleAsync(new PlainCommand(), Ct);

        await act.Should().ThrowAsync<PostgresException>();
    }

    [Fact]
    public async Task AnIntegrationEventConsumer_KeepsTheException_SoTheEventIsDeliveredAgain() {
        var decorator = new TransactionDecorator<SomethingHappened, Result<Unit>>(
            new ThrowingConsumer(), new FakeUnitOfWork(), [], []);

        var act = async () => await decorator.HandleAsync(new SomethingHappened(), Ct);

        await act.Should().ThrowAsync<PostgresException>();
    }

    [Fact]
    public async Task ACancellation_IsNeverAnswered() {
        var act = async () => await Decorate(new ThrowingHandler(new OperationCanceledException()), new FakeUnitOfWork())
            .HandleAsync(new Command(), Ct);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task EveryClassifiedFailure_IsCountedByKindAndHandler_WhoeverAnswersIt() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);

        await Decorate(new ThrowingHandler(Postgres(PostgresErrorCodes.DeadlockDetected)), new FakeUnitOfWork(),
            handler: Metadata<CountedHandler>()).HandleAsync(new Command(), Ct);
        await Decorate(new ThrowingHandler(Postgres(PostgresErrorCodes.LockNotAvailable)), new FakeUnitOfWork(),
            [new Translator(_ => AppError.Conflict("mine", "orders.mine"))], handler: Metadata<CountedHandler>())
            .HandleAsync(new Command(), Ct);

        var counted = meters.Measurements
            .Where(m => m.InstrumentName == "elarion.handler.concurrency_failures"
                        && m.HasTag("elarion.handler", nameof(CountedHandler)))
            .ToList();
        counted.Should().HaveCount(2);
        counted.Should().Contain(m => m.HasTag("elarion.concurrency.kind", "deadlock"));
        counted.Should().Contain(m => m.HasTag("elarion.concurrency.kind", "lock_not_available"));
    }

    [Fact]
    public async Task ADefaultAnswer_IsLoggedAsAWarningWithKindAndHandler_AndNotAsAnError() {
        var logs = new LogCollector();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var decorator = new TransactionDecorator<Command, Result<string>>(
            new ThrowingHandler(Postgres(PostgresErrorCodes.SerializationFailure)), new FakeUnitOfWork(), [], [],
            Metadata<CountedHandler>(), loggerFactory);

        await decorator.HandleAsync(new Command(), Ct);

        logs.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(nameof(CountedHandler))
            && entry.Message.Contains("serialization_failure"));
    }

    [Fact]
    public async Task ATranslatorsAnswer_IsNotLoggedAsAConcurrencyFailure() {
        var logs = new LogCollector();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var decorator = new TransactionDecorator<Command, Result<string>>(
            new ThrowingHandler(Postgres(PostgresErrorCodes.SerializationFailure)), new FakeUnitOfWork(),
            [new Translator(_ => AppError.Conflict("mine"))], [], null, loggerFactory);

        await decorator.HandleAsync(new Command(), Ct);

        logs.Entries.Should().BeEmpty();
    }

    private static TransactionDecorator<Command, Result<string>> Decorate(
        IHandler<Command, Result<string>> inner,
        FakeUnitOfWork unitOfWork,
        IUnitOfWorkFailureTranslator[]? translators = null,
        IConcurrencyFailureClassifier[]? classifiers = null,
        HandlerMetadata? handler = null) {
        // The answers of spec 0011 after the last run; the repeated runs of spec 0020 are TransactionRunTests'.
        return new TransactionDecorator<Command, Result<string>>(
            inner, unitOfWork, translators ?? [], classifiers ?? [], handler, declaration: new TransactionDeclaration(Retries: 0));
    }

    private static HandlerMetadata Metadata<THandler>() {
        return new HandlerMetadata(typeof(THandler), typeof(Command), typeof(Result<string>));
    }

    private sealed record Command : ICommand;

    private sealed record PlainCommand : ICommand;

    private sealed record SomethingHappened : IIntegrationEvent;

    private sealed class CountedHandler;

    private sealed class ThrowingHandler(Exception exception) : IHandler<Command, Result<string>> {
        public int Calls { get; private set; }

        public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
            Calls++;
            throw exception;
        }
    }

    private sealed class SucceedingHandler : IHandler<Command, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) =>
            ValueTask.FromResult(Result<string>.Success("ok"));
    }

    private sealed class PlainThrowingHandler : IHandler<PlainCommand, string> {
        public ValueTask<string> HandleAsync(PlainCommand request, CancellationToken ct) =>
            throw Postgres(PostgresErrorCodes.DeadlockDetected);
    }

    private sealed class ThrowingConsumer : IHandler<SomethingHappened> {
        public ValueTask<Result> HandleAsync(SomethingHappened request, CancellationToken ct) =>
            throw Postgres(PostgresErrorCodes.DeadlockDetected);
    }

    private sealed class Translator(Func<UnitOfWorkFailureContext, AppError?> translate) : IUnitOfWorkFailureTranslator {
        public AppError? Translate(UnitOfWorkFailureContext context) => translate(context);
    }

    private sealed class StaleRowException : Exception;

    private sealed class StaleRowClassifier : IConcurrencyFailureClassifier {
        public ConcurrencyFailureKind? Classify(Exception exception) =>
            exception is StaleRowException ? ConcurrencyFailureKind.StaleRow : null;
    }

    private sealed class OtherDatabaseDeadlock : Exception;

    private sealed class OtherDatabaseClassifier : IConcurrencyFailureClassifier {
        public ConcurrencyFailureKind? Classify(Exception exception) =>
            exception is OtherDatabaseDeadlock ? ConcurrencyFailureKind.Deadlock : null;
    }

    private sealed class LogCollector : ILoggerProvider {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(Entries);

        public void Dispose() {
        }

        private sealed class Logger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    internal sealed class FakeUnitOfWork : IUnitOfWork {
        public FakeScope? Scope { get; private set; }

        public Exception? BeginFailure { get; init; }

        public Exception? CommitFailure { get; init; }

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            if (BeginFailure is not null) throw BeginFailure;

            Scope = new FakeScope(CommitFailure);
            return new ValueTask<IUnitOfWorkScope>(Scope);
        }

        public sealed class FakeScope(Exception? commitFailure) : IUnitOfWorkScope {
            public bool OwnsTransaction => true;

            public int Commits { get; private set; }

            public int Rollbacks { get; private set; }

            public bool Disposed { get; private set; }

            public ValueTask CommitAsync(CancellationToken ct) {
                if (commitFailure is not null) throw commitFailure;

                Commits++;
                return default;
            }

            public ValueTask RollbackAsync(CancellationToken ct) {
                Rollbacks++;
                return default;
            }

            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) => default;

            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) => default;

            public ValueTask DisposeAsync() {
                Disposed = true;
                return default;
            }
        }
    }
}
