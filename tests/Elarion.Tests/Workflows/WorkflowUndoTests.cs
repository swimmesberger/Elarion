using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>Undo (spec 0083, FR-024 to FR-027, FR-029) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowUndoTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowUndoTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Undo (spec 0083, FR-024 to FR-027, FR-029) on SQLite.</summary>
public sealed class SqliteWorkflowUndoTests(SqliteJobStoreFixture fixture)
    : WorkflowUndoTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// Undo (spec 0083, FR-024 to FR-027, FR-029): a run whose method returns an error takes its steps back, the last step's
/// first, each undo a record of its own that a replay answers; an undo that fails for good stops the rest and leaves the
/// run's undo incomplete; an exception runs no undo. On a fresh database per test, the runs advancing on the test
/// support's drain with the test host's replay check unless a test starts a worker.
/// </summary>
public abstract class WorkflowUndoTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private StepScript Steps { get; } = new();

    [Fact]
    public async Task Spec0083_FR025_FR026_ARunThatReturnsAnError_RunsTheUndosLastStepFirst_EachOnce_AndEndsFailed() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var undo = tag + "-undo";
        var refused = tag + "-ship";
        Steps.On(refused, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The parcel was refused."))));
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("reserve", new WriteStep(input.Tag, 1), undo: r => new WriteStep(undo, r?.Number ?? -1));
            await run.StepAsync("notify", new ReadStep(input.Tag, 2));
            await run.StepAsync("charge", new OnceStep(input.Tag, 3), undo: r => new OnceStep(undo, r?.Number ?? -1));
            var ship = await run.StepAsync("ship", new WriteStep(refused, 4), undo: r => new ReadStep(undo, r?.Number ?? -1));
            return ship.IsSuccess ? Result.Success() : ship.Error;
        });

        var start = await StartAsync(host, tag, "order:1");
        var reports = await DrainAsync(host);

        reports.Should().ContainSingle("the undos run in the advance that got the method's error").Which.Error!.Message
            .Should().Be("The parcel was refused.");
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.UndoIncomplete.Should().BeFalse();
        run.Error!.Message.Should().Be("The parcel was refused.", "the run ends with the method's error");
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("reserve", WorkflowStepState.Succeeded), ("notify", WorkflowStepState.Succeeded),
            ("charge", WorkflowStepState.Succeeded), ("ship", WorkflowStepState.Failed),
            ("@undo:ship", WorkflowStepState.Succeeded), ("@undo:charge", WorkflowStepState.Succeeded),
            ("@undo:reserve", WorkflowStepState.Succeeded));
        run.Steps.Single(static s => s.Name == "@undo:charge").StepId.Should().Be(StepIds.Of(start.RunId, "@undo:charge"));
        Steps.CallsOf(undo).Select(static c => c.Number).Should().Equal([-1, 3, 1],
            "the last step's undo first, the failed step's made from an empty answer, each once though the test host replays");
        (await host.CountBusinessRowsAsync(undo)).Should().Be(1, "the undo of reserve committed its writes with its record");
    }

    [Fact]
    public async Task Spec0083_FR027_AnUndoThatFailsForGood_StopsTheRemainingUndos_AndTheRunsUndoIsIncomplete() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var refused = tag + "-ship";
        var undoCharge = tag + "-undo-charge";
        var undoOthers = tag + "-undo";
        Steps.On(refused, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The parcel was refused."))));
        Steps.On(undoCharge, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The refund was refused."))));
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("reserve", new ReadStep(input.Tag, 1), undo: _ => new ReadStep(undoOthers, 1));
            await run.StepAsync("charge", new ReadStep(input.Tag, 2), undo: _ => new WriteStep(undoCharge, 2));
            var ship = await run.StepAsync("ship", new ReadStep(refused, 3), undo: _ => new ReadStep(undoOthers, 3));
            return ship.IsSuccess ? Result.Success() : ship.Error;
        });

        var start = await StartAsync(host, tag, "order:2");
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.UndoIncomplete.Should().BeTrue();
        run.Advances.Should().Be(1, "an undo that failed for good is not tried again");
        run.Error!.Code.Should().Be(WorkflowErrors.UndoFailed);
        run.Error.Message.Should().Contain("'@undo:charge'").And.Contain("The refund was refused.")
            .And.Contain("The undos of 'reserve' did not run").And.Contain("The parcel was refused.");
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("reserve", WorkflowStepState.Succeeded), ("charge", WorkflowStepState.Succeeded),
            ("ship", WorkflowStepState.Failed), ("@undo:ship", WorkflowStepState.Succeeded),
            ("@undo:charge", WorkflowStepState.Failed));
        Steps.CallsOf(undoOthers).Select(static c => c.Number).Should().Equal([3], "the undo of reserve did not run");
        (await host.CountBusinessRowsAsync(undoCharge)).Should().Be(0, "the failed undo rolled back");
    }

    [Fact]
    public async Task Spec0083_FR026_FR012_AnUndoWhoseHandlerIsAJob_RunsAsThatJob_AndTheRunEndsAfterIt() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var refused = tag + "-ship";
        var undo = tag + "-undo";
        Steps.On(refused, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The parcel was refused."))));
        WorkflowScripts.On(tag, async (input, run) => {
            var ship = await run.StepAsync("ship", new ReadStep(refused, 1), undo: _ => new JobStep(undo, 7));
            return ship.IsSuccess ? Result.Success() : ship.Error;
        });

        var start = await StartAsync(host, tag, "order:3");
        var reports = await DrainAsync(host);

        reports.Select(static r => r.Job.Name).Should().Equal(
            [WorkflowTestRegistration.Scripted, WorkflowTestRegistration.StepJob, WorkflowTestRegistration.Scripted],
            "the advance enqueued the undo's job and waited, the job ran, and its end woke the run");
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.Error!.Message.Should().Be("The parcel was refused.");
        var undone = run.Steps.Should().Contain(static s => s.Name == "@undo:ship").Subject;
        undone.State.Should().Be(WorkflowStepState.Succeeded);
        var call = Steps.CallsOf(undo).Should().ContainSingle().Subject;
        call.IsJob.Should().BeTrue();
        call.JobId.Should().Be(undone.StepId).And.Be(StepIds.Of(start.RunId, "@undo:ship"));
        (await host.ValueAsync<Guid?>($"SELECT parent_id FROM elarion_jobs WHERE id = {undone.StepId}"))
            .Should().Be(start.RunId);
        (await host.CountBusinessRowsAsync(undo)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0083_FR026_ACrashInTheMiddleOfTheUndos_RunsNoRecordedUndoAgain_OnTheNodeThatTakesOver() {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps, drain: false));
        var tag = Tag();
        var refused = tag + "-ship";
        var undo = tag + "-undo";
        var gated = tag + "-gated";
        Steps.On(refused, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The parcel was refused."))));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Steps.On(gated, async call => {
            if (Interlocked.Increment(ref calls) == 1) {
                reached.TrySetResult();
                await release.Task;
            }

            return new StepValue(call.Tag, call.Number);
        });
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("reserve", new WriteStep(input.Tag, 1), undo: _ => new WriteStep(undo, 1));
            await run.StepAsync("charge", new ReadStep(input.Tag, 2), undo: _ => new OnceStep(gated, 2));
            var ship = await run.StepAsync("ship", new ReadStep(refused, 3), undo: _ => new WriteStep(undo, 3));
            return ship.IsSuccess ? Result.Success() : ship.Error;
        });
        await host.StartWorkerAsync();

        var start = await StartAsync(host, tag, "order:4");
        await reached.Task.WaitAsync(Wait.Default, Ct);
        host.Crash();
        var peer = await RunningPeerAsync(host, services => WorkflowTestRegistration.Add(services, Steps, drain: false));
        var run = await WaitForRunAsync(peer, start.RunId, static r => r.State != WorkflowRunState.Running);
        release.TrySetResult();

        run.State.Should().Be(WorkflowRunState.Failed);
        run.Advances.Should().Be(2);
        Steps.CallsOf(undo).Select(static c => c.Number).Should().Equal([3, 1],
            "the undo of ship was recorded before the crash and answered from its record on the other node");
        var cutOff = Steps.CallsOf(gated);
        cutOff.Should().HaveCount(2, "a [NoTransaction] undo that was cut off runs again");
        cutOff.Select(static c => c.JobId).Distinct().Should().ContainSingle()
            .Which.Should().Be(StepIds.Of(start.RunId, "@undo:charge"), "with the same step id in every attempt");
        (await host.CountBusinessRowsAsync(undo)).Should().Be(2, "each transactional undo committed once, with its record");
        run.Steps.Select(static s => s.Name).Should().Equal("reserve", "charge", "ship", "@undo:ship", "@undo:charge",
            "@undo:reserve");
    }

    [Fact]
    public async Task Spec0083_FR026_AnAdvanceThatBreaksOffInTheUndos_GoesOnFromTheRecordedUndos_WhenItIsTriedAgain() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var refused = tag + "-ship";
        var undo = tag + "-undo";
        var flaky = tag + "-flaky";
        Steps.On(refused, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The parcel was refused."))));
        var failures = 0;
        Steps.On(flaky, call => Interlocked.Increment(ref failures) == 1
            ? throw new InvalidOperationException("The payment service is down.")
            : Task.FromResult(Result<StepValue>.Success(new StepValue(call.Tag, call.Number))));
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("reserve", new ReadStep(input.Tag, 1), undo: _ => new WriteStep(undo, 1));
            await run.StepAsync("charge", new ReadStep(input.Tag, 2), undo: _ => new WriteStep(flaky, 2));
            var ship = await run.StepAsync("ship", new ReadStep(refused, 3), undo: _ => new WriteStep(undo, 3));
            return ship.IsSuccess ? Result.Success() : ship.Error;
        });

        var start = await StartAsync(host, tag, "order:5");
        var broken = await DrainAsync(host);

        broken.Should().ContainSingle().Which.Error!.Message.Should().Contain("The payment service is down.");
        (await host.GetAsync(start.RunId)).State.Should().Be(JobState.Waiting, "the advance is tried again as an attempt is");
        (await GetAsync(host, start.RunId))!.Steps.Select(static s => s.Name).Should().Equal(
            "reserve", "charge", "ship", "@undo:ship");

        await DueNowAsync(host, start.RunId);
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.UndoIncomplete.Should().BeFalse();
        Steps.CallsOf(undo).Select(static c => c.Number).Should().Equal([3, 1], "the recorded undo of ship ran once");
        Steps.CallsOf(flaky).Should().HaveCount(2);
        (await host.CountBusinessRowsAsync(undo)).Should().Be(2);
        (await host.CountBusinessRowsAsync(flaky)).Should().Be(1, "the attempt that threw rolled back");
    }

    [Fact]
    public async Task Spec0083_FR029_AnExceptionOfTheMethod_RunsNoUndo_AndTheAdvanceIsTriedAgain() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var undo = tag + "-undo";
        var broken = true;
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("reserve", new WriteStep(input.Tag, 1), undo: _ => new WriteStep(undo, 1));
            if (Volatile.Read(ref broken)) throw new InvalidOperationException("A bug after the first step.");
            return AppError.BusinessRule("Not today.");
        });

        var start = await StartAsync(host, tag, "bug:1");
        var reports = await DrainAsync(host);

        reports.Should().ContainSingle().Which.Error!.Message.Should().Contain("A bug after the first step.");
        (await host.GetAsync(start.RunId)).State.Should().Be(JobState.Waiting);
        (await GetAsync(host, start.RunId))!.Steps.Select(static s => s.Name).Should().Equal("reserve");
        Steps.CallsOf(undo).Should().BeEmpty("an exception is a bug, not a business failure, and takes nothing back");

        Volatile.Write(ref broken, false);
        await DueNowAsync(host, start.RunId);
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed, "the fixed method returned an error, which takes the step back");
        Steps.CallsOf(undo).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0083_FR041_AMethodThatAsksForOtherUndosOnReplay_FailsTheRunOnATestsDrain_NamingTheUndo() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var calls = 0;
        WorkflowScripts.On(tag, async (input, run) => {
            // Only the first call names an undo for reserve: the replay asks for other undo records than were recorded.
            var first = Interlocked.Increment(ref calls) == 1;
            if (first)
                await run.StepAsync("reserve", new ReadStep(input.Tag, 1), undo: _ => new ReadStep(input.Tag + "-undo", 1));
            else
                await run.StepAsync("reserve", new ReadStep(input.Tag, 1));
            await run.StepAsync("charge", new ReadStep(input.Tag, 2), undo: _ => new ReadStep(input.Tag + "-undo", 2));
            return AppError.BusinessRule("Not today.");
        });

        var start = await StartAsync(host, tag, "replay:1");
        var reports = await DrainAsync(host);

        var error = reports.Should().ContainSingle().Which.Error!;
        error.Code.Should().Be(WorkflowErrors.ReplayDiffers);
        error.Message.Should().Contain("'@undo:reserve'");
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Failed);
    }

    [Fact]
    public async Task Spec0083_FR014_AStepNamedLikeAnUndoRecord_IsRefused() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.StepAsync("@undo:reserve", new ReadStep(input.Tag));
            return Result.Success();
        });
        await StartAsync(host, tag, "mark:1");

        var report = (await DrainAsync(host)).Should().ContainSingle().Subject;

        report.Error!.Message.Should().Contain("'@undo:reserve'").And.Contain("starts with '@'");
        Steps.CallsOf(tag).Should().BeEmpty();
    }

    private Task<JobTestHost> WorkflowHostAsync() {
        return HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps));
    }

    private static async Task<WorkflowStart> StartAsync(JobTestHost host, string tag, string key) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static async Task<WorkflowRunInfo> WaitForRunAsync(JobTestHost host, Guid runId, Func<WorkflowRunInfo, bool> until) {
        WorkflowRunInfo? last = null;
        await Wait.UntilAsync(async () => (last = await GetAsync(host, runId)) is { } run && until(run), null,
            () => $"run {runId} is {last?.State} after {last?.Advances} advance(s), error {last?.Error?.Message}");
        return last!;
    }

    private static async Task<IReadOnlyList<JobAttemptReport>> DrainAsync(JobTestHost host) {
        return await host.Services.GetRequiredService<IJobTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }

    // The retry of an advance waits by the job's policy (ten seconds at first): the test makes it due at once.
    private static Task<int> DueNowAsync(JobTestHost host, Guid runId) {
        return host.ExecuteAsync(
            $"UPDATE elarion_jobs SET due_on_utc = {DateTimeOffset.UtcNow.AddMinutes(-1)} WHERE id = {runId}");
    }
}
