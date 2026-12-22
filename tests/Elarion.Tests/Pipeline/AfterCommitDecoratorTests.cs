using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Identity;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// The semantics of after-commit work (ADR-0123): it runs once the outermost handler of the scope succeeded, after
/// every unit of work inside it committed, and never on a failure, a preview, or an idempotent replay.
/// </summary>
public sealed class AfterCommitDecoratorTests {
    private static readonly HandlerMetadata Metadata =
        new(typeof(AfterCommitDecoratorTests), typeof(Command), typeof(Result<string>));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Command_RunsTheWorkAfterTheCommit_InEnqueueOrder() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var unitOfWork = new LoggingUnitOfWork(log);
        var handler = Pipeline(work, unitOfWork, new EnqueueingHandler(work, log, "first", "second"));

        var result = await handler.HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
        log.Should().Equal("handler", "commit", "work:first", "work:second");
    }

    [Fact]
    public async Task FailedResult_RollsBack_AndRunsNothing() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var handler = Pipeline(work, new LoggingUnitOfWork(log),
            new EnqueueingHandler(work, log, "first") { Answer = Result<string>.Failure(AppError.BusinessRule("no")) });

        var result = await handler.HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeFalse();
        log.Should().Equal("handler", "rollback");
    }

    [Fact]
    public async Task HandlerThatThrows_RunsNothing() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var handler = Pipeline(work, new LoggingUnitOfWork(log),
            new EnqueueingHandler(work, log, "first") { Throw = true });

        var act = async () => await handler.HandleAsync(new Command(), Ct);

        await act.Should().ThrowAsync<InvalidOperationException>();
        log.Should().Equal("handler", "dispose");
    }

    [Fact]
    public async Task CommitThatFails_RunsNothing() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var handler = Pipeline(work, new LoggingUnitOfWork(log) { FailCommit = true },
            new EnqueueingHandler(work, log, "first"));

        var act = async () => await handler.HandleAsync(new Command(), Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("commit failed");
        log.Should().NotContain(entry => entry.StartsWith("work:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutATransaction_RunsTheWorkAfterTheHandlerSucceeded() {
        // A query, or a [NoTransaction] command: nothing commits, the work runs once the handler succeeded.
        var log = new List<string>();
        var work = new AfterCommitWork();
        var handler = Wrap(work, new EnqueueingHandler(work, log, "first"));

        var result = await handler.HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
        log.Should().Equal("handler", "work:first");
    }

    [Fact]
    public async Task ResponseThatIsNotAResult_RunsNothing() {
        // The transaction decorator rolls such a response back, so it is no success here either.
        var log = new List<string>();
        var work = new AfterCommitWork();
        var handler = new AfterCommitDecorator<Command, string>(new PlainHandler(work, log), work, Metadata);

        await handler.HandleAsync(new Command(), Ct);

        log.Should().Equal("handler");
    }

    [Fact]
    public async Task TheWorkGetsTheStoppingToken_NotTheRequestsToken() {
        using var request = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var work = new AfterCommitWork();
        CancellationToken seen = default;
        var handler = Wrap(work, new DelegateHandler(work, (w, _) => {
            w.Enqueue(token => {
                seen = token;
                return ValueTask.CompletedTask;
            });
            // The caller hangs up after the handler succeeded; the follow-up must still run.
            request.Cancel();
            return Result<string>.Success("ok");
        }), lifetime: new Lifetime(stopping.Token));

        var result = await handler.HandleAsync(new Command(), request.Token);

        result.IsSuccess.Should().BeTrue();
        seen.Should().Be(stopping.Token);
        seen.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task WorkThatThrows_IsLogged_TheAnswerIsUnchanged_AndTheNextItemRuns() {
        var log = new List<string>();
        var logger = new CapturingLoggerFactory();
        var work = new AfterCommitWork();
        var handler = Wrap(work, new DelegateHandler(work, (w, _) => {
            w.Enqueue(_ => throw new InvalidOperationException("render failed"));
            w.Enqueue(_ => {
                log.Add("second");
                return ValueTask.CompletedTask;
            });
            return Result<string>.Success("ok");
        }), logger);

        var result = await handler.HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be("ok");
        log.Should().Equal("second");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error
                                                       && entry.Exception!.Message == "render failed");
    }

    [Fact]
    public async Task StoppingHost_SkipsTheRemainingWork_AndLogsItOnce() {
        using var stopping = new CancellationTokenSource();
        var logger = new CapturingLoggerFactory();
        var ran = new List<string>();
        var work = new AfterCommitWork();
        var handler = Wrap(work, new DelegateHandler(work, (w, _) => {
            w.Enqueue(_ => {
                ran.Add("first");
                stopping.Cancel();
                return ValueTask.CompletedTask;
            });
            w.Enqueue(_ => {
                ran.Add("second");
                return ValueTask.CompletedTask;
            });
            return Result<string>.Success("ok");
        }), logger, new Lifetime(stopping.Token));

        await handler.HandleAsync(new Command(), Ct);

        ran.Should().Equal("first");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task NestedHandler_ItsWorkRunsOnlyAfterTheOutermostCommit() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var unitOfWork = new LoggingUnitOfWork(log);
        var inner = Pipeline(work, unitOfWork, new EnqueueingHandler(work, log, "inner") { Name = "inner-handler" });
        var outer = Pipeline(work, unitOfWork, new DelegateHandler(work, async (w, ct) => {
            log.Add("outer-handler");
            w.Enqueue(_ => {
                log.Add("work:outer");
                return ValueTask.CompletedTask;
            });
            return await inner.HandleAsync(new Command(), ct);
        }));

        await outer.HandleAsync(new Command(), Ct);

        // The inner commit is a savepoint release: only the outer commit makes the work durable.
        log.Should().Equal("outer-handler", "inner-handler", "commit", "commit", "work:outer", "work:inner");
        unitOfWork.Depths.Should().Equal(1, 2);
    }

    [Fact]
    public async Task NestedHandlerThatFails_DiscardsOnlyItsOwnWork() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var unitOfWork = new LoggingUnitOfWork(log);
        var inner = Pipeline(work, unitOfWork, new EnqueueingHandler(work, log, "inner") {
            Name = "inner-handler", Answer = Result<string>.Failure(AppError.BusinessRule("no"))
        });
        var outer = Pipeline(work, unitOfWork, new DelegateHandler(work, async (w, ct) => {
            w.Enqueue(_ => {
                log.Add("work:outer");
                return ValueTask.CompletedTask;
            });
            await inner.HandleAsync(new Command(), ct);   // the outer handler tolerates the failure
            return Result<string>.Success("ok");
        }));

        await outer.HandleAsync(new Command(), Ct);

        log.Should().Equal("inner-handler", "rollback", "commit", "work:outer");
    }

    [Fact]
    public async Task IdempotentReplay_RunsNothing() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var store = new ReplayingStore();
        var handler = Wrap(work, new IdempotencyDecorator<Command, Result<string>>(
            new EnqueueingHandler(work, log, "render"), new LoggingUnitOfWork(log), store, new FixedKey(),
            new StringPolicy(), currentUser: null, JsonSerializerOptions.Default));

        var first = await handler.HandleAsync(new Command(), Ct);
        log.Clear();
        var replay = await handler.HandleAsync(new Command(), Ct);

        first.Value.Should().Be("ok");
        replay.Value.Should().Be("ok");
        log.Should().Equal("rollback");   // the replay rolls its claim scope back and runs no handler, no work
    }

    [Fact]
    public async Task Preview_RunsNothing_ButTheCommitOfThePreviewedOutcomeDoes() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var unitOfWork = new LoggingUnitOfWork(log) { SupportsRollback = true };
        var handler = new AfterCommitDecorator<PreviewImportCommand, Result<PreviewImportOutcome>>(
            new PreviewDecorator<PreviewImportCommand, Result<PreviewImportOutcome>, PreviewImportOutcome>(
                new PreviewEnqueueingHandler(work, log), unitOfWork, PreviewTestJson.Create(), afterCommit: work),
            work,
            new HandlerMetadata(typeof(PreviewEnqueueingHandler), typeof(PreviewImportCommand),
                typeof(Result<PreviewImportOutcome>)));

        var preview = await handler.HandleAsync(new PreviewImportCommand("s1", Preview: true), Ct);
        log.Should().NotContain("work:preview");

        log.Clear();
        await handler.HandleAsync(
            new PreviewImportCommand("s1", PreviewFingerprint: preview.Value.PreviewFingerprint), Ct);
        log.Should().EndWith("work:preview");
    }

    [Fact]
    public void EnqueueOutsideAHandler_Throws() {
        var act = () => new AfterCommitWork().Enqueue(_ => ValueTask.CompletedTask);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task EnqueueFromInsideAfterCommitWork_IsLoggedAsAFailure() {
        // The queue is closed when the work runs; only a handler the work dispatches gets a queue of its own.
        var logger = new CapturingLoggerFactory();
        var work = new AfterCommitWork();
        var handler = Wrap(work, new DelegateHandler(work, (w, _) => {
            w.Enqueue(_ => {
                w.Enqueue(_ => ValueTask.CompletedTask);
                return ValueTask.CompletedTask;
            });
            return Result<string>.Success("ok");
        }), logger);

        await handler.HandleAsync(new Command(), Ct);

        logger.Entries.Should().ContainSingle(entry => entry.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task HandlerDispatchedFromTheWork_RunsItsOwnAfterCommitWork() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var followUp = Wrap(work, new EnqueueingHandler(work, log, "follow-up") { Name = "follow-up-handler" });
        var handler = Wrap(work, new DelegateHandler(work, (w, _) => {
            w.Enqueue(async ct => await followUp.HandleAsync(new Command(), ct));
            return Result<string>.Success("ok");
        }));

        await handler.HandleAsync(new Command(), Ct);

        log.Should().Equal("follow-up-handler", "work:follow-up");
    }

    [Fact]
    public async Task Spec0088_FR024_AHandlerSendsASecondHandlerThatFails_ItsWorkDoesNotRun_AndTheRestRunsAfterTheCommit() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var unitOfWork = new LoggingUnitOfWork(log);
        var failing = Pipeline(work, unitOfWork, new EnqueueingHandler(work, log, "failing") {
            Name = "failing-handler", Throw = true
        });
        var outer = Pipeline(work, unitOfWork, new DelegateHandler(work, async (w, ct) => {
            w.Enqueue(_ => {
                log.Add("work:outer");
                return ValueTask.CompletedTask;
            });
            try {
                await failing.HandleAsync(new Command(), ct);
            }
            catch (InvalidOperationException) {
                log.Add("outer-handler goes on");
            }

            w.Enqueue(_ => {
                log.Add("work:outer-after");
                return ValueTask.CompletedTask;
            });
            return Result<string>.Success("ok");
        }));

        var result = await outer.HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
        log.Should().Equal("failing-handler", "dispose", "outer-handler goes on", "commit", "work:outer",
            "work:outer-after");
    }

    [Fact]
    public async Task Spec0088_FR024_WorkEnqueuedByATaskTheHandlerWaitsFor_JoinsTheHandlersQueue() {
        var log = new List<string>();
        var work = new AfterCommitWork();
        var handler = Pipeline(work, new LoggingUnitOfWork(log), new DelegateHandler(work, async (w, _) => {
            await Task.Run(() => w.Enqueue(_ => {
                log.Add("work:from-task");
                return ValueTask.CompletedTask;
            }), Ct);
            return Result<string>.Success("ok");
        }));

        await handler.HandleAsync(new Command(), Ct);

        log.Should().Equal("commit", "work:from-task");
    }

    [Fact]
    public async Task Spec0088_FR024_ATaskTheHandlerStartedAndDidNotWaitFor_CannotEnqueueOnceTheHandlerReturned() {
        // On the execution flow the task inherited the handler's queue and added to it after the work had run, where
        // nothing ran it. The queue is the scope's now, and it is closed once the outermost handler returned.
        var log = new List<string>();
        var work = new AfterCommitWork();
        var release = new TaskCompletionSource();
        Task? started = null;
        var handler = Pipeline(work, new LoggingUnitOfWork(log), new DelegateHandler(work, (w, _) => {
            started = Task.Run(async () => {
                await release.Task;
                w.Enqueue(_ => {
                    log.Add("work:late");
                    return ValueTask.CompletedTask;
                });
            }, Ct);
            return Result<string>.Success("ok");
        }));

        await handler.HandleAsync(new Command(), Ct);
        release.SetResult();
        var late = async () => await started!;

        await late.Should().ThrowAsync<InvalidOperationException>().WithMessage("*while a handler of this scope runs*");
        log.Should().Equal("commit");
    }

    [Fact]
    public async Task Spec0088_FR024_ATimerTheHandlerCreated_FiresAfterTheHandlerReturned_AndCannotEnqueue() {
        var work = new AfterCommitWork();
        var fired = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ITimer? timer = null;
        var handler = Wrap(work, new DelegateHandler(work, (w, _) => {
            timer = TimeProvider.System.CreateTimer(_ => {
                try {
                    w.Enqueue(_ => ValueTask.CompletedTask);
                    fired.TrySetResult(null);
                }
                catch (Exception ex) {
                    fired.TrySetResult(ex);
                }
            }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return Result<string>.Success("ok");
        }));

        await handler.HandleAsync(new Command(), Ct);
        await using (timer!) {
            timer!.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);

            (await fired.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().BeOfType<InvalidOperationException>();
        }
    }

    [Fact]
    public async Task HandlerInAnotherScope_OpensItsOwnQueue() {
        // A handler dispatched into a new scope owns its own transaction, so its work does not wait for the caller.
        var log = new List<string>();
        var callerWork = new AfterCommitWork();
        var otherWork = new AfterCommitWork();
        var other = Wrap(otherWork, new EnqueueingHandler(otherWork, log, "other") { Name = "other-handler" });
        var caller = Wrap(callerWork, new DelegateHandler(callerWork, async (_, ct) => {
            await other.HandleAsync(new Command(), ct);
            log.Add("caller-handler");
            return Result<string>.Success("ok");
        }));

        await caller.HandleAsync(new Command(), Ct);

        log.Should().Equal("other-handler", "work:other", "caller-handler");
    }

    [Fact]
    public void Registration_ResolvesOneQueuePerScope_AsIAfterCommit() {
        using var provider = new ServiceCollection().AddElarionAfterCommit().BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IAfterCommit>()
            .Should().BeSameAs(scope.ServiceProvider.GetRequiredService<AfterCommitWork>());
    }

    private static IHandler<Command, Result<string>> Wrap(AfterCommitWork work, IHandler<Command, Result<string>> inner,
        ILoggerFactory? loggerFactory = null, IHostApplicationLifetime? lifetime = null) {
        return new AfterCommitDecorator<Command, Result<string>>(inner, work, Metadata, loggerFactory, lifetime);
    }

    private static IHandler<Command, Result<string>> Pipeline(AfterCommitWork work, IUnitOfWork unitOfWork,
        IHandler<Command, Result<string>> inner) {
        return Wrap(work, new TransactionDecorator<Command, Result<string>>(inner, unitOfWork, [], []));
    }

    private sealed record Command : ICommand;

    private sealed class EnqueueingHandler(AfterCommitWork work, List<string> log, params string[] items)
        : IHandler<Command, Result<string>> {
        public string Name { get; init; } = "handler";
        public Result<string> Answer { get; init; } = Result<string>.Success("ok");
        public bool Throw { get; init; }

        public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
            log.Add(Name);
            foreach (var item in items)
                work.Enqueue(_ => {
                    log.Add("work:" + item);
                    return ValueTask.CompletedTask;
                });

            if (Throw) throw new InvalidOperationException("boom");
            return ValueTask.FromResult(Answer);
        }
    }

    private sealed class DelegateHandler(
        AfterCommitWork work,
        Func<AfterCommitWork, CancellationToken, ValueTask<Result<string>>> body) : IHandler<Command, Result<string>> {
        public DelegateHandler(AfterCommitWork work, Func<AfterCommitWork, CancellationToken, Result<string>> body)
            : this(work, (w, ct) => ValueTask.FromResult(body(w, ct))) { }

        public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
            return body(work, ct);
        }
    }

    private sealed class PlainHandler(AfterCommitWork work, List<string> log) : IHandler<Command, string> {
        public ValueTask<string> HandleAsync(Command request, CancellationToken ct) {
            log.Add("handler");
            work.Enqueue(_ => {
                log.Add("work");
                return ValueTask.CompletedTask;
            });
            return ValueTask.FromResult("ok");
        }
    }

    private sealed class PreviewEnqueueingHandler(AfterCommitWork work, List<string> log)
        : IHandler<PreviewImportCommand, Result<PreviewImportOutcome>> {
        public ValueTask<Result<PreviewImportOutcome>> HandleAsync(PreviewImportCommand request, CancellationToken ct) {
            work.Enqueue(_ => {
                log.Add("work:preview");
                return ValueTask.CompletedTask;
            });
            return ValueTask.FromResult(Result<PreviewImportOutcome>.Success(new PreviewImportOutcome(["row"], [])));
        }
    }

    // Logs the transaction boundary; scopes opened while another is open are nested (a savepoint on a real backend).
    private sealed class LoggingUnitOfWork(List<string> log) : IUnitOfWork {
        private int _open;

        public bool SupportsRollback { get; init; }
        public bool FailCommit { get; init; }
        public List<int> Depths { get; } = [];

        bool IUnitOfWork.SupportsRollback => SupportsRollback;

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            Depths.Add(++_open);
            return new ValueTask<IUnitOfWorkScope>(new Scope(this));
        }

        private sealed class Scope(LoggingUnitOfWork owner) : IUnitOfWorkScope {
            private bool _done;

            public ValueTask CommitAsync(CancellationToken ct) {
                if (owner.FailCommit) throw new InvalidOperationException("commit failed");
                _done = true;
                owner.Log("commit");
                return default;
            }

            public ValueTask RollbackAsync(CancellationToken ct) {
                _done = true;
                owner.Log("rollback");
                return default;
            }

            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
                return default;
            }

            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
                return default;
            }

            public ValueTask DisposeAsync() {
                if (!_done) owner.Log("dispose");
                owner._open--;
                return default;
            }
        }

        private void Log(string entry) {
            log.Add(entry);
        }
    }

    private sealed class ReplayingStore : IIdempotencyStore {
        private string? _payload;

        public ValueTask<IdempotencyBeginResult> TryBeginAsync(IdempotencyStoreKey key, string fingerprint,
            IdempotencyConflictBehavior conflictBehavior, CancellationToken ct) {
            return new ValueTask<IdempotencyBeginResult>(_payload is null
                ? IdempotencyBeginResult.Began()
                : IdempotencyBeginResult.Replay(_payload));
        }

        public ValueTask CompleteAsync(IdempotencyStoreKey key, string payload, bool isFailure, TimeSpan retention,
            CancellationToken ct) {
            _payload = payload;
            return default;
        }

        public ValueTask AbandonAsync(IdempotencyStoreKey key, CancellationToken ct) {
            return default;
        }

        public ValueTask<int> PurgeCompletedAsync(DateTimeOffset olderThanUtc, CancellationToken ct) {
            return new ValueTask<int>(0);
        }
    }

    private sealed class StringPolicy : IIdempotencyPayloadPolicy<Command, Result<string>> {
        public IdempotencyScope Scope => IdempotencyScope.Global;
        public bool KeyRequired => true;
        public bool Fingerprint => false;
        public IdempotencyConflictBehavior ConflictBehavior => IdempotencyConflictBehavior.Conflict;
        public IdempotencyFailureStorage StoreFailures => IdempotencyFailureStorage.None;
        public TimeSpan Retention => TimeSpan.FromHours(1);

        public string Serialize(Result<string> response, JsonSerializerOptions options) {
            return response.Value;
        }

        public Result<string> Deserialize(string payload, JsonSerializerOptions options) {
            return Result<string>.Success(payload);
        }
    }

    private sealed class FixedKey : IIdempotencyKeyAccessor {
        public bool TryGetKey([NotNullWhen(true)] out string? resolvedKey) {
            resolvedKey = "key-1";
            return true;
        }
    }

    private sealed class Lifetime(CancellationToken stopping) : IHostApplicationLifetime {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() { }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory, ILogger {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) {
            return this;
        }

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            Entries.Add((logLevel, exception));
        }
    }
}
