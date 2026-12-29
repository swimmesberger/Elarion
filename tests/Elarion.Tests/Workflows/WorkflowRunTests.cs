using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Queues;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>Runs, steps and replay of spec 0083 on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowRunTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowRunTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Runs, steps and replay of spec 0083 on SQLite.</summary>
public sealed class SqliteWorkflowRunTests(SqliteJobStoreFixture fixture)
    : WorkflowRunTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// Runs, steps and replay (spec 0083, FR-001 to FR-011, FR-013 to FR-016, FR-023, FR-024, FR-029, FR-041): a run goes
/// on by a message whose advance replays the workflow's method against the run's record, on nodes of their own on a
/// fresh database per test. The runs advance on the test support's drain unless a test starts a worker.
/// </summary>
public abstract class WorkflowRunTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private StepScript Steps { get; } = new();

    [Fact]
    public async Task Spec0083_FR008_FR009_FR010_AChainOfSteps_RunsInOneAdvance_AndRecordsEachAnswerWithItsWrites() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var sums = new List<int>();
        WorkflowScripts.On(tag, async (input, run) => {
            var first = await run.StepAsync("reserve", new WriteStep(input.Tag, 1));
            var second = await run.StepAsync("check", new ReadStep(input.Tag, 2));
            var third = await run.StepAsync("charge", new WriteStep(input.Tag, 3));
            sums.Add(first.Value.Number + second.Value.Number + third.Value.Number);
            return Result.Success();
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "order:1");
        var reports = await DrainAsync(host);

        start.Outcome.Should().Be(WorkflowStartOutcome.Started);
        reports.Should().ContainSingle("the run goes on to the next step in the same advance").Which.Error.Should().BeNull();
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Advances.Should().Be(1);
        run.Key.Should().Be("order:1");
        run.Workflow.Should().Be(WorkflowTestRegistration.Scripted);
        run.Steps.Select(static s => (s.Name, s.Position, s.State)).Should().Equal(
            ("reserve", 1, WorkflowStepState.Succeeded), ("check", 2, WorkflowStepState.Succeeded),
            ("charge", 3, WorkflowStepState.Succeeded));
        run.Steps[0].Answer.Should().Contain(tag).And.Contain("1");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(2, "each command step wrote its row with its record");
        sums.Should().Contain(6, "the method got each handler's answer");
        Steps.CallsOf(tag).Should().HaveCount(3);
    }

    [Fact]
    public async Task Spec0083_FR009_FR011_ACrashBetweenSteps_AnswersTheRecordedSteps_AndRunsTheNextOnAnotherNode() {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps, drain: false));
        var tag = Tag();
        var gated = tag + "-gated";
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Steps.On(gated, async call => {
            if (Interlocked.Increment(ref calls) == 1) {
                reached.TrySetResult();
                await release.Task;
            }

            return new StepValue(call.Tag, 2);
        });
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("backup", new WriteStep(input.Tag, 1));
            await run.StepAsync("notify", new OnceStep(gated, 2));
            await run.StepAsync("deploy", new WriteStep(input.Tag, 3));
            return Result.Success();
        });
        await host.StartWorkerAsync();

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "stack:7");
        await reached.Task.WaitAsync(Wait.Default, Ct);
        host.Crash();
        await RunningPeerAsync(host, services => WorkflowTestRegistration.Add(services, Steps, drain: false));
        var run = await WaitForRunAsync(host, start.RunId, static r => r.State != WorkflowRunState.Running);
        // The crashed node's handler ends after the peer finished: its late record finds the run no longer its own.
        release.TrySetResult();

        run.State.Should().Be(WorkflowRunState.Succeeded);
        run.Advances.Should().Be(2);
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 3],
            "the recorded step answered from its record on the other node, without its handler");
        var notify = Steps.CallsOf(gated);
        notify.Should().HaveCount(2, "a [NoTransaction] step that was cut off runs again");
        notify.Select(static c => c.Id).Distinct().Should().ContainSingle()
            .Which.Should().Be(run.Steps.Single(s => s.Name == "notify").StepId, "the step id is the same in every attempt");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(2, "a command step's writes commit once, with its record");
        await Task.Delay(200, Ct);
        (await GetAsync(host, start.RunId))!.Steps.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0083_FR009_FR011_AStepThatEndsWhileItsNodeShutsDown_IsRecordedWhenItSucceeded_AndRunsAgainWhenItFailed(
        bool succeeds) {
        void Node(IServiceCollection services) {
            WorkflowTestRegistration.Add(services, Steps, drain: false);
            // The handler goes on until the shutdown cancels its token.
            services.Configure<QueuesOptions>(static options => options.ShutdownGrace = TimeSpan.Zero);
        }

        var host = await HostAsync(configure: Node);
        var tag = Tag();
        var gated = tag + "-gated";
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Steps.On(gated, async call => {
            if (Interlocked.Increment(ref calls) > 1) return new StepValue(call.Tag, 2);

            reached.TrySetResult();
            await call.StopRequestedAsync();
            return succeeds ? new StepValue(call.Tag, 1) : AppError.BusinessRule("The call was broken off.");
        });
        WorkflowScripts.On(tag, async (input, run) => {
            var notified = await run.StepAsync("notify", new OnceStep(gated));
            if (!notified.IsSuccess) return notified.Error;

            await run.StepAsync("deploy", new WriteStep(input.Tag, notified.Value.Number));
            return Result.Success();
        });
        await host.StartWorkerAsync();

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "stack:9");
        await reached.Task.WaitAsync(Wait.Default, Ct);
        await host.StopWorkerAsync();
        (await GetAsync(host, start.RunId))!.Steps.Select(static s => s.Name).Should().Equal(succeeds ? ["notify"] : [],
            "a failure under a shutdown may come from the shutdown, and is no answer of the step");
        await RunningPeerAsync(host, Node);
        var run = await WaitForRunAsync(host, start.RunId, static r => r.State != WorkflowRunState.Running);

        run.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(gated).Should().HaveCount(succeeds ? 1 : 2);
        Steps.CallsOf(tag).Should().ContainSingle().Which.Number.Should().Be(succeeds ? 1 : 2);
    }

    [Fact]
    public async Task Spec0083_FR006_StartingTwice_AddsOneRun_AndAnswersAlreadyRunningWithIt_UntilItEnded() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static (_, _) => ValueTask.FromResult(Result.Success()));

        var first = await StartAsync<ScriptedWorkflow>(host, tag, "stack:7");
        var second = await StartAsync<ScriptedWorkflow>(host, tag, "stack:7");
        var other = await StartAsync<ScriptedWorkflow>(host, tag, "stack:8");

        first.Outcome.Should().Be(WorkflowStartOutcome.Started);
        second.Should().Be(new WorkflowStart { RunId = first.RunId, Outcome = WorkflowStartOutcome.AlreadyRunning });
        other.Outcome.Should().Be(WorkflowStartOutcome.Started);
        (await RunsOfKeyAsync(host, "stack:7")).Should().Be(1);

        await DrainAsync(host);
        var afterTheEnd = await StartAsync<ScriptedWorkflow>(host, tag, "stack:7");

        afterTheEnd.Outcome.Should().Be(WorkflowStartOutcome.Started, "the run of the key ended");
        afterTheEnd.RunId.Should().NotBe(first.RunId);
        (await RunsOfKeyAsync(host, "stack:7")).Should().Be(2);
        (await FindAsync(host, "stack:7"))!.Id.Should().Be(afterTheEnd.RunId, "the latest run of the key is found");
        (await GetAsync(host, first.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR006_StartsOnTwoNodesAtOnce_AddOneRunPerKey() {
        var host = await WorkflowHostAsync();
        var peer = Peer(host, services => WorkflowTestRegistration.Add(services, Steps));
        var tag = Tag();
        WorkflowScripts.On(tag, static (_, _) => ValueTask.FromResult(Result.Success()));

        for (var round = 0; round < 12; round++) {
            var key = $"stack:{round}";
            using var go = new ManualResetEventSlim();
            var starts = await Task.WhenAll(
                Task.Run(async () => { go.Wait(Ct); return await StartAsync<ScriptedWorkflow>(host, tag, key); }, Ct),
                Task.Run(async () => { go.Wait(Ct); return await StartAsync<ScriptedWorkflow>(peer, tag, key); }, Ct),
                Task.Run(() => { go.Set(); return Task.FromResult<WorkflowStart>(null!); }, Ct));

            var both = starts.Take(2).ToList();
            both.Count(static s => s.Outcome == WorkflowStartOutcome.Started).Should().Be(1, $"round {round}");
            both.Select(static s => s.RunId).Distinct().Should().ContainSingle($"round {round} answers one run");
            (await RunsOfKeyAsync(host, key)).Should().Be(1);
        }
    }

    [Fact]
    public async Task Spec0083_FR005_AStartInAUnitOfWork_ExistsExactlyWhenItCommits() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static (_, _) => ValueTask.FromResult(Result.Success()));

        await using (var scope = host.CreateScope()) {
            await using var work = await scope.UnitOfWork.BeginAsync(default, Ct);
            await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), "rolled", Ct);
            await work.RollbackAsync(Ct);
        }

        WorkflowStart committed;
        await using (var scope = host.CreateScope()) {
            await using var work = await scope.UnitOfWork.BeginAsync(default, Ct);
            committed = await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), "committed", Ct);
            await work.CommitAsync(Ct);
        }

        (await RunsOfKeyAsync(host, "rolled")).Should().Be(0);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_queue_messages")).Should().Be(1, "only the committed start sent a message");
        (await GetAsync(host, committed.RunId))!.State.Should().Be(WorkflowRunState.Running);
    }

    [Fact]
    public async Task Spec0083_FR007_ARun_BelongsToItsTenant_RunsItsStepsThere_AndIsVisibleAsAJobIs() {
        var host = await WorkflowHostAsync(static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var step = await run.StepAsync("read", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "stack:7", tenant: "acme");
        var globex = await StartAsync<ScriptedWorkflow>(host, tag, "stack:7", tenant: "globex");
        await DrainAsync(host);

        globex.Outcome.Should().Be(WorkflowStartOutcome.Started, "the key is the tenant's");
        Steps.CallsOf(tag).Select(static c => c.TenantId).Should().BeEquivalentTo(["acme", "globex"]);
        (await GetAsync(host, start.RunId, tenant: "acme"))!.State.Should().Be(WorkflowRunState.Succeeded);
        (await GetAsync(host, start.RunId, tenant: "globex")).Should().BeNull("a run of another tenant does not exist");
        (await GetAsync(host, start.RunId)).Should().NotBeNull("no tenant sees every run of the store");
        (await FindAsync(host, "stack:7", tenant: "globex"))!.Id.Should().Be(globex.RunId);
    }

    [Fact]
    public async Task Spec0083_FR010_AStepThatRollsBack_LeavesNeitherItsWritesNorItsRecord() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var calls = 0;
        Steps.On(tag, call => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? Result<StepValue>.Failure(AppError.Internal("The ledger is down."))
            : Result<StepValue>.Success(new StepValue(call.Tag, 1))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var step = await run.StepAsync("book", new WriteStep(input.Tag, 1));
            return step.IsSuccess ? Result.Success() : step.Error;
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "book:1");
        var first = await DrainAsync(host);

        first.Should().ContainSingle().Which.Error!.Message.Should().Contain("'book'").And.Contain("The ledger is down.");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0, "the row rolled back with the step");
        (await GetAsync(host, start.RunId))!.Steps.Should().BeEmpty("the record rolled back with the row");
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Running, "an internal error retries the advance");

        await DueNowAsync(host, start.RunId);
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Should().ContainSingle();
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0083_FR011_ANoTransactionStep_RunsAgainAfterAFailure_WithTheSameStepIdInEveryAttempt() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var calls = 0;
        Steps.On(tag, call => Interlocked.Increment(ref calls) == 1
            ? throw new HttpRequestException("The mail server hung up.")
            : Task.FromResult(Result<StepValue>.Success(new StepValue(call.Tag, 1))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var step = await run.StepAsync("mail", new OnceStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "mail:1");
        await DrainAsync(host);
        var failed = await GetAsync(host, start.RunId);
        await DueNowAsync(host, start.RunId);
        await DrainAsync(host);

        failed!.Error!.Code.Should().Be("workflow.exception");
        failed.Error.Message.Should().Contain("The mail server hung up.");
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        var calledWith = Steps.CallsOf(tag);
        calledWith.Should().HaveCount(2);
        calledWith.Select(static c => c.Id).Distinct().Should().ContainSingle()
            .Which.Should().Be(run.Steps.Single().StepId).And.NotBe(start.RunId, "the step has an id of its own");
        run.Steps.Single().StepId.Should().Be(StepIds.Of(start.RunId, "mail"));
    }

    [Fact]
    public async Task Spec0083_FR013_FR024_AStepThatFailedForGood_AnswersAFailedResult_AndTheMethodDecides() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var refusing = tag + "-refused";
        Steps.On(refusing, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The card is expired."))));
        var seen = new List<AppError>();
        WorkflowScripts.On(tag, async (input, run) => {
            var charge = await run.StepAsync("charge", new WriteStep(refusing));
            if (!charge.IsSuccess) seen.Add(charge.Error);
            var cancel = await run.StepAsync("cancel", new ReadStep(input.Tag));
            return cancel.IsSuccess ? Result.Success() : cancel.Error;
        });
        var failing = Tag();
        WorkflowScripts.On(failing, static (_, _) => ValueTask.FromResult<Result>(AppError.Internal("Decided to stop.")));

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "order:1");
        var fails = await StartAsync<ScriptedWorkflow>(host, failing, "order:2");
        await DrainAsync(host);

        // The live advance and the test host's replay of it (FR-041) both got the failed result.
        seen.Should().NotBeEmpty().And.OnlyContain(static error => error.Kind == ErrorKind.Validation);
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded, "the method handled the failure with an if");
        run.Steps[0].State.Should().Be(WorkflowStepState.Failed);
        run.Steps[0].Error!.Message.Should().Be("The card is expired.");
        (await host.CountBusinessRowsAsync(refusing)).Should().Be(0, "a failed command rolled back");
        var failed = await GetAsync(host, fails.RunId);
        failed!.State.Should().Be(WorkflowRunState.Failed);
        failed.Advances.Should().Be(1, "an error of the method ends the run, whatever its kind");
        failed.Error!.Message.Should().Be("Decided to stop.");
    }

    [Fact]
    public async Task Spec0083_FR014_TwoStepsOfOneName_FailTheRunWithAnErrorThatNamesTheStep() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.StepAsync("charge", new ReadStep(input.Tag, 1));
            await run.StepAsync("charge", new ReadStep(input.Tag, 2));
            return Result.Success();
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "order:1");
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.Advances.Should().Be(1);
        run.Error!.Code.Should().Be(WorkflowErrors.StepRepeated);
        run.Error.Message.Should().Contain("'charge'");
        Steps.CallsOf(tag).Should().ContainSingle("the second step of the name ran nowhere");
    }

    [Fact]
    public async Task Spec0083_FR015_AnAnswerOverOneMegabyte_IsRefused_NamingTheStepTheSizeAndTheLimit() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        Steps.On(tag, static call => Task.FromResult(Result<StepValue>.Success(
            new StepValue(call.Tag, 1, new string('x', IWorkflowRun.MaxAnswerBytes)))));
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.StepAsync("export", new WriteStep(input.Tag));
            return Result.Success();
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "export:1");
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.Error!.Code.Should().Be(WorkflowErrors.AnswerTooLarge);
        run.Error.Message.Should().Contain("'export'").And.Contain("1,048,576 bytes (1 MB)").And.MatchRegex(@"is 1,048,6\d\d bytes");
        run.Steps.Should().BeEmpty();
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0, "the step's writes rolled back with the refused record");
    }

    [Fact]
    public async Task Spec0083_FR016_ARunIsRefusedItsStep1001_AndLogsAWarningAt500() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            for (var i = 1; i <= IWorkflowRun.MaxSteps + 1; i++)
                await run.StepAsync($"s{i}", new ReadStep(input.Tag, i));
            return Result.Success();
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "many:1");
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.Error!.Code.Should().Be(WorkflowErrors.TooManySteps);
        run.Error.Message.Should().Contain("'s1001'").And.Contain("number 1001").And.Contain("limit of 1000 steps");
        run.Steps.Should().HaveCount(IWorkflowRun.MaxSteps);
        host.Logs.Entries.Count(static e => e.Level == LogLevel.Warning && e.Message.Contains("step number 500", StringComparison.Ordinal))
            .Should().Be(1);
    }

    [Fact]
    public async Task Spec0083_FR023_StartedAt_IsTheSameInEveryAdvance() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var calls = 0;
        Steps.On(tag, call => Task.FromResult(call.Number == 2 && Interlocked.Increment(ref calls) == 1
            ? Result<StepValue>.Failure(AppError.Internal("Not yet."))
            : Result<StepValue>.Success(new StepValue(call.Tag, call.Number))));
        var seen = new List<DateTimeOffset>();
        WorkflowScripts.On(tag, async (input, run) => {
            seen.Add(run.StartedAt);
            await run.StepAsync("first", new ReadStep(input.Tag, 1));
            var second = await run.StepAsync("second", new ReadStep(input.Tag, 2));
            return second.IsSuccess ? Result.Success() : second.Error;
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "time:1");
        await DrainAsync(host);
        await Task.Delay(20, Ct);
        await DueNowAsync(host, start.RunId);
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Advances.Should().Be(2);
        seen.Should().HaveCountGreaterThanOrEqualTo(2).And.OnlyContain(time => time == run.StartedAt);
    }

    [Fact]
    public async Task Spec0083_FR029_AnExceptionOfTheMethod_RetriesTheAdvance_AndTheRunGoesOnAfterTheFix() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var broken = true;
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("first", new WriteStep(input.Tag, 1));
            if (Volatile.Read(ref broken)) throw new InvalidOperationException("A bug after the first step.");
            await run.StepAsync("second", new WriteStep(input.Tag, 2));
            return Result.Success();
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "bug:1");
        var failedAdvance = await DrainAsync(host);

        failedAdvance.Should().ContainSingle().Which.Error!.Message.Should().Contain("A bug after the first step.");
        (await host.DueAtAsync(start.RunId)).Should().NotBeNull("the queue tries the advance again");
        var waiting = await GetAsync(host, start.RunId);
        waiting!.State.Should().Be(WorkflowRunState.Running);
        waiting.Error!.Message.Should().Contain("A bug after the first step.", "the run says why it did not go on");

        Volatile.Write(ref broken, false);
        await DueNowAsync(host, start.RunId);
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Select(static s => s.Name).Should().Equal("first", "second");
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2], "the first step answered from its record");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(2);
    }

    [Fact]
    public async Task Spec0083_FR004_ARunStoredUnderAFormerName_GoesOnWithTheClass() {
        var former = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps, formerNode: true));
        var current = Peer(former, services => WorkflowTestRegistration.Add(services, Steps));
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var step = await run.StepAsync("read", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });

        var start = await StartAsync<RenamedWorkflow>(former, tag, "stack:7");
        var again = await StartAsync<RenamedWorkflow>(current, tag, "stack:7");
        await DrainAsync(current);

        again.Should().Be(new WorkflowStart { RunId = start.RunId, Outcome = WorkflowStartOutcome.AlreadyRunning },
            "a start under the current name finds the run that is open under the former one");
        var run = await GetAsync(current, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Workflow.Should().Be(WorkflowTestRegistration.RenamedFormer);
        Steps.CallsOf(tag).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0083_FR002_AHostWithoutThePackage_HasNoTableOfWorkflows() {
        var without = await HostAsync();
        var with = await WorkflowHostAsync();

        (await TablesAsync(without)).Should().Be(0);
        (await TablesAsync(with)).Should().Be(3, "the runs, the steps and the stream's history");
    }

    [Fact]
    public async Task Spec0083_FR041_AMethodThatAsksForOtherStepsOnReplay_FailsTheRunOnATestsDrain_NamingTheStep() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var calls = 0;
        WorkflowScripts.On(tag, async (input, run) => {
            // A name from the call count: the replay asks for another step than the one the advance recorded.
            await run.StepAsync($"step-{Interlocked.Increment(ref calls)}", new ReadStep(input.Tag));
            return Result.Success();
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "random:1");
        var reports = await DrainAsync(host);

        var error = reports.Should().ContainSingle().Which.Error!;
        error.Code.Should().Be(WorkflowErrors.ReplayDiffers);
        error.Message.Should().Contain("'step-2'").And.Contain("'step-1'");
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Failed);
    }

    [Fact]
    public async Task Spec0083_FR041_ANewStepWhileARecordedOneWasNotAskedFor_RunsNowhere_AndFailsTheRunOnATestsDrain() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var version = 1;
        Steps.On(tag, call => Task.FromResult(call.Number == 2 && Volatile.Read(ref version) == 1
            ? Result<StepValue>.Failure(AppError.Internal("Not yet."))
            : Result<StepValue>.Success(new StepValue(call.Tag, call.Number))));
        WorkflowScripts.On(tag, async (input, run) => {
            // A deployment between two advances renamed the first step.
            await run.StepAsync(Volatile.Read(ref version) == 1 ? "backup" : "snapshot", new ReadStep(input.Tag, 1));
            var next = await run.StepAsync("deploy", new ReadStep(input.Tag, 2));
            return next.IsSuccess ? Result.Success() : next.Error;
        });

        var start = await StartAsync<ScriptedWorkflow>(host, tag, "stack:7");
        await DrainAsync(host);
        Volatile.Write(ref version, 2);
        await DueNowAsync(host, start.RunId);
        var reports = await DrainAsync(host);

        var error = reports.Should().ContainSingle().Which.Error!;
        error.Code.Should().Be(WorkflowErrors.ReplayDiffers);
        error.Message.Should().Contain("'snapshot'").And.Contain("'backup'");
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2],
            "the renamed step ran nowhere, nor the step after it");
    }

    [Fact]
    public async Task Spec0083_Trial_ARunThatSuspends_LeavesNothingInMemoryThatMustBeContinued_WithRuntimeAsync() {
        typeof(CanaryWorkflow).GetMethod(nameof(CanaryWorkflow.RunAsync))!.GetCustomAttribute<AsyncStateMachineAttribute>()
            .Should().BeNull("the method is compiled with runtime async, without a state machine type");

        await AbandonedRunIsCollectedAsync<CanaryWorkflow>(CanaryWorkflow.Canaries);
    }

    [Fact]
    public async Task Spec0083_Trial_ARunThatSuspends_LeavesNothingInMemoryThatMustBeContinued_WithAStateMachine() {
        typeof(ClassicCanaryWorkflow).GetMethod(nameof(ClassicCanaryWorkflow.RunAsync))!
            .GetCustomAttribute<AsyncStateMachineAttribute>()
            .Should().NotBeNull("the method is compiled with the compiler's own state machine");

        await AbandonedRunIsCollectedAsync<ClassicCanaryWorkflow>(ClassicCanaryWorkflow.Canaries);
    }

    // The method keeps an object alive across a step that suspends the run (an internal error, retried later): once the
    // advance ended, nothing but the abandoned method references it, and a collection takes it.
    private async Task AbandonedRunIsCollectedAsync<TWorkflow>(System.Collections.Concurrent.ConcurrentDictionary<string, WeakReference> canaries)
        where TWorkflow : class, IWorkflow<ScriptInput> {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        Steps.On(tag, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Internal("Later."))));

        var start = await StartAsync<TWorkflow>(host, tag, "trial:1");
        var reports = await DrainAsync(host);

        reports.Should().ContainSingle().Which.Error!.Message.Should().Contain("Later.");
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Running, "the run suspended, it did not end");
        var canary = canaries[tag];
        for (var i = 0; i < 10 && canary.IsAlive; i++) {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10, Ct);
        }

        canary.IsAlive.Should().BeFalse("nothing holds the suspended method once its advance ended");
    }

    private Task<JobTestHost> WorkflowHostAsync(Action<IServiceCollection>? configure = null) {
        return HostAsync(configure: services => {
            configure?.Invoke(services);
            WorkflowTestRegistration.Add(services, Steps);
        });
    }

    private static async Task<WorkflowStart> StartAsync<TWorkflow>(JobTestHost host, string tag, string key,
        string? tenant = null) where TWorkflow : class, IWorkflow<ScriptInput> {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().StartAsync<TWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static async Task<WorkflowRunInfo?> FindAsync(JobTestHost host, string key, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().FindAsync<ScriptedWorkflow>(key, Ct);
    }

    private static async Task<WorkflowRunInfo> WaitForRunAsync(JobTestHost host, Guid runId, Func<WorkflowRunInfo, bool> until) {
        WorkflowRunInfo? last = null;
        await Wait.UntilAsync(async () => (last = await GetAsync(host, runId)) is { } run && until(run), null,
            () => $"run {runId} is {last?.State} after {last?.Advances} advance(s), error {last?.Error?.Message}");
        return last!;
    }

    // The test support's drain: the worker's own claim and end, with the test host's replay check (FR-040, FR-041).
    private static async Task<IReadOnlyList<DrainReport>> DrainAsync(JobTestHost host) {
        return await host.DrainDueAsync();
    }

    private static Task DueNowAsync(JobTestHost host, Guid runId) => host.MakeDueAsync(runId);

    private static Task<long> RunsOfKeyAsync(JobTestHost host, string key) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_runs WHERE run_key = {key}");
    }

    private Task<long> TablesAsync(JobTestHost host) {
        string[] tables = ["elarion_workflow_runs", "elarion_workflow_steps", "elarion_workflows_schema_history"];
        return IsPostgreSql
            ? host.ValueAsync<long>($"SELECT count(*) FROM information_schema.tables WHERE table_name IN {tables}")
            : host.ValueAsync<long>($"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN {tables}");
    }
}
