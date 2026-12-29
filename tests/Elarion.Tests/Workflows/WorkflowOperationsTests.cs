using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using WorkflowSets = Elarion.Workflows.ElarionPermissionSets.Workflows;

namespace Elarion.Tests.Workflows;

/// <summary>Operating workflow runs (spec 0083, FR-042 to FR-046) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowOperationsTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowOperationsTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Operating workflow runs (spec 0083, FR-042 to FR-046) on SQLite.</summary>
public sealed class SqliteWorkflowOperationsTests(SqliteJobStoreFixture fixture)
    : WorkflowOperationsTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// The operations on workflow runs (spec 0083, FR-042 to FR-046), on the real stores: each test composes the Jobs module and
/// the part of it that <c>Elarion.Workflows</c> carries, as the generated registrations do, with the host's grants, a
/// caller of a role and a recording audit trail, and calls the operations through their pipelines, so the permission and
/// the audit record are those of a host. The runs advance on the test support's drain, except where a test needs a real
/// worker: a run whose advance is under way, and a stall, which the drain turns into a failure (FR-041).
/// </summary>
public abstract partial class WorkflowOperationsTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Operator = JobOperationsTests.Operator;
    private const string Viewer = JobOperationsTests.Viewer;

    private readonly RecordingAuditTrail _trail = new();

    private StepScript Steps { get; } = new();

    // An operator looks at the runs (P2)

    [Fact]
    public async Task Spec0083_FR042_TheOperations_ExistOnlyWhenComposed_AndEachIsRefusedWithoutItsPermission() {
        var bare = await HostAsync(configure: services => {
            WorkflowTestRegistration.Add(services, Steps);
            JobOperationsTests.ComposeModule(services, _trail);
        });
        await using (var scope = bare.CreateScope()) {
            scope.Services.GetService<IHandler<ListRuns, Result<WorkflowRunPage>>>()
                .Should().BeNull("the part that carries the operations on runs is not composed");
            scope.Services.GetService<IHandler<SignalRun, Result<SignalledRun>>>().Should().BeNull();
        }

        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, WaitForApproval);
        var start = await StartAsync(host, tag, "order:1");
        await DrainAsync(host);

        Result<object>[] asClerk = [
            Untyped(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns(), "clerk")),
            Untyped(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }, "clerk")),
            Untyped(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = false }, "clerk")),
            Untyped(await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = start.RunId, Step = "x" }, "clerk")),
            Untyped(await CallAsync<AcceptRunChange, RepairedRun>(host, new AcceptRunChange { Id = start.RunId }, "clerk")),
            Untyped(await CallAsync<SignalRun, SignalledRun>(host, Approve(start.RunId), "clerk"))
        ];
        Result<object>[] asViewer = [
            Untyped(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = false }, Viewer)),
            Untyped(await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = start.RunId, Step = "x" }, Viewer)),
            Untyped(await CallAsync<AcceptRunChange, RepairedRun>(host, new AcceptRunChange { Id = start.RunId }, Viewer)),
            Untyped(await CallAsync<SignalRun, SignalledRun>(host, Approve(start.RunId), Viewer))
        ];
        var listed = await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns(), Viewer);
        var read = await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }, Viewer);

        asClerk.Should().OnlyContain(static r => !r.IsSuccess && r.Error.Kind == ErrorKind.Forbidden,
            "no role holds a permission of the operations until the host grants it");
        asViewer.Should().OnlyContain(static r => !r.IsSuccess && r.Error.Kind == ErrorKind.Forbidden,
            "the set read holds only the operations that change nothing");
        listed.IsSuccess.Should().BeTrue();
        read.IsSuccess.Should().BeTrue();
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Running, "nothing changed the run");
        (await SignalsOfAsync(host, start.RunId)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0083_FR042_TheList_FiltersByWorkflowStateAndKey_NewestFirst_AndTakesTheStalledRunsAlone() {
        var host = await OperationsHostAsync();
        var waits = Tag();
        var succeeds = Tag();
        var fails = Tag();
        WorkflowScripts.On(waits, WaitForApproval);
        WorkflowScripts.On(succeeds, static async (input, run) => {
            var step = await run.StepAsync("only", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });
        WorkflowScripts.On(fails, static (_, _) => ValueTask.FromResult<Result>(AppError.Internal("Decided to stop.")));
        var running = await StartAsync(host, waits, "order:1");
        var stalled = await StartAsync(host, waits, "order:2");
        var succeeded = await StartAsync(host, succeeds, "order:3");
        var failed = await StartAsync(host, fails, "order:4");
        await DrainAsync(host);
        // As an advance of a build whose code no longer fits leaves the run (FR-030).
        await host.ExecuteAsync(
            $"""
             UPDATE elarion_workflow_runs SET stalled_on_utc = {DateTimeOffset.UtcNow}, stall_reason = {"steps differ"},
                 stall_position = 1
             WHERE id = {stalled.RunId}
             """);

        var all = await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns()));
        var first = await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns { Size = 3 }));
        var second = await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host,
            new ListRuns { Size = 3, After = first.EndCursor }));

        // Newest first by id, which a start mints; two runs started in one millisecond are in no promised order.
        all.Items.Select(static r => r.Id).Should().BeEquivalentTo([failed.RunId, succeeded.RunId, stalled.RunId, running.RunId]);
        for (var i = 1; i < all.Items.Count; i++)
            (await host.ValueAsync<long>(
                    $"SELECT count(*) FROM elarion_workflow_runs WHERE id = {all.Items[i - 1].Id} AND id > {all.Items[i].Id}"))
                .Should().Be(1, "the store orders the runs by id, newest first");
        first.HasNext.Should().BeTrue();
        first.Items.Concat(second.Items).Select(static r => r.Id).Should().Equal(all.Items.Select(static r => r.Id));
        (await IdsAsync(host, new WorkflowRunFilter { State = WorkflowRunState.Stalled })).Should().Equal(stalled.RunId);
        (await IdsAsync(host, new WorkflowRunFilter { State = WorkflowRunState.Running })).Should().Equal(running.RunId);
        (await IdsAsync(host, new WorkflowRunFilter { State = WorkflowRunState.Succeeded })).Should().Equal(succeeded.RunId);
        (await IdsAsync(host, new WorkflowRunFilter { State = WorkflowRunState.Failed })).Should().Equal(failed.RunId);
        (await IdsAsync(host, new WorkflowRunFilter { Key = "order:2" })).Should().Equal(stalled.RunId);
        (await IdsAsync(host, new WorkflowRunFilter { Workflow = WorkflowTestRegistration.Scripted })).Should().HaveCount(4);
        (await IdsAsync(host, new WorkflowRunFilter { Workflow = WorkflowTestRegistration.Renamed })).Should().BeEmpty();
        var listing = all.Items.Single(r => r.Id == running.RunId);
        listing.State.Should().Be(WorkflowRunState.Running);
        listing.WaitsFor!.Kind.Should().Be(WorkflowWaitKind.Signal);
        listing.WaitsFor.Signal.Should().Be("approval");
        listing.WaitsFor.Record.Should().Be("@signal:approval#1");
        listing.WaitsFor.Until.Should().NotBeNull("the wait has a timeout");
        (await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = running.RunId })))
            .DueAt.Should().Be(listing.WaitsFor.Until, "the run's next advance is the wait's timeout");
        all.Items.Single(r => r.Id == stalled.RunId).State.Should().Be(WorkflowRunState.Stalled);
        all.Items.Single(r => r.Id == succeeded.RunId).WaitsFor.Should().BeNull();
        var malformed = await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns { After = "not-a-cursor" });
        malformed.Error.Code.Should().Be(WorkflowOperationErrors.MalformedCursor);
    }

    [Fact]
    public async Task Spec0083_FR043_Get_AnswersTheStepsInOrder_TheWaitAndUntilWhen_FromTheRows_WithoutRunningCode() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var first = await run.StepAsync("first", new ReadStep(input.Tag, 7));
            if (!first.IsSuccess) return first.Error;
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "order:1");
        await DrainAsync(host);
        // The workflow's code no longer runs at all: the read must not need it.
        WorkflowScripts.On(tag, static (_, _) => throw new InvalidOperationException("The workflow's code ran."));

        var details = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }));
        var missing = await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = Guid.CreateVersion7() });

        details.Run.Id.Should().Be(start.RunId);
        details.Run.Key.Should().Be("order:1");
        details.Run.State.Should().Be(WorkflowRunState.Running);
        details.Input.GetRawText().Should().Contain(tag, "the input as the run stores it");
        details.Steps.Select(static s => (s.Name, s.Kind, s.State)).Should().Equal(
            ("first", WorkflowRecordKind.Step, WorkflowStepState.Succeeded),
            ("@signal:approval#1", WorkflowRecordKind.Signal, WorkflowStepState.Waiting));
        details.Steps.Select(static s => s.Position).Should().Equal(1, 2);
        details.Steps[0].StepId.Should().Be(StepIds.Of(start.RunId, "first"));
        details.Steps[0].Answer!.Value.GetProperty("number").GetInt32().Should().Be(7);
        details.Steps[0].Until.Should().BeNull();
        details.Steps[1].Until.Should().NotBeNull();
        details.Run.WaitsFor!.Kind.Should().Be(WorkflowWaitKind.Signal);
        details.Run.WaitsFor.Until.Should().Be(details.Steps[1].Until);
        details.Stall.Should().BeNull();
        details.CancelRequested.Should().BeFalse();
        missing.Error.Code.Should().Be(WorkflowOperationErrors.NotFound);
        Steps.CallsOf(tag).Should().ContainSingle("the read ran no step");
    }

    [Fact]
    public async Task Spec0083_FR043_Get_AnswersAStalledRunsReason_AndTheJobAStepWaitsFor() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        // One advance: the run waits for its step's job, which has not run.
        await host.AdvanceRunsAsync();

        var waiting = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }));
        await host.ExecuteAsync(
            $"""
             UPDATE elarion_workflow_runs SET stalled_on_utc = {DateTimeOffset.UtcNow},
                 stall_reason = {"The run recorded 'mail', and the code asked for 'post'."}, stall_position = 1
             WHERE id = {start.RunId}
             """);
        var stalled = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }));

        waiting.Run.WaitsFor!.Kind.Should().Be(WorkflowWaitKind.Job);
        waiting.Run.WaitsFor.JobId.Should().Be(StepIds.Of(start.RunId, "mail"), "the step runs as the job of its id");
        waiting.Run.WaitsFor.Record.Should().Be("mail");
        waiting.Steps.Should().ContainSingle().Which.State.Should().Be(WorkflowStepState.Waiting);
        stalled.Run.State.Should().Be(WorkflowRunState.Stalled);
        stalled.Run.StalledAt.Should().NotBeNull();
        stalled.Stall!.Reason.Should().Contain("'mail'").And.Contain("'post'");
    }

    // An operator repairs a run (P2)

    [Fact]
    public async Task Spec0083_FR042_Cancel_ThroughTheOperation_EndsTheRun_AndAnswersTheOutcome() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, WaitForApproval);
        var start = await StartAsync(host, tag, "order:1");
        await DrainAsync(host);

        var cancelled = await OkAsync(await CallAsync<CancelRun, CancelledRun>(host,
            new CancelRun { Id = start.RunId, Undo = false }));
        var again = await OkAsync(await CallAsync<CancelRun, CancelledRun>(host,
            new CancelRun { Id = start.RunId, Undo = true }));

        cancelled.Outcome.Should().Be(WorkflowCancelOutcome.Cancelled);
        again.Outcome.Should().Be(WorkflowCancelOutcome.AlreadyEnded);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Cancelled);
    }

    [Fact]
    public async Task Spec0083_FR044_RetryFrom_AFailedRunsStep_GoesOn_AndTheEarlierStepsDoNotRunAgain() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        var charges = 0;
        Steps.On(tag + "-charge", call => Task.FromResult(Interlocked.Increment(ref charges) <= 1
            ? Result<StepValue>.Failure(AppError.BusinessRule("The card was declined."))
            : Result<StepValue>.Success(new StepValue(call.Tag, 1))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var prepared = await run.StepAsync("prepare", new ReadStep(input.Tag, 1));
            if (!prepared.IsSuccess) return prepared.Error;
            var charged = await run.StepAsync("charge", new ReadStep(input.Tag + "-charge", 2));
            if (!charged.IsSuccess) return charged.Error;
            var shipped = await run.StepAsync("ship", new ReadStep(input.Tag + "-ship", 3));
            return shipped.IsSuccess ? Result.Success() : shipped.Error;
        });
        var start = await StartAsync(host, tag, "order:1");
        await DrainAsync(host);
        var failed = await GetAsync(host, start.RunId);
        failed!.State.Should().Be(WorkflowRunState.Failed);
        failed.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("prepare", WorkflowStepState.Succeeded), ("charge", WorkflowStepState.Failed));
        Steps.CallsOf(tag + "-charge").Should().ContainSingle();

        var retried = await OkAsync(await CallAsync<RetryRunFrom, RepairedRun>(host,
            new RetryRunFrom { Id = start.RunId, Step = "charge" }));
        var reopened = await GetAsync(host, start.RunId);
        await DrainAsync(host);

        retried.From.Should().Be("charge");
        retried.Deleted.Should().Equal("charge");
        retried.Reopened.Should().BeTrue();
        reopened!.State.Should().Be(WorkflowRunState.Running, "the failed run goes on");
        reopened.EndedAt.Should().BeNull();
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Error.Should().BeNull();
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(("prepare", WorkflowStepState.Succeeded),
            ("charge", WorkflowStepState.Succeeded), ("ship", WorkflowStepState.Succeeded));
        Steps.CallsOf(tag).Should().ContainSingle("the step before the one named ran once");
        Steps.CallsOf(tag + "-charge").Should().HaveCount(2, "the named step ran again");
        Steps.CallsOf(tag + "-ship").Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0083_FR044_RetryFrom_IsRefused_ForAStepTheRunDoesNotHave_ASucceededRun_AndAnUnknownRun() {
        var host = await OperationsHostAsync();
        var waits = Tag();
        var succeeds = Tag();
        WorkflowScripts.On(waits, WaitForApproval);
        WorkflowScripts.On(succeeds, static async (input, run) => {
            var step = await run.StepAsync("only", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });
        var open = await StartAsync(host, waits, "order:1");
        var done = await StartAsync(host, succeeds, "order:2");
        await DrainAsync(host);
        var before = await GetAsync(host, open.RunId);

        var noStep = await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = open.RunId, Step = "charge" });
        var succeeded = await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = done.RunId, Step = "only" });
        var unknown = await CallAsync<RetryRunFrom, RepairedRun>(host,
            new RetryRunFrom { Id = Guid.CreateVersion7(), Step = "only" });

        noStep.Error.Code.Should().Be(WorkflowOperationErrors.StepNotFound);
        noStep.Error.Kind.Should().Be(ErrorKind.NotFound);
        noStep.Error.Message.Should().Contain("'charge'").And.Contain("'@signal:approval#1'");
        succeeded.Error.Code.Should().Be(WorkflowOperationErrors.NotRetryable);
        unknown.Error.Code.Should().Be(WorkflowOperationErrors.NotFound);
        (await GetAsync(host, open.RunId)).Should().BeEquivalentTo(before, "a refusal changes nothing");
        (await GetAsync(host, done.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR044_RetryFrom_ACancelledRun_KeepsNoStepWhoseUndoRan_AndFromItsFirstStepGoesOn() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, Deploy(tag, "backup", "deploy"));
        var start = await StartAsync(host, tag, "stack:7");
        await DrainAsync(host);
        (await OkAsync(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = true })))
            .Outcome.Should().Be(WorkflowCancelOutcome.Undoing);
        await DrainAsync(host);
        var cancelled = await GetAsync(host, start.RunId);
        cancelled!.State.Should().Be(WorkflowRunState.Cancelled);
        cancelled.Steps.Select(static s => s.Name).Should().Equal(
            "backup", "deploy", "@signal:approval#1", "@undo:deploy", "@undo:backup");

        var keepsUndone = await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = start.RunId, Step = "deploy" });
        var fromFirst = await OkAsync(await CallAsync<RetryRunFrom, RepairedRun>(host,
            new RetryRunFrom { Id = start.RunId, Step = "backup" }));
        await DrainAsync(host);

        keepsUndone.Error.Code.Should().Be(WorkflowOperationErrors.StepUndone);
        keepsUndone.Error.Message.Should().Contain("'backup'");
        fromFirst.Deleted.Should().HaveCount(5);
        fromFirst.Reopened.Should().BeTrue();
        var again = await GetAsync(host, start.RunId);
        again!.State.Should().Be(WorkflowRunState.Running, "the run went on with its steps, not its cancel");
        again.Steps.Select(static s => s.Name).Should().Equal("backup", "deploy", "@signal:approval#1");
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2, 1, 2], "both steps ran again");
    }

    [Fact]
    public async Task Spec0083_FR044_RetryFrom_OverAStepWhoseJobHasNotEnded_IsRefused_AndChangesNothing() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        // One advance: the run waits for its step's job, which has not run.
        await host.AdvanceRunsAsync();
        var stepJob = StepIds.Of(start.RunId, "mail");

        var waiting = await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = start.RunId, Step = "mail" });
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET state = {"running"} WHERE id = {stepJob}");
        var running = await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = start.RunId, Step = "mail" });
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET state = {"waiting"} WHERE id = {stepJob}");

        waiting.Error.Code.Should().Be(WorkflowOperationErrors.StepJobOpen);
        waiting.Error.Kind.Should().Be(ErrorKind.Conflict);
        waiting.Error.Message.Should().Contain("'mail'").And.Contain(stepJob.ToString());
        running.Error.Code.Should().Be(WorkflowOperationErrors.StepJobOpen);
        (await GetAsync(host, start.RunId))!.Steps.Should().ContainSingle().Which.State.Should().Be(WorkflowStepState.Waiting);
        (await host.GetAsync(stepJob)).State.Should().Be(JobState.Waiting, "the step's job was left as it was");
        await DrainAsync(host);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR012_AStepsJob_ShowsItsRun_InJobsListAndJobsGet() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        await DrainAsync(host);
        var stepJob = StepIds.Of(start.RunId, "mail");

        var listed = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs()));
        var got = await OkAsync(await CallAsync<GetJob, JobDetails>(host, new GetJob { Id = stepJob }));

        listed.Items.Single(j => j.Id == stepJob).Parent.Should().Be(new JobParent("workflows.runs", start.RunId));
        listed.Items.Should().ContainSingle("a run is no job");
        got.Job.Parent!.Id.Should().Be(start.RunId);
        (await host.GetAsync(stepJob)).Parent!.Id.Should().Be(start.RunId, "IJobs answers it too");
    }

    [Fact]
    public async Task Spec0165_FR021_TheFailedJobOfAStepTheRunHasRecorded_IsNotRetried_AndTheAnswerNamesTheRun() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        Steps.On(tag, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Conflict("The card was declined."))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        await DrainAsync(host);
        var stepJob = StepIds.Of(start.RunId, "mail");
        var failed = await host.GetAsync(stepJob);

        var one = await OkAsync(await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = stepJob }));
        var many = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host,
            new RetryJobs { Filter = new JobFilter { State = JobState.Failed } }));

        failed.State.Should().Be(JobState.Failed);
        one.Should().Be(new RetriedJob {
            Outcome = JobRetryOutcome.RecordedByParent, Parent = new JobParent("workflows.runs", start.RunId)
        });
        many.Should().Be(new RetriedJobs {
            Retried = 0, NotRetryable = 0, NewerWaits = 0, RecordedByParent = 1, NotFound = 0, Matched = 1, More = false
        });
        (await host.GetAsync(stepJob)).Should().Be(failed);
        Steps.CallsOf(tag).Should().ContainSingle("the handler did not run again for an answer nobody reads");

        // Once the run is deleted nothing keeps the job back: it is the only way left to do its work.
        await host.ExecuteAsync($"DELETE FROM elarion_workflow_runs WHERE id = {start.RunId}");
        (await OkAsync(await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = stepJob }))).Outcome.Should().Be(JobRetryOutcome.Waiting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0165_FR028_AStepsJobANodeOfAnEarlierBuildEnqueued_IsTheRuns(bool succeeds) {
        var host = await OperationsHostAsync();
        var tag = Tag();
        if (!succeeds) Steps.On(tag, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Conflict("The card was declined."))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        // One advance: the run waits for its step's job, which has not run.
        await host.AdvanceRunsAsync();
        var stepJob = StepIds.Of(start.RunId, "mail");
        // Such a node writes the parent's id and does not know the column of its resource.
        (await host.ExecuteAsync($"UPDATE elarion_jobs SET parent_resource = NULL WHERE id = {stepJob}")).Should().Be(1);

        await DrainAsync(host);

        (await GetAsync(host, start.RunId))!.State.Should().Be(succeeds ? WorkflowRunState.Succeeded : WorkflowRunState.Failed,
            "the run is told of the end of its job");
        (await host.GetAsync(stepJob)).Parent.Should().Be(new JobParent("workflows.runs", start.RunId));
        if (!succeeds)
            (await OkAsync(await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = stepJob }))).Outcome
                .Should().Be(JobRetryOutcome.RecordedByParent);
    }

    [Fact]
    public async Task Spec0165_FR021_TheJobOfAStep_ThatEndedAfterItsRun_IsNotRetried() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        Steps.On(tag, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Conflict("The mailbox is gone."))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        await host.AdvanceRunsAsync();
        var stepJob = StepIds.Of(start.RunId, "mail");
        // The run is cancelled while the job runs, so the job ends after it and the run records nothing more.
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET state = {"running"} WHERE id = {stepJob}");
        await OkAsync(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = false }));
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET state = {"waiting"} WHERE id = {stepJob}");
        await DrainAsync(host);
        var ended = await host.GetAsync(stepJob);

        var retried = await OkAsync(await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = stepJob }));
        await DrainAsync(host);

        ended.State.Should().Be(JobState.Cancelled, "it failed after it was asked to stop");
        (await GetAsync(host, start.RunId))!.Steps.Should().ContainSingle().Which.State.Should().Be(WorkflowStepState.Waiting);
        retried.Should().Be(new RetriedJob {
            Outcome = JobRetryOutcome.RecordedByParent, Parent = new JobParent("workflows.runs", start.RunId)
        });
        Steps.CallsOf(tag).Should().ContainSingle("nobody would read the answer of a second call");
    }

    [Fact]
    public async Task Spec0082_FR007_TheJobOfAStep_IsListedByItsAge_AsEveryJob() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            foreach (var step in (string[])["one", "two", "three", "four"])
                if (await run.StepAsync(step, new OnceJobStep(input.Tag)) is { IsSuccess: false } failed) return failed.Error;
            return Result.Success();
        });
        var before = await host.EnqueueAsync(new Elarion.Tests.Jobs.PlainJob(Tag()));
        await Task.Delay(5, Ct);
        await StartAsync(host, tag, "mail:1");
        await DrainAsync(host);
        await Task.Delay(5, Ct);
        var after = await host.EnqueueAsync(new Elarion.Tests.Jobs.PlainJob(Tag()));

        var listed = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs()));

        listed.Items.Should().HaveCount(6);
        listed.Items[0].Id.Should().Be(after.Id, "it is the newest");
        listed.Items[^1].Id.Should().Be(before.Id, "it is the oldest");
    }

    [Fact]
    public async Task Spec0083_FR046_ATransactionalStepThatRollsBack_TellsNoEnd_AndItsRetrysSuccessTellsOne() {
        var publisher = new WorkflowEventRecorder();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var host = await OperationsHostAsync(configure: services => {
            services.AddSingleton<IClientEventPublisher>(publisher);
            services.AddSingleton<TimeProvider>(clock);
        });
        var tag = Tag();
        var calls = 0;
        // The handler writes its business row in the step's transaction, then fails the first time: the row and the
        // step roll back, and the advance is tried again later.
        Steps.On(tag, call => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? Result<StepValue>.Failure(AppError.Internal("The ledger is busy."))
            : Result<StepValue>.Success(new StepValue(call.Tag, 1))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var booked = await run.StepAsync("book", new WriteStep(input.Tag, 1));
            return booked.IsSuccess ? Result.Success() : booked.Error;
        });
        var start = await StartAsync(host, tag, "book:1");

        var feed = host.Services.GetRequiredService<WorkflowChangeFeed>();
        await DrainAsync(host);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0, "the failed step rolled back");
        (await GetAsync(host, start.RunId))!.Steps.Should().BeEmpty();
        // The feed's window passes on the application's clock; its send publishes everything the window held.
        clock.Advance(TimeSpan.FromSeconds(1));
        var started = await ForAsync(publisher, start.RunId, static e => e is { Step: not null, State: null });
        await feed.Sending;
        publisher.Of(start.RunId).Should().NotContain(static p => p.Event.State != null, "a rollback announces no end");

        // The advance's retry is due later.
        clock.Advance(TimeSpan.FromHours(1));
        await DrainAsync(host);
        clock.Advance(TimeSpan.FromSeconds(1));
        var ended = await ForAsync(publisher, start.RunId, static e => e.State == WorkflowStepState.Succeeded);

        started.Event.Step.Should().Be("book");
        ended.Event.Step.Should().Be("book");
        calls.Should().Be(2);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        publisher.Of(start.RunId).Where(static p => p.Event.State != null).Select(static p => p.Event.State)
            .Should().OnlyContain(static s => s == WorkflowStepState.Succeeded, "only the committed record's end is told");
    }

    [Fact]
    public async Task Spec0083_FR044_RetryFrom_WhileAnAdvanceRuns_IsRefused_AndTheAdvanceGoesOn() {
        var host = await HostAsync(configure: services => {
            WorkflowTestRegistration.Add(services, Steps, drain: false);
            Compose(services);
        });
        var tag = Tag();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Steps.On(tag + "-slow", async call => {
            await gate.Task;
            return Result<StepValue>.Success(new StepValue(call.Tag, 2));
        });
        WorkflowScripts.On(tag, static async (input, run) => {
            var first = await run.StepAsync("first", new ReadStep(input.Tag, 1));
            if (!first.IsSuccess) return first.Error;
            var slow = await run.StepAsync("slow", new ReadStep(input.Tag + "-slow"));
            return slow.IsSuccess ? Result.Success() : slow.Error;
        });
        await host.StartWorkerAsync();
        var start = await StartAsync(host, tag, "order:1");
        // The advance is inside its second step, its first recorded.
        await Wait.UntilAsync(() => Steps.CallsOf(tag + "-slow").Count == 1);

        var refused = await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = start.RunId, Step = "first" });
        gate.SetResult();
        await WaitForRunAsync(host, start.RunId, static r => r.State == WorkflowRunState.Succeeded);

        refused.Error.Code.Should().Be(WorkflowOperationErrors.Advancing);
        refused.Error.Kind.Should().Be(ErrorKind.Conflict);
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Select(static s => s.Name).Should().Equal("first", "slow");
        Steps.CallsOf(tag).Should().ContainSingle("the refused repair deleted nothing the advance had recorded");
    }

    [Fact]
    public async Task Spec0083_FR044_AcceptChange_OnAStalledRun_GoesOnFromTheFirstStepThatDoesNotFit() {
        var tag = Tag();
        WorkflowScripts.On(tag + "@v1", Deploy(tag, "backup", "deploy"));
        WorkflowScripts.On(tag + "@v2", Deploy(tag, "backup", "check", "deploy"));
        var v1 = await NodeAsync("v1");
        var start = await StartAsync(v1, tag, "stack:7");
        await WaitForRunAsync(v1, start.RunId, static r => r.Steps.Count == 3);
        await v1.StopWorkerAsync();
        var v2 = await NodeAsync("v2", v1);
        await v1.MakeDueAsync(start.RunId);
        await WaitForRunAsync(v2, start.RunId, static r => r.State == WorkflowRunState.Stalled);

        var accepted = await OkAsync(await CallAsync<AcceptRunChange, RepairedRun>(v2,
            new AcceptRunChange { Id = start.RunId }));
        var goneOn = await WaitForRunAsync(v2, start.RunId,
            static r => r.State == WorkflowRunState.Running && r.Steps.Count == 4);
        var signalled = await OkAsync(await CallAsync<SignalRun, SignalledRun>(v2, new SignalRun {
            Workflow = WorkflowTestRegistration.Scripted, Key = "stack:7", Signal = "approval",
            Value = Json("""{"granted":true}""")
        }));
        var ended = await WaitForRunAsync(v2, start.RunId, static r => r.State != WorkflowRunState.Running);

        accepted.From.Should().Be("deploy", "the recorded step where the new code asked for another");
        accepted.Deleted.Should().Equal("deploy", "@signal:approval#1");
        accepted.Reopened.Should().BeFalse("a stalled run is open");
        goneOn.StallReason.Should().BeNull();
        goneOn.Steps.Select(static s => s.Name).Should().Equal("backup", "check", "deploy", "@signal:approval#1");
        signalled.Outcome.Should().Be(WorkflowSignalOutcome.Accepted);
        ended.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2, 2, 3],
            "backup ran once; the new build ran check and deploy from the place that did not fit");
        Steps.CallsOf(tag + "-undo").Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0083_FR044_AcceptChange_OnARunThatIsNotStalled_IsRefused() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, WaitForApproval);
        var start = await StartAsync(host, tag, "order:1");
        await DrainAsync(host);

        var refused = await CallAsync<AcceptRunChange, RepairedRun>(host, new AcceptRunChange { Id = start.RunId });
        var unknown = await CallAsync<AcceptRunChange, RepairedRun>(host, new AcceptRunChange { Id = Guid.CreateVersion7() });

        refused.Error.Code.Should().Be(WorkflowOperationErrors.NotStalled);
        refused.Error.Kind.Should().Be(ErrorKind.Conflict);
        unknown.Error.Code.Should().Be(WorkflowOperationErrors.NotFound);
        (await GetAsync(host, start.RunId))!.Steps.Should().ContainSingle("a refusal deleted nothing");
    }

    [Fact]
    public async Task Spec0083_FR042_Signal_ThroughTheOperation_ByIdOrByKey_ReadsTheValueAsTheSignalsType() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var approval = await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            var after = await run.StepAsync("after", new ReadStep(input.Tag, approval is { Granted: true } ? 1 : 0));
            return after.IsSuccess ? Result.Success() : after.Error;
        });
        var byId = await StartAsync(host, tag, "order:1");
        var byKey = await StartAsync(host, tag, "order:2");
        await DrainAsync(host);

        var sentById = await OkAsync(await CallAsync<SignalRun, SignalledRun>(host, new SignalRun {
            Id = byId.RunId, Signal = "approval", Value = Json("""{"granted":true,"by":"ops"}""")
        }));
        var sentByKey = await OkAsync(await CallAsync<SignalRun, SignalledRun>(host, new SignalRun {
            Workflow = WorkflowTestRegistration.Scripted, Key = "order:2", Signal = "approval",
            Value = Json("""{"granted":false}""")
        }));
        await DrainAsync(host);

        sentById.Outcome.Should().Be(WorkflowSignalOutcome.Accepted);
        sentByKey.Outcome.Should().Be(WorkflowSignalOutcome.Accepted);
        (await GetAsync(host, byId.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        (await GetAsync(host, byKey.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(tag).Select(static c => c.Number).Should().BeEquivalentTo([1, 0],
            "each run read the value the operation sent");
        var details = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = byId.RunId }));
        details.Steps[0].Answer!.Value.GetProperty("by").GetString().Should().Be("ops", "the signal's value is its answer");
    }

    [Fact]
    public async Task Spec0083_FR042_Signal_ThatDoesNotRead_OrNamesNoSignal_IsRefused_AndKeepsNothing() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, WaitForApproval);
        var start = await StartAsync(host, tag, "order:1");
        await DrainAsync(host);

        var unreadable = await CallAsync<SignalRun, SignalledRun>(host,
            new SignalRun { Id = start.RunId, Signal = "approval", Value = Json("[1, 2]") });
        var asNull = await CallAsync<SignalRun, SignalledRun>(host,
            new SignalRun { Id = start.RunId, Signal = "approval", Value = Json("null") });
        var wrongType = await CallAsync<SignalRun, SignalledRun>(host,
            new SignalRun { Id = start.RunId, Signal = "approval", Value = Json("""{"granted":"maybe"}""") });
        var missingMember = await CallAsync<SignalRun, SignalledRun>(host,
            new SignalRun { Id = start.RunId, Signal = "approval", Value = Json("""{"by":"ops"}""") });
        var noSignal = await CallAsync<SignalRun, SignalledRun>(host,
            new SignalRun { Id = start.RunId, Signal = "payment", Value = Json("""{"granted":true}""") });
        var both = await CallAsync<SignalRun, SignalledRun>(host, new SignalRun {
            Id = start.RunId, Workflow = WorkflowTestRegistration.Scripted, Key = "order:1", Signal = "approval",
            Value = Json("""{"granted":true}""")
        });
        var unknown = await CallAsync<SignalRun, SignalledRun>(host, Approve(Guid.CreateVersion7()));

        unreadable.Error.Code.Should().Be(WorkflowOperationErrors.SignalUnreadable);
        unreadable.Error.Message.Should().Contain("'approval'");
        Members(unreadable).Should().Equal("value");
        asNull.Error.Code.Should().Be(WorkflowOperationErrors.SignalUnreadable);
        Members(asNull).Should().Equal("value");
        wrongType.Error.Code.Should().Be(WorkflowOperationErrors.SignalUnreadable);
        Members(wrongType).Should().Equal("value.granted");
        wrongType.Error.ToString().Should().NotContain("maybe", "the refusal repeats nothing of the value");
        Members(missingMember).Should().Equal("value.granted");
        noSignal.Error.Code.Should().Be(WorkflowOperationErrors.SignalNotFound);
        noSignal.Error.Message.Should().Contain("'payment'").And.Contain("'approval'").And.Contain("'veto'");
        both.Error.Code.Should().Be(WorkflowOperationErrors.InvalidRequest);
        unknown.Error.Code.Should().Be(WorkflowOperationErrors.NotFound);
        (await SignalsOfAsync(host, start.RunId)).Should().Be(0, "nothing was kept for the run");
    }

    private static IEnumerable<string> Members<T>(Result<T> refused) {
        return refused.Error.Data.Should().BeOfType<ValidationErrorData>().Which.FieldErrors!.Keys;
    }

    [Fact]
    public async Task Spec0083_FR045_EveryOperationThatChangesARun_IsAudited_WithTheRunAndWhatItDid() {
        var host = await OperationsHostAsync();
        var waits = Tag();
        var fails = Tag();
        WorkflowScripts.On(waits, WaitForApproval);
        WorkflowScripts.On(fails, static async (input, run) => {
            var step = await run.StepAsync("charge", new ReadStep(input.Tag));
            return step.IsSuccess ? AppError.Internal("Decided to stop.") : step.Error;
        });
        var signalled = await StartAsync(host, waits, "order:1");
        var cancelled = await StartAsync(host, waits, "order:2");
        var failed = await StartAsync(host, fails, "order:3");
        await DrainAsync(host);

        await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns()));
        await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = signalled.RunId }));
        await OkAsync(await CallAsync<SignalRun, SignalledRun>(host, Approve(signalled.RunId)));
        await OkAsync(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = cancelled.RunId, Undo = true }));
        await OkAsync(await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = failed.RunId, Step = "charge" }));
        var refused = await CallAsync<AcceptRunChange, RepairedRun>(host, new AcceptRunChange { Id = signalled.RunId });

        refused.IsSuccess.Should().BeFalse();
        _trail.Records.Should().HaveCount(4, "an operation that changes nothing is not recorded");
        var signal = _trail.Records.Single(static r => r.Action == WorkflowsModule.SignalRun);
        signal.Outcome.Should().Be(AuditOutcome.Succeeded);
        signal.ResourceId.Should().Be(signalled.RunId.ToString());
        signal.UserId.Should().Be("op-1");
        signal.Details.Should().Contain("signal", "approval").And.Contain("outcome", "Accepted");
        signal.Details.Values.Should().NotContain(static v => v.Contains("granted"), "the value is not recorded");
        var cancel = _trail.Records.Single(static r => r.Action == WorkflowsModule.CancelRun);
        cancel.ResourceId.Should().Be(cancelled.RunId.ToString());
        cancel.Details.Should().Contain("undo", "true").And.Contain("outcome", nameof(WorkflowCancelOutcome.Undoing));
        var retry = _trail.Records.Single(static r => r.Action == WorkflowsModule.RetryRunFrom);
        retry.ResourceId.Should().Be(failed.RunId.ToString());
        retry.Details.Should().Contain("step", "charge").And.Contain("deleted", "1").And.Contain("reopened", "true");
        var accept = _trail.Records.Single(static r => r.Action == WorkflowsModule.AcceptRunChange);
        accept.Outcome.Should().Be(AuditOutcome.Failed, "the refusal is recorded");
        accept.ResourceId.Should().Be(signalled.RunId.ToString());
    }

    // A page follows a run (P3)

    [Fact]
    public async Task Spec0083_FR046_AStepThatStartsAndEnds_IsToldToItsTenant_WithoutTheRequestTheAnswerOrTheKey() {
        var publisher = new WorkflowEventRecorder();
        var host = await OperationsHostAsync(tenants: true, configure: services =>
            services.AddSingleton<IClientEventPublisher>(publisher));
        var tag = Tag();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Steps.On(tag, async call => {
            await gate.Task;
            return Result<StepValue>.Success(new StepValue(call.Tag, 1, "secret-answer"));
        });
        WorkflowScripts.On(tag, static async (input, run) => {
            var charged = await run.StepAsync("charge", new ReadStep(input.Tag, 1));
            return charged.IsSuccess ? Result.Success() : charged.Error;
        });
        var start = await StartAsync(host, tag, "secret-key:1", tenant: "acme");

        var drain = DrainAsync(host);
        var started = await ForAsync(publisher, start.RunId, static e => e is { Step: not null, State: null });
        gate.SetResult();
        await drain;
        var ended = await ForAsync(publisher, start.RunId, static e => e.State == WorkflowStepState.Succeeded);

        started.Event.Step.Should().Be("charge");
        started.Event.Position.Should().Be(1);
        started.Event.Workflow.Should().Be(WorkflowTestRegistration.Scripted);
        started.Scope.Should().Be(ClientEventScope.Tenant("acme"));
        ended.Event.Step.Should().Be("charge");
        publisher.Of(start.RunId).Select(static p => p.Scope).Distinct().Should()
            .BeEquivalentTo([ClientEventScope.Tenant("acme"), ClientEventScope.NoTenant],
                "the run's tenant, and the subscribers in no tenant of a store the tenants share");
        foreach (var (@event, _) in publisher.Of(start.RunId)) {
            var json = JsonSerializer.Serialize(@event, WorkflowEventsJson.Options);
            json.Should().NotContain("secret").And.NotContain(tag, "no request, answer, input or key");
        }

        typeof(WorkflowChanged).GetProperties().Select(static p => p.Name).Should().BeEquivalentTo(
            nameof(WorkflowChanged.RunId), nameof(WorkflowChanged.Workflow), nameof(WorkflowChanged.Step),
            nameof(WorkflowChanged.Position), nameof(WorkflowChanged.State), nameof(WorkflowChanged.RunState),
            nameof(WorkflowChanged.ReadAgain));
        (await GetAsync(host, start.RunId, "acme"))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    // What the tests compose and call

    private static ValueTask<Result> WaitForApproval(ScriptInput input, IWorkflowRun run) {
        return WaitAsync(run);

        static async ValueTask<Result> WaitAsync(IWorkflowRun run) {
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        }
    }

    // The method of one version: a step per name, each with an undo, then a wait for the approval and a last step.
    private static Func<ScriptInput, IWorkflowRun, ValueTask<Result>> Deploy(string tag, params string[] steps) {
        return async (_, run) => {
            for (var i = 0; i < steps.Length; i++) {
                var step = await run.StepAsync(steps[i], new WriteStep(tag, i + 1),
                    undo: r => new ReadStep(tag + "-undo", r?.Number ?? -1));
                if (!step.IsSuccess) return step.Error;
            }

            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(30));
            var finish = await run.StepAsync("finish", new ReadStep(tag + "-finish"));
            return finish.IsSuccess ? Result.Success() : finish.Error;
        };
    }

    // The modules Jobs and Workflows, as the generated registrations compose them, the sets of both granted.
    private void Compose(IServiceCollection services) {
        ComposeModules(services, _trail);
    }

    internal static void ComposeModules(IServiceCollection services, IAuditTrail trail) {
        JobOperationsTests.ComposeModule(services, trail, static grants => grants
            .Grant(Operator, WorkflowSets.Operate)
            .Grant(Viewer, WorkflowSets.Read)
            .Grant(JobOperationsTests.Application, WorkflowSets.Operate, WorkflowSets.AllTenants));
        WorkflowsModuleElarionModuleServices.ConfigureDefaultServices(services);
    }

    private Task<JobTestHost> OperationsHostAsync(bool tenants = false, Action<IServiceCollection>? configure = null) {
        return HostAsync(configure: services => {
            if (tenants) services.AddElarionTenantScoping();
            WorkflowTestRegistration.Add(services, Steps);
            Compose(services);
            configure?.Invoke(services);
        });
    }

    // A node of one build, its worker started, with the operations; on its own database, or on another node's.
    private async Task<JobTestHost> NodeAsync(string version, JobTestHost? peerOf = null, Action<IServiceCollection>? configure = null) {
        void Configure(IServiceCollection services) {
            WorkflowTestRegistration.Add(services, Steps, drain: false, version: version);
            Compose(services);
            configure?.Invoke(services);
        }

        var node = peerOf is null ? await HostAsync(configure: Configure) : Peer(peerOf, Configure);
        await node.StartWorkerAsync();
        return node;
    }

    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(JobTestHost host, TRequest request,
        string role = Operator, string? tenant = null, CancellationToken? ct = null, params string[] claims) {
        await using var scope = host.CreateScope();
        var caller = scope.Get<JobOperationsTests.TestCaller>();
        caller.Role = role;
        caller.Tenants = claims;
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        // A caller's call: the way in, which asks who may call (spec 0088, FR-006).
        return await scope.Get<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, ct ?? Ct);
    }

    private static async Task<Guid[]> IdsAsync(JobTestHost host, WorkflowRunFilter filter) {
        var page = await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns { Filter = filter }));
        return [.. page.Items.Select(static r => r.Id)];
    }

    private static Task<T> OkAsync<T>(Result<T> result) {
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return Task.FromResult(result.Value);
    }

    private static Result<object> Untyped<T>(Result<T> result) where T : class {
        return result.IsSuccess ? result.Value : result.Error;
    }

    private static SignalRun Approve(Guid runId) {
        return new SignalRun { Id = runId, Signal = "approval", Value = Json("""{"granted":true}""") };
    }

    private static JsonElement Json(string json) {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static async Task<WorkflowStart> StartAsync(JobTestHost host, string tag, string key, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static async Task<WorkflowRunInfo> WaitForRunAsync(JobTestHost host, Guid runId, Func<WorkflowRunInfo, bool> until) {
        WorkflowRunInfo? last = null;
        await Wait.UntilAsync(async () => (last = await GetAsync(host, runId)) is { } run && until(run), null,
            () => $"run {runId} is {last?.State} after {last?.Advances} advance(s) with {last?.Steps.Count} record(s), "
                  + $"error {last?.Error?.Message}, stall {last?.StallReason}");
        return last!;
    }

    private static Task<long> SignalsOfAsync(JobTestHost host, Guid runId) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_signals WHERE run_id = {runId}");
    }

    private static Task DrainAsync(JobTestHost host) => host.DrainDueAsync();

    // The first event of the run that matches, within the suites' wait.
    private static async Task<(WorkflowChanged Event, ClientEventScope Scope)> ForAsync(WorkflowEventRecorder publisher,
        Guid runId, Func<WorkflowChanged, bool> matches) {
        await Wait.UntilAsync(() => publisher.Of(runId).Any(p => matches(p.Event)));
        return publisher.Of(runId).First(p => matches(p.Event));
    }
}

/// <summary>A publisher that keeps the <c>workflows.changed</c> events it is given, and drops the others.</summary>
internal sealed class WorkflowEventRecorder : IClientEventPublisher {
    public ConcurrentQueue<(WorkflowChanged Event, ClientEventScope Scope)> Published { get; } = new();

    public IReadOnlyList<(WorkflowChanged Event, ClientEventScope Scope)> Of(Guid runId) {
        return [.. Published.Where(p => p.Event.RunId == runId)];
    }

    public ValueTask PublishAsync<TEvent>(TEvent @event, ClientEventScope scope, CancellationToken ct = default)
        where TEvent : class, IClientEvent {
        if (@event is WorkflowChanged changed) Published.Enqueue((changed, scope));
        return ValueTask.CompletedTask;
    }
}

// How a test reads an event as JSON: every property it has, by reflection, which the test may use.
internal static class WorkflowEventsJson {
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };
}
