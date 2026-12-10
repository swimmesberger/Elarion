using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Xunit;
using Elarion.Pipeline;

namespace Elarion.Tests.Pipeline;

public sealed class TransactionDecoratorTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SuccessfulResult_Commits() {
        var uow = new RecordingUnitOfWork();
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new StubHandler(Result<string>.Success("ok")), uow, [], []);

        var result = await decorator.HandleAsync(new TestCommand(), Ct);

        result.IsSuccess.Should().BeTrue();
        uow.Scope!.Commits.Should().Be(1);
        uow.Scope.Rollbacks.Should().Be(0);
    }

    [Fact]
    public async Task FailedResult_RollsBack() {
        var uow = new RecordingUnitOfWork();
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new StubHandler(Result<string>.Failure(AppError.BusinessRule("no"))), uow, [], []);

        await decorator.HandleAsync(new TestCommand(), Ct);

        uow.Scope!.Commits.Should().Be(0);
        uow.Scope.Rollbacks.Should().Be(1);
    }

    [Fact]
    public async Task SuccessfulHandler_ThenCancellation_StillCommits_NotRollBack() {
        var uow = new RecordingUnitOfWork();
        using var cts = new CancellationTokenSource();
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new CancelAfterSuccessHandler(cts, Result<string>.Success("ok")), uow, [], []);

        // A cancellation arriving after the handler succeeds must not roll back a completed command — the commit
        // runs uncancellably (M8). The recording scope throws if a cancelled token reaches commit.
        var result = await decorator.HandleAsync(new TestCommand(), cts.Token);

        result.IsSuccess.Should().BeTrue();
        uow.Scope!.Commits.Should().Be(1);
        uow.Scope.Rollbacks.Should().Be(0);
    }

    [Fact]
    public async Task CommitFailure_TheFirstTranslatorThatAnswers_BecomesTheFailedResult() {
        var uow = new RecordingUnitOfWork { CommitFailure = new InvalidOperationException("23P01") };
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new StubHandler(Result<string>.Success("ok")), uow,
            [new Translator(_ => null), new Translator(_ => AppError.Conflict("overlap", "periods.overlap")),
                new Translator(_ => AppError.Internal("never asked"))], []);

        var result = await decorator.HandleAsync(new TestCommand(), Ct);

        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("periods.overlap");
        uow.Scope!.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task HandlerException_IsTranslatedToo_AndTheScopeIsNotCommitted() {
        var uow = new RecordingUnitOfWork();
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new ThrowingHandler(new InvalidOperationException("unique")), uow,
            [new Translator(_ => AppError.Conflict("taken"))], []);

        var result = await decorator.HandleAsync(new TestCommand(), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        uow.Scope!.Commits.Should().Be(0);
        uow.Scope.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task CommitFailure_NoTranslatorAnswers_Propagates() {
        var uow = new RecordingUnitOfWork { CommitFailure = new InvalidOperationException("boom") };
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new StubHandler(Result<string>.Success("ok")), uow, [new Translator(_ => null)], []);

        var act = async () => await decorator.HandleAsync(new TestCommand(), Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
    }

    [Fact]
    public async Task Failure_ForAResponseThatIsNotAResult_Propagates() {
        var uow = new RecordingUnitOfWork();
        var decorator = new TransactionDecorator<PlainCommand, string>(
            new PlainHandler(), uow, [new Translator(_ => AppError.Conflict("taken"))], []);

        var act = async () => await decorator.HandleAsync(new PlainCommand(), Ct);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Cancellation_IsNeverTranslated() {
        var uow = new RecordingUnitOfWork();
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new ThrowingHandler(new OperationCanceledException()), uow,
            [new Translator(_ => AppError.Conflict("taken"))], []);

        var act = async () => await decorator.HandleAsync(new TestCommand(), Ct);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(typeof(MarkedThrowingHandler), true)]
    [InlineData(typeof(ThrowingHandler), false)]
    public async Task ATranslatorScopedByAHandlerAttribute_AnswersOnlyForTheMarkedHandler(Type handlerType, bool translated) {
        var uow = new RecordingUnitOfWork();
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new ThrowingHandler(new InvalidOperationException("serialization failure")), uow,
            [new Translator(c => c.Handler.GetAttribute<SettlementCommandAttribute>() is not null
                ? AppError.Conflict("changed concurrently")
                : null)], [],
            new HandlerMetadata(handlerType, typeof(TestCommand), typeof(Result<string>)));

        var act = async () => await decorator.HandleAsync(new TestCommand(), Ct);

        if (translated)
            (await act()).Error.Kind.Should().Be(ErrorKind.Conflict);
        else
            await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task TheTranslatorGetsTheExceptionAndTheHandler() {
        var uow = new RecordingUnitOfWork { CommitFailure = new InvalidOperationException("boom") };
        var metadata = new HandlerMetadata(typeof(MarkedThrowingHandler), typeof(TestCommand), typeof(Result<string>));
        UnitOfWorkFailureContext? seen = null;
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new StubHandler(Result<string>.Success("ok")), uow,
            [new Translator(c => { seen = c; return AppError.Conflict("taken"); })], [], metadata);

        await decorator.HandleAsync(new TestCommand(), Ct);

        seen!.Exception.Message.Should().Be("boom");
        seen.Handler.Should().BeSameAs(metadata);
    }

    [Fact]
    public async Task WithoutHandlerMetadata_TheContextNamesTheInnerHandler() {
        var uow = new RecordingUnitOfWork();
        UnitOfWorkFailureContext? seen = null;
        var decorator = new TransactionDecorator<TestCommand, Result<string>>(
            new ThrowingHandler(new InvalidOperationException("unique")), uow,
            [new Translator(c => { seen = c; return null; })], []);

        await FluentActions.Awaiting(async () => await decorator.HandleAsync(new TestCommand(), Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        seen!.Handler.HandlerType.Should().Be<ThrowingHandler>();
        seen.Handler.RequestType.Should().Be<TestCommand>();
        seen.Handler.ResponseType.Should().Be<Result<string>>();
    }

    private sealed class Translator(Func<UnitOfWorkFailureContext, AppError?> translate) : IUnitOfWorkFailureTranslator {
        public AppError? Translate(UnitOfWorkFailureContext context) => translate(context);
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class SettlementCommandAttribute : Attribute;

    [SettlementCommand]
    private sealed class MarkedThrowingHandler : IHandler<TestCommand, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(TestCommand request, CancellationToken ct) =>
            throw new InvalidOperationException("never called");
    }

    private sealed record PlainCommand : ICommand;

    private sealed class PlainHandler : IHandler<PlainCommand, string> {
        public ValueTask<string> HandleAsync(PlainCommand request, CancellationToken ct) =>
            throw new InvalidOperationException("boom");
    }

    private sealed class ThrowingHandler(Exception exception) : IHandler<TestCommand, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(TestCommand request, CancellationToken ct) => throw exception;
    }

    private sealed record TestCommand : ICommand;

    private sealed class StubHandler(Result<string> response) : IHandler<TestCommand, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(TestCommand request, CancellationToken ct) {
            return ValueTask.FromResult(response);
        }
    }

    private sealed class CancelAfterSuccessHandler(CancellationTokenSource cts, Result<string> response)
        : IHandler<TestCommand, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(TestCommand request, CancellationToken ct) {
            cts.Cancel();
            return ValueTask.FromResult(response);
        }
    }

    private sealed class RecordingUnitOfWork : IUnitOfWork {
        public RecordingScope? Scope { get; private set; }

        public Exception? CommitFailure { get; init; }

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            Scope = new RecordingScope { CommitFailure = CommitFailure };
            return new ValueTask<IUnitOfWorkScope>(Scope);
        }

        public sealed class RecordingScope : IUnitOfWorkScope {
            public int Commits { get; private set; }
            public int Rollbacks { get; private set; }

            public bool Disposed { get; private set; }

            public Exception? CommitFailure { get; init; }

            public ValueTask CommitAsync(CancellationToken ct) {
                ct.ThrowIfCancellationRequested();
                if (CommitFailure is not null) throw CommitFailure;
                Commits++;
                return default;
            }

            public ValueTask RollbackAsync(CancellationToken ct) {
                ct.ThrowIfCancellationRequested();
                Rollbacks++;
                return default;
            }

            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
                return default;
            }

            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
                return default;
            }

            public ValueTask DisposeAsync() {
                Disposed = true;
                return default;
            }
        }
    }
}
