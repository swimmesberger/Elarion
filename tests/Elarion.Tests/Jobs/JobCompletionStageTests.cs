using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Elarion.Tests.Pipeline.ConcurrencyFailureClassifierTests;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The completion stage of a job (spec 0068, FR-021; ADR-0221): directly inside the transaction stage, it marks the job
/// the worker dispatched done in the handler's own transaction, once per run of that transaction, and only for the very
/// command instance the worker dispatched; everything else passes through. The job store's update is a fake here.
/// </summary>
public sealed class JobCompletionStageTests {
    private static readonly TransactionOptions NoDelay = new() { RetryDelay = TimeSpan.Zero };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0068_FR021_AJobThatSucceeds_IsMarkedDoneInItsOwnTransaction_BeforeTheCommit() {
        var unitOfWork = new RunUnitOfWork();
        var completion = new FakeCompletion(unitOfWork);
        var (run, command) = Dispatched(completion);

        var result = await Pipeline(new ScriptedHandler(), run, unitOfWork).HandleAsync(command, Ct);

        result.IsSuccess.Should().BeTrue();
        completion.Calls.Should().Be(1);
        completion.CommitsSeen.Should().Equal(0);
        completion.OpenScopesSeen.Should().Equal(1);
        unitOfWork.Commits.Should().Be(1);
        run.CompletedInTransaction.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0068_FR021_AFailedResult_IsNotMarkedDone_AndTheTransactionRollsBack() {
        var unitOfWork = new RunUnitOfWork();
        var completion = new FakeCompletion(unitOfWork);
        var (run, command) = Dispatched(completion);

        var result = await Pipeline(new ScriptedHandler { Fails = true }, run, unitOfWork).HandleAsync(command, Ct);

        result.IsSuccess.Should().BeFalse();
        completion.Calls.Should().Be(0);
        unitOfWork.Commits.Should().Be(0);
        unitOfWork.Rollbacks.Should().Be(1);
        run.CompletedInTransaction.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0068_FR021_ARunTheDatabaseAbortedAfterTheUpdate_RunsAgain_AndMarksTheJobDoneAgain() {
        // The commit fails with a serialization failure: the update of the first run is rolled back with the rest, so the
        // repeated run must make it again.
        var unitOfWork = new RunUnitOfWork { FailingCommits = 1 };
        var completion = new FakeCompletion(unitOfWork);
        var (run, command) = Dispatched(completion);
        var handler = new ScriptedHandler();

        var result = await Pipeline(handler, run, unitOfWork).HandleAsync(command, Ct);

        result.IsSuccess.Should().BeTrue();
        handler.Calls.Should().Be(2);
        completion.Calls.Should().Be(2);
        unitOfWork.Commits.Should().Be(1);
        run.CompletedInTransaction.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0068_FR021_AnUpdateTheDatabaseAborted_RunsTheTransactionAgain() {
        var unitOfWork = new RunUnitOfWork();
        var completion = new FakeCompletion(unitOfWork) { Failure = Postgres(PostgresErrorCodes.SerializationFailure) };
        var (run, command) = Dispatched(completion);
        var handler = new ScriptedHandler();

        var result = await Pipeline(handler, run, unitOfWork).HandleAsync(command, Ct);

        result.IsSuccess.Should().BeTrue();
        handler.Calls.Should().Be(2);
        completion.Calls.Should().Be(2);
        unitOfWork.Commits.Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR021_AnAttemptAnotherWorkerTookOver_Throws_AndItsWorkIsRolledBack() {
        var unitOfWork = new RunUnitOfWork();
        var completion = new FakeCompletion(unitOfWork) { Matches = false };
        var jobId = Guid.CreateVersion7();
        var (run, command) = Dispatched(completion, jobId, attempt: 3);

        var act = async () => await Pipeline(new ScriptedHandler(), run, unitOfWork).HandleAsync(command, Ct);

        var thrown = (await act.Should().ThrowAsync<JobTakenOverException>()).Which;
        thrown.JobId.Should().Be(jobId);
        thrown.Attempt.Should().Be(3);
        unitOfWork.Commits.Should().Be(0);
        run.CompletedInTransaction.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0068_FR021_ACallOfTheHandlerOutsideAJob_PassesThrough() {
        var unitOfWork = new RunUnitOfWork();
        var run = new JobRun();

        var result = await Pipeline(new ScriptedHandler(), run, unitOfWork).HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
        run.CompletedInTransaction.Should().BeFalse();
        unitOfWork.Commits.Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR021_ACommandOfTheJobsOwnType_ThatItsHandlerSendsInProcess_DoesNotCompleteTheJob() {
        var unitOfWork = new RunUnitOfWork();
        var completion = new FakeCompletion(unitOfWork);
        var (run, command) = Dispatched(completion);
        // The job's handler sends another command of its own type through the same pipeline, in the same scope.
        var nested = new ScriptedHandler();
        var nestedPipeline = Pipeline(nested, run, unitOfWork);
        var outer = new ScriptedHandler { Nested = nestedPipeline };

        var result = await Pipeline(outer, run, unitOfWork).HandleAsync(command, Ct);

        result.IsSuccess.Should().BeTrue();
        nested.Calls.Should().Be(1);
        completion.Calls.Should().Be(1);
        completion.OpenScopesSeen.Should().Equal(1);
        unitOfWork.Commits.Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR021_AnotherCommandInstance_EqualToTheDispatchedOne_DoesNotCompleteTheJob() {
        var unitOfWork = new RunUnitOfWork();
        var completion = new FakeCompletion(unitOfWork);
        var (run, _) = Dispatched(completion);

        // Command is a record: an equal instance is still not the dispatched one.
        await Pipeline(new ScriptedHandler(), run, unitOfWork).HandleAsync(new Command(), Ct);

        completion.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AJobContextThatIsNotTheFrameworksOwn_LeavesTheStageInert() {
        var unitOfWork = new RunUnitOfWork();

        var result = await Pipeline(new ScriptedHandler(), new StandInContext(), unitOfWork).HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void Spec0068_FR023_TheDefaultJobContext_AnswersNoJob() {
        using var provider = new ServiceCollection().AddElarionJobContext().BuildServiceProvider();
        using var scope = provider.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<IJobContext>();

        context.IsJob.Should().BeFalse();
        context.JobId.Should().BeNull();
        context.Attempt.Should().Be(0);
        context.Invoking(static c => c.Id).Should().Throw<InvalidOperationException>()
            .WithMessage("*scope that runs no job*IJobContext.JobId*IJobContext.IsJob*");
    }

    [Fact]
    public void Spec0068_FR023_TheJobContext_DescribesTheScopesRun_AndEachScopeHasItsOwn() {
        using var provider = new ServiceCollection().AddElarionJobContext().BuildServiceProvider();
        using var running = provider.CreateScope();
        using var other = provider.CreateScope();
        var jobId = Guid.CreateVersion7();

        running.ServiceProvider.GetRequiredService<JobRun>().Begin(new Command(), jobId, 2, new FakeCompletion(new RunUnitOfWork()));

        var context = running.ServiceProvider.GetRequiredService<IJobContext>();
        context.IsJob.Should().BeTrue();
        context.JobId.Should().Be(jobId);
        context.Id.Should().Be(jobId, "inside a job the id needs no check");
        context.Attempt.Should().Be(2);
        other.ServiceProvider.GetRequiredService<IJobContext>().IsJob.Should().BeFalse();
    }

    [Fact]
    public void ARun_IsBegunOncePerScope_FromTheFirstAttempt() {
        var run = new JobRun();
        var completion = new FakeCompletion(new RunUnitOfWork());

        var zero = () => run.Begin(new Command(), Guid.CreateVersion7(), 0, completion);
        zero.Should().Throw<ArgumentOutOfRangeException>();

        run.Begin(new Command(), Guid.CreateVersion7(), 1, completion);
        var again = () => run.Begin(new Command(), Guid.CreateVersion7(), 1, completion);
        again.Should().Throw<InvalidOperationException>();
    }

    private static (JobRun Run, Command Command) Dispatched(IJobCompletion completion, Guid? jobId = null, int attempt = 1) {
        var run = new JobRun();
        var command = new Command();
        run.Begin(command, jobId ?? Guid.CreateVersion7(), attempt, completion);
        return (run, command);
    }

    // The order the generator emits: the transaction stage outside, the completion stage directly inside it.
    private static TransactionDecorator<Command, Result<string>> Pipeline(
        IHandler<Command, Result<string>> handler, IJobContext context, RunUnitOfWork unitOfWork) {
        return new TransactionDecorator<Command, Result<string>>(
            new JobCompletionDecorator<Command, Result<string>>(handler, context),
            unitOfWork, [], [], options: NoDelay);
    }

    private sealed record Command : ICommand;

    private sealed class StandInContext : IJobContext {
        public bool IsJob => true;
        public Guid? JobId => Guid.Empty;
        public int Attempt => 1;
        public DateTimeOffset? PlannedFor => null;

        public ValueTask ReportAsync(int? percent, string? text, CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask SaveAsync<T>(T state, CancellationToken ct = default) where T : class => ValueTask.CompletedTask;

        public ValueTask<T?> LoadAsync<T>(CancellationToken ct = default) where T : class => ValueTask.FromResult<T?>(null);
    }

    // Succeeds (or fails, when told to); with a nested pipeline, it first sends a new command of its own type through it.
    private sealed class ScriptedHandler : IHandler<Command, Result<string>> {
        public int Calls { get; private set; }

        public bool Fails { get; init; }

        public IHandler<Command, Result<string>>? Nested { get; init; }

        public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
            Calls++;
            if (Nested is not null)
                await Nested.HandleAsync(new Command(), ct);

            return Fails ? Result<string>.Failure(AppError.Conflict("No.", "test.no")) : Result<string>.Success("done");
        }
    }

    // The job store's guarded update, as a fake: records what the transaction looked like when it ran.
    private sealed class FakeCompletion(RunUnitOfWork unitOfWork) : IJobCompletion {
        private int _failures;

        public int Calls { get; private set; }

        public bool Matches { get; init; } = true;

        public Exception? Failure { get; init; }

        public List<int> CommitsSeen { get; } = [];

        public List<int> OpenScopesSeen { get; } = [];

        public ValueTask<JobHold> HoldAsync(CancellationToken ct) => ValueTask.FromResult(Matches ? JobHold.Held : JobHold.TakenOver);

        public ValueTask<bool> CompleteAsync(string? answer, CancellationToken ct) {
            Calls++;
            CommitsSeen.Add(unitOfWork.Commits);
            OpenScopesSeen.Add(unitOfWork.Open);
            if (Failure is not null && _failures++ == 0)
                throw Failure;

            return ValueTask.FromResult(Matches);
        }
    }

    // A unit of work whose first open scope owns the transaction and whose scopes begun while it is open join it.
    private sealed class RunUnitOfWork : IUnitOfWork {
        public int Open { get; private set; }

        public int Commits { get; private set; }

        public int Rollbacks { get; private set; }

        public int FailingCommits { get; init; }

        private int _failedCommits;

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            return new ValueTask<IUnitOfWorkScope>(new Scope(this, Open++ == 0));
        }

        public ValueTask ResetAsync(CancellationToken ct) => default;

        private sealed class Scope(RunUnitOfWork owner, bool ownsTransaction) : IUnitOfWorkScope {
            private bool _disposed;

            public bool OwnsTransaction => ownsTransaction;

            public ValueTask CommitAsync(CancellationToken ct) {
                if (!ownsTransaction) return default;

                if (owner._failedCommits < owner.FailingCommits) {
                    owner._failedCommits++;
                    throw Postgres(PostgresErrorCodes.SerializationFailure);
                }

                owner.Commits++;
                return default;
            }

            public ValueTask RollbackAsync(CancellationToken ct) {
                if (ownsTransaction) owner.Rollbacks++;
                return default;
            }

            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) => default;

            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) => default;

            public ValueTask DisposeAsync() {
                if (!_disposed) owner.Open--;
                _disposed = true;
                return default;
            }
        }
    }
}
