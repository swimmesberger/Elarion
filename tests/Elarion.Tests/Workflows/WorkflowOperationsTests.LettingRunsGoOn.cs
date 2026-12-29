using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Workflows;
using Elarion.Auditing;
using Elarion.Fields;
using Elarion.Jobs;
using Elarion.Tests.Jobs;
using Elarion.Tests.MultiTenancy;
using Elarion.Workflows;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Workflows;

// Spec 0165: why a run does not go on, and letting it go on.
public abstract partial class WorkflowOperationsTests {
    // An operator sees which workflows there are and why a run does not go on

    [Fact]
    public async Task Spec0165_FR012_TheWorkflows_AreListedWithTheirSignalsScheduleAndCounts_AndEveryNameOnlyRunsHave() {
        var host = await OperationsHostAsync(configure: static services => services.AddSingleton(
            WorkflowTestRegistration.Describe<ScheduledFlow>("test.nightly", []) with {
                Signals = [ScheduledFlow.Go],
                Schedule = new JobSchedule {
                    Cron = "0 3 * * *", TimeZone = "Europe/Vienna", CreateCommand = static () => new ScriptInput("nightly")
                },
                ScheduleCommandType = typeof(WorkflowScheduleCommand<ScheduledFlow>)
            }));
        var waits = await WaitingAsync(host, "order:1");
        var stalled = await WaitingAsync(host, "order:2");
        await StallAsync(host, stalled, position: 1);
        await InTroubleAsync(host, Tag(), "order:3");
        await FailedAsync(host, Tag(), "order:4");
        // Two builds ago the workflow had another name, and one workflow is gone from the code.
        await host.ExecuteAsync($"UPDATE elarion_workflow_runs SET workflow = {WorkflowTestRegistration.RenamedFormer} WHERE id = {waits}");
        var gone = await WaitingAsync(host, "order:5");
        await host.ExecuteAsync($"UPDATE elarion_workflow_runs SET workflow = {"gone.flow"} WHERE id = {gone}");

        var list = await OkAsync(await CallAsync<ListWorkflows, WorkflowList>(host, new ListWorkflows(), Viewer));

        list.SucceededRetention.Should().Be(TimeSpan.FromDays(7));
        list.FailedRetention.Should().Be(TimeSpan.FromDays(90));
        list.Workflows.Select(static w => (w.Name, w.IsKnown)).Should().Equal(("test.canary", true), ("test.classic-canary", true),
            ("test.nightly", true), (WorkflowTestRegistration.Renamed, true), (WorkflowTestRegistration.Scripted, true), ("gone.flow", false));
        var scripted = list.Workflows.Single(static w => w.Name == WorkflowTestRegistration.Scripted);
        scripted.Module.Should().Be("WorkflowTests");
        scripted.Runs.Should().Be(new WorkflowRunCounts { Open = 2, InTrouble = 1, Stalled = 1, Failed = 1 });
        scripted.Signals.Select(static s => s.Name).Should().Equal("approval", "veto");
        scripted.Signals[0].Value.Kind.Should().Be(ValueFieldKind.Record);
        scripted.Signals[0].Value.Members!.Select(static m => (m.Name, m.Kind, m.IsRequired)).Should().Equal(
            ("granted", ValueFieldKind.Boolean, true), ("by", ValueFieldKind.Text, false));
        scripted.Schedule.Should().BeNull();
        var renamed = list.Workflows.Single(static w => w.Name == WorkflowTestRegistration.Renamed);
        renamed.FormerNames.Should().Equal(WorkflowTestRegistration.RenamedFormer);
        renamed.Runs!.Open.Should().Be(1, "the runs under a former name are the workflow's");
        var nightly = list.Workflows.Single(static w => w.Name == "test.nightly");
        nightly.Schedule!.Name.Should().Be("test.nightly.schedule");
        nightly.Schedule.Cron.Should().Be("0 3 * * *");
        nightly.Schedule.TimeZone.Should().Be("Europe/Vienna");
        nightly.Schedule.NextAt.Should().NotBeNull();
        nightly.Runs.Should().Be(new WorkflowRunCounts { Open = 0, InTrouble = 0, Stalled = 0, Failed = 0 });
        var unknown = list.Workflows[^1];
        unknown.Module.Should().BeNull();
        unknown.Signals.Should().BeEmpty();
        unknown.Runs!.Open.Should().Be(1);
    }

    [Fact]
    public async Task Spec0165_FR014_ARunInTrouble_IsOpen_AndSaysItsErrorItsAttemptsAndWhenItIsTriedAgain() {
        var host = await OperationsHostAsync();
        var waits = await WaitingAsync(host, "order:1");
        var trouble = await InTroubleAsync(host, Tag(), "order:2");

        var listed = await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host,
            new ListRuns { Filter = new WorkflowRunFilter { InTrouble = true } }, Viewer));
        var got = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = trouble }, Viewer));
        var other = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = waits }, Viewer));

        var run = listed.Items.Should().ContainSingle().Which;
        run.Id.Should().Be(trouble);
        run.State.Should().Be(WorkflowRunState.Running, "it goes on by itself, so it is no other state");
        run.Error!.Message.Should().Contain("The ledger is busy.");
        run.Trouble!.Attempts.Should().Be(1);
        run.Trouble.NextAt.Should().BeAfter(DateTimeOffset.UtcNow, "the next attempt is due later");
        got.Run.Trouble.Should().Be(run.Trouble);
        got.DueAt.Should().Be(run.Trouble.NextAt);
        other.Run.Trouble.Should().BeNull();
        other.Run.Error.Should().BeNull();
    }

    [Fact]
    public async Task Spec0165_FR013_TheParts_OfAFilter_NarrowEachOther_AndATraceNeedsATimeOfStarts() {
        var host = await OperationsHostAsync();
        using var trace = new Activity("place order").SetIdFormat(ActivityIdFormat.W3C).Start();
        var traced = await WaitingAsync(host, "order:1");
        trace.Stop();
        Activity.Current = null;
        var ended = await FailedAsync(host, Tag(), "order:2");
        var open = await WaitingAsync(host, "order:3");
        var lastWeek = DateTimeOffset.UtcNow.AddDays(-7);
        await host.ExecuteAsync($"UPDATE elarion_workflow_runs SET started_on_utc = {lastWeek} WHERE id = {open}");
        await host.ExecuteAsync($"UPDATE elarion_workflow_runs SET ended_on_utc = {lastWeek.AddDays(1)} WHERE id = {ended}");
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        var tomorrow = DateTimeOffset.UtcNow.AddDays(1);
        var id = trace.TraceId.ToHexString();

        (await IdsAsync(host, new WorkflowRunFilter { StartedBefore = yesterday })).Should().Equal(open);
        (await IdsAsync(host, new WorkflowRunFilter { StartedFrom = yesterday })).Should().BeEquivalentTo([traced, ended]);
        (await IdsAsync(host, new WorkflowRunFilter { StartedFrom = yesterday, State = WorkflowRunState.Failed })).Should().Equal(ended);
        (await IdsAsync(host, new WorkflowRunFilter { EndedBefore = yesterday })).Should().Equal(ended);
        (await IdsAsync(host, new WorkflowRunFilter { EndedFrom = yesterday })).Should().BeEmpty();
        (await IdsAsync(host, new WorkflowRunFilter { TraceId = id, StartedFrom = yesterday, StartedBefore = tomorrow }))
            .Should().Equal(traced);
        (await IdsAsync(host, new WorkflowRunFilter { TraceId = id.ToUpperInvariant(), StartedFrom = yesterday, StartedBefore = tomorrow }))
            .Should().Equal(traced);
        (await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = traced }))).TraceId.Should().Be(id);
        WorkflowRunFilter[] refused = [
            new() { TraceId = id },
            new() { TraceId = id, StartedFrom = yesterday },
            new() { TraceId = id, StartedFrom = tomorrow, StartedBefore = yesterday },
            new() { TraceId = id, StartedFrom = tomorrow.AddDays(-32), StartedBefore = tomorrow },
            new() { TraceId = "order:1", StartedFrom = yesterday, StartedBefore = tomorrow }
        ];
        foreach (var filter in refused)
            (await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns { Filter = filter })).Error.Code
                .Should().Be(WorkflowOperationErrors.InvalidRequest);
    }

    [Fact]
    public async Task Spec0165_FR015_Get_AnswersTheJobOfAStep_AndTheSignalsKept_ToACallerWhoMayNotLookAtJobs() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        Steps.On(tag, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Conflict("The mailbox is full."))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var first = await run.StepAsync("read", new ReadStep(input.Tag + "-read"));
            if (!first.IsSuccess) return first.Error;
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        await host.AdvanceRunsAsync();
        // No wait has come that takes it.
        await OkAsync(await CallAsync<SignalRun, SignalledRun>(host, Approve(start.RunId)));
        var waiting = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }, Viewer));
        await DrainAsync(host);
        var ended = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }, Viewer));

        waiting.Steps[0].Job.Should().BeNull("the step ran in the advance");
        waiting.Steps[1].Job!.Name.Should().Be(WorkflowTestRegistration.OnceStepJob);
        waiting.Steps[1].Job!.State.Should().Be(JobState.Waiting);
        waiting.Steps[1].Job!.DueAt.Should().NotBeNull();
        var kept = waiting.KeptSignals.Should().ContainSingle().Which;
        kept.Name.Should().Be("approval");
        kept.SentAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        kept.Value.GetProperty("granted").GetBoolean().Should().BeTrue();
        ended.Steps[1].Job!.State.Should().Be(JobState.Failed);
        ended.Steps[1].Job!.Attempts.Should().Be(1);
        ended.Steps[1].Job!.LastError!.Message.Should().Contain("The mailbox is full.");
        ended.Steps[1].Job!.DueAt.Should().BeNull();
        ended.Run.Error!.Message.Should().Contain("The mailbox is full.");
    }

    [Fact]
    public async Task Spec0165_FR015_Get_AnswersTheTenantToACallerInNone_AndNotToOneInIt() {
        var host = await OperationsHostAsync(tenants: true);
        var tag = Tag();
        WorkflowScripts.On(tag, WaitForApproval);
        var start = await StartAsync(host, tag, "order:1", tenant: "acme");
        await DrainAsync(host);

        var inNone = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }, JobOperationsTests.Application));
        var listed = await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns(), JobOperationsTests.Application));
        var inAcme = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }, tenant: "acme"));
        var acme = await OkAsync(await CallAsync<ListWorkflows, WorkflowList>(host, new ListWorkflows(), tenant: "acme"));
        var globex = await OkAsync(await CallAsync<ListWorkflows, WorkflowList>(host, new ListWorkflows(), tenant: "globex"));

        inNone.Run.TenantId.Should().Be("acme");
        listed.Items.Should().ContainSingle().Which.TenantId.Should().Be("acme");
        inAcme.Run.TenantId.Should().BeNull();
        acme.Workflows.Single(static w => w.Name == WorkflowTestRegistration.Scripted).Runs!.Open.Should().Be(1);
        globex.Workflows.Single(static w => w.Name == WorkflowTestRegistration.Scripted).Runs!.Open.Should().Be(0, "the count is the tenant's");
    }

    // A person in no tenant

    [Fact]
    public async Task Spec0165_FR029_InNoTenant_EveryOperationButTheListOfWorkflows_AsksForThePermissionForAllTenants() {
        var host = await OperationsHostAsync(tenants: true);

        await using var scope = host.CreateScope();
        var refused = await OperationsInNoTenant.RefusedAsync(scope.Services, typeof(WorkflowsModule), WorkflowOperationErrors.TenantRequired, Ct);

        refused.Should().Equal(OperationsInNoTenant.Of(typeof(WorkflowsModule)).Where(static name => name != WorkflowsModule.ListWorkflows));
    }

    [Fact]
    public async Task Spec0165_FR024_FR029_ASignInThatNamesNoTenantOrTwo_ReachesNoRun_AndWhoMayReachAllTenantsReachesEvery() {
        var host = await OperationsHostAsync(tenants: true);
        var tag = Tag();
        WorkflowScripts.On(tag, WaitForApproval);
        var run = (await StartAsync(host, tag, "order:1", tenant: "acme")).RunId;
        await DrainAsync(host);

        foreach (var claims in new string[][] { [], ["acme", "globex"] }) {
            AppError[] refused = [
                (await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns(), claims: claims)).Error,
                (await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = run }, claims: claims)).Error,
                (await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = run, Undo = false }, claims: claims)).Error
            ];
            refused.Should().OnlyContain(static error => error.Kind == ErrorKind.Forbidden && error.Code == WorkflowOperationErrors.TenantRequired);
            var names = await OkAsync(await CallAsync<ListWorkflows, WorkflowList>(host, new ListWorkflows(), Viewer, claims: claims));
            names.Workflows.Select(static workflow => workflow.Name).Should().Contain(WorkflowTestRegistration.Scripted);
            names.Workflows.Should().OnlyContain(static workflow => workflow.Runs == null, "the counts are those of every tenant");
        }

        (await GetAsync(host, run))!.State.Should().Be(WorkflowRunState.Running, "nobody cancelled it");
        (await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns(), claims: ["acme"]))).Items.Should().ContainSingle();
        (await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns(), JobOperationsTests.Application, claims: ["globex"])))
            .Items.Should().BeEmpty("in a tenant the permission changes nothing");
        (await OkAsync(await CallAsync<ListWorkflows, WorkflowList>(host, new ListWorkflows(), JobOperationsTests.Application)))
            .Workflows.Single(static workflow => workflow.Name == WorkflowTestRegistration.Scripted).Runs!.Open.Should().Be(1);
        (await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = run, Undo = false }, JobOperationsTests.Application)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0165_FR029_AHostWithoutTenants_AsksNobodyForThePermission() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, WaitForApproval);
        var run = (await StartAsync(host, tag, "order:1")).RunId;
        await DrainAsync(host);

        (await OkAsync(await CallAsync<ListRuns, WorkflowRunPage>(host, new ListRuns(), Viewer))).Items.Should().ContainSingle();
        (await OkAsync(await CallAsync<ListWorkflows, WorkflowList>(host, new ListWorkflows(), Viewer)))
            .Workflows.Single(static workflow => workflow.Name == WorkflowTestRegistration.Scripted).Runs!.Open.Should().Be(1);
        (await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = run, Undo = false })).IsSuccess.Should().BeTrue();
    }

    // An operator lets a run go on, and repeats nothing that succeeded

    [Fact]
    public async Task Spec0165_FR017_Retry_OfARunWhoseStepFailed_RepeatsThatStepAlone() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        var failing = true;
        var run = await FailedAsync(host, tag, "order:1", () => failing);
        failing = false;

        var retried = await OkAsync(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = run }));
        await DrainAsync(host);

        retried.Should().BeEquivalentTo(new RepairedRun { From = "charge", Position = 2, Deleted = ["charge"], Reopened = true });
        (await GetAsync(host, run))!.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(tag).Should().ContainSingle("the step that succeeded did not run again");
        Steps.CallsOf(tag + "-charge").Should().HaveCount(2);
    }

    [Fact]
    public async Task Spec0165_FR017_Retry_OfARunThatFailedAfterItsSteps_DeletesNothing_AndGoesOnAfterTheLast() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        var decides = true;
        WorkflowScripts.On(tag, async (input, run) => {
            var step = await run.StepAsync("reserve", new ReadStep(input.Tag));
            if (!step.IsSuccess) return step.Error;
            return decides ? AppError.Internal("Decided to stop.") : Result.Success();
        });
        var start = await StartAsync(host, tag, "order:1");
        await DrainAsync(host);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Failed);
        decides = false;

        var retried = await OkAsync(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = start.RunId }));
        await DrainAsync(host);

        retried.Should().BeEquivalentTo(new RepairedRun { From = null, Position = 2, Deleted = [], Reopened = true });
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(tag).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0165_FR017_Retry_OfARunInTrouble_GoesOnNow_WithEveryAttemptLeft() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        var busy = true;
        var run = await InTroubleAsync(host, tag, "order:1", () => busy);
        busy = false;

        await DrainAsync(host);
        (await GetAsync(host, run))!.State.Should().Be(WorkflowRunState.Running, "its next attempt is due later");
        var retried = await OkAsync(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = run }));
        var goesOn = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = run }));
        await DrainAsync(host);

        retried.Reopened.Should().BeFalse("it was open");
        retried.Deleted.Should().BeEmpty();
        goesOn.Run.Trouble.Should().BeNull();
        goesOn.Run.Error.Should().BeNull();
        (await GetAsync(host, run))!.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(tag).Should().ContainSingle("the step before the one that failed is recorded");
    }

    [Fact]
    public async Task Spec0165_FR017_Retry_OfARunCancelledWhileItWaitedForAStepsJob_RunsThatStepAgain() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        await host.AdvanceRunsAsync();
        await OkAsync(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = false }));

        var retried = await OkAsync(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = start.RunId }));
        await DrainAsync(host);

        retried.Deleted.Should().Equal(["mail"], "the cancel took its job, whose end the run no longer waits for");
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(tag).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0165_FR017_Retry_OfACancelledRunWhoseStepsJobStillRuns_IsRefusedUntilItEnds() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        await host.AdvanceRunsAsync();
        var job = StepIds.Of(start.RunId, "mail");
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET state = {"running"} WHERE id = {job}");
        await OkAsync(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = false }));

        var refused = await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = start.RunId });

        refused.Error.Code.Should().Be(WorkflowOperationErrors.StepJobOpen);
        refused.Error.Message.Should().Contain(job.ToString());
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Cancelled);
    }

    [Fact]
    public async Task Spec0165_FR017_Retry_IsRefused_WhereNothingFailed_ForASucceededRun_AndWhereANewerRunOfTheKeyIs() {
        var host = await OperationsHostAsync();
        var waits = await WaitingAsync(host, "order:1");
        var stalled = await WaitingAsync(host, "order:2");
        await StallAsync(host, stalled, position: 1);
        var succeeds = Tag();
        WorkflowScripts.On(succeeds, static async (input, run) => {
            var step = await run.StepAsync("only", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });
        var succeeded = await StartAsync(host, succeeds, "order:3");
        await DrainAsync(host);
        var replaced = await FailedAsync(host, Tag(), "order:4");
        await WaitingAsync(host, "order:4");
        var before = await GetAsync(host, waits);

        var ofWaiting = await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = waits });
        var ofStalled = await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = stalled });

        ofWaiting.Error.Code.Should().Be(WorkflowOperationErrors.NothingFailed);
        ofWaiting.Error.Kind.Should().Be(ErrorKind.Conflict);
        ofStalled.Error.Code.Should().Be(WorkflowOperationErrors.NothingFailed);
        ofStalled.Error.Message.Should().Contain("workflows.runs.acceptChange");
        (await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = succeeded.RunId })).Error.Code
            .Should().Be(WorkflowOperationErrors.NotRetryable);
        (await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = replaced })).Error.Code
            .Should().Be(WorkflowOperationErrors.NewerRun);
        (await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = Guid.CreateVersion7() })).Error.Code
            .Should().Be(WorkflowOperationErrors.NotFound);
        (await GetAsync(host, waits)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Spec0165_FR018_Retry_OfARunWhoseStepsWereTakenBack_IsRefused_AndNamesTheFirstStepToRepeat() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, Deploy(tag, "backup", "deploy"));
        var start = await StartAsync(host, tag, "stack:7");
        await DrainAsync(host);
        await OkAsync(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = true }));
        await DrainAsync(host);

        var refused = await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = start.RunId });
        var repeated = await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = start.RunId, Step = "backup" });

        refused.Error.Code.Should().Be(WorkflowOperationErrors.StepUndone);
        refused.Error.Message.Should().Contain("'backup'").And.Contain("workflows.runs.retryFrom");
        repeated.IsSuccess.Should().BeTrue("the refusal named a step from which the run can be repeated");
    }

    [Fact]
    public async Task Spec0165_FR018_Retry_OfARunWhoseUndoFailed_NamesTheUndoToo() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, Deploy(tag, "backup", "deploy"));
        Steps.On(tag + "-undo", static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Conflict("The volume is gone."))));
        var start = await StartAsync(host, tag, "stack:7");
        await DrainAsync(host);
        await OkAsync(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = true }));
        await DrainAsync(host);
        var details = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }));
        details.Run.UndoIncomplete.Should().BeTrue();

        var refused = await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = start.RunId });

        refused.Error.Code.Should().Be(WorkflowOperationErrors.StepUndone);
        refused.Error.Message.Should().Contain($"'{details.Steps[^1].Name}'").And.Contain("@undo:");
    }

    [Fact]
    public async Task Spec0165_FR018_Retry_OfARunInTroubleWhileItTakesItsStepsBack_GoesOnTakingThemBack() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        var busy = true;
        WorkflowScripts.On(tag, Deploy(tag, "backup", "deploy"));
        // The undo of the last step works, the one of the first does not yet.
        Steps.On(tag + "-undo", call => Task.FromResult(busy && call.Number == 1
            ? Result<StepValue>.Failure(AppError.Internal("The volume is busy."))
            : Result<StepValue>.Success(new StepValue(call.Tag, call.Number))));
        var start = await StartAsync(host, tag, "stack:7");
        await DrainAsync(host);
        await OkAsync(await CallAsync<CancelRun, CancelledRun>(host, new CancelRun { Id = start.RunId, Undo = true }));
        await DrainAsync(host);
        var trouble = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }));
        busy = false;

        var retried = await OkAsync(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = start.RunId }));
        await DrainAsync(host);

        trouble.Undoing.Should().BeTrue();
        trouble.Run.Trouble.Should().NotBeNull();
        retried.Deleted.Should().BeEmpty();
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Cancelled);
        run.Steps.Select(static s => s.Name).Should().Equal("backup", "deploy", "@signal:approval#1", "@undo:deploy", "@undo:backup");
        Steps.CallsOf(tag + "-undo").Select(static c => c.Number).Should().Equal([2, 1, 1], "the undo that ran did not run again");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0165_FR017_ARepairThatRepeatsAStepWhoseJobHoldsUpItsKey_SkipsThatJob_AndRunsTheStepAgain(bool fromStep) {
        var host = await OperationsHostAsync();
        var tag = Tag();
        var full = true;
        Steps.On(tag, call => Task.FromResult(full
            ? Result<StepValue>.Failure(AppError.Conflict("The mailbox is full."))
            : Result<StepValue>.Success(new StepValue(call.Tag, 1))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OrderedJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });
        var start = await StartAsync(host, tag, "mail:1");
        await DrainAsync(host);
        var job = await host.GetAsync(StepIds.Of(start.RunId, "mail"));
        job.State.Should().Be(JobState.Failed);
        job.HoldsKey.Should().BeTrue("the jobs behind it in its key wait for an operator");
        full = false;

        var repaired = fromStep
            ? await CallAsync<RetryRunFrom, RepairedRun>(host, new RetryRunFrom { Id = start.RunId, Step = "mail" })
            : await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = start.RunId });
        await DrainAsync(host);

        (await OkAsync(repaired)).Deleted.Should().Equal("mail");
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        (await host.GetAsync(StepIds.Of(start.RunId, "mail"))).State.Should().Be(JobState.Succeeded);
        Steps.CallsOf(tag).Should().HaveCount(2);
    }

    // An operator sees what a repair repeats before it does

    [Fact]
    public async Task Spec0165_FR019_APreview_NamesTheStepsThatRunAgain_AndChangesNothing_AndTheConfirmedCallDoesIt() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        var failing = true;
        var run = await FailedAsync(host, tag, "order:1", () => failing);
        var before = await GetAsync(host, run);
        failing = false;

        var preview = await OkAsync(await CallAsync<RetryRunFrom, RepairedRun>(host,
            new RetryRunFrom { Id = run, Step = "reserve", Preview = true }));
        var ofRetry = await OkAsync(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = run, Preview = true }));
        var after = await GetAsync(host, run);
        await DrainAsync(host);
        var stillFailed = await GetAsync(host, run);
        var confirmed = await OkAsync(await CallAsync<RetryRunFrom, RepairedRun>(host,
            new RetryRunFrom { Id = run, Step = "reserve", PreviewFingerprint = preview.PreviewFingerprint }));
        await DrainAsync(host);

        preview.From.Should().Be("reserve");
        preview.Position.Should().Be(1);
        preview.Deleted.Should().Equal("reserve", "charge");
        preview.PreviewFingerprint.Should().NotBeNullOrEmpty();
        ofRetry.Deleted.Should().Equal("charge");
        after.Should().BeEquivalentTo(before);
        stillFailed!.State.Should().Be(WorkflowRunState.Failed, "the preview made nothing due");
        confirmed.Should().BeEquivalentTo(preview);
        (await GetAsync(host, run))!.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(tag).Should().HaveCount(2);
    }

    [Fact]
    public async Task Spec0165_FR019_AConfirmedCall_WhoseRunWentOnSinceThePreview_IsRefused_WithWhatItWouldDoNow() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            foreach (var step in (string[])["one", "two"]) {
                await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
                if (await run.StepAsync(step, new ReadStep(input.Tag)) is { IsSuccess: false } failed) return failed.Error;
            }

            await run.WaitAsync(ScriptedWorkflow.Veto, TimeSpan.FromDays(3));
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "order:1");
        await OkAsync(await CallAsync<SignalRun, SignalledRun>(host, Approve(start.RunId)));
        await DrainAsync(host);
        var preview = await OkAsync(await CallAsync<RetryRunFrom, RepairedRun>(host,
            new RetryRunFrom { Id = start.RunId, Step = "one", Preview = true }));
        await OkAsync(await CallAsync<SignalRun, SignalledRun>(host, Approve(start.RunId)));
        await DrainAsync(host);

        var confirmed = await CallAsync<RetryRunFrom, RepairedRun>(host,
            new RetryRunFrom { Id = start.RunId, Step = "one", PreviewFingerprint = preview.PreviewFingerprint });

        preview.Deleted.Should().Equal("one", "@signal:approval#2");
        confirmed.Error.Code.Should().Be(ErrorCodes.PreviewChanged);
        var now = confirmed.Error.Data.Should().BeOfType<RepairedRun>().Which;
        now.Deleted.Should().Equal("one", "@signal:approval#2", "two", "@signal:veto#1");
        now.PreviewFingerprint.Should().NotBe(preview.PreviewFingerprint);
        (await GetAsync(host, start.RunId))!.Steps.Should().HaveCount(5, "nothing was deleted");
    }

    [Fact]
    public async Task Spec0165_FR015_FR019_AStalledRun_NamesWhatAcceptingTheChangeRepeats_AsItsPreviewDoes() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, Deploy(tag, "backup", "deploy"));
        var start = await StartAsync(host, tag, "stack:7");
        await DrainAsync(host);
        await StallAsync(host, start.RunId, position: 2);

        var details = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = start.RunId }, Viewer));
        var preview = await OkAsync(await CallAsync<AcceptRunChange, RepairedRun>(host,
            new AcceptRunChange { Id = start.RunId, Preview = true }));

        details.Stall.Should().BeEquivalentTo(new WorkflowRunStall {
            Reason = "The steps differ.", Position = 2, Repeats = ["deploy", "@signal:approval#1"]
        });
        preview.Deleted.Should().Equal(details.Stall!.Repeats);
        preview.Position.Should().Be(2);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Stalled);
    }

    // After an outage an operator lets many runs go on

    [Fact]
    public async Task Spec0165_FR020_RetryMany_LetsEachRunOfTheFilterGoOn_AndCountsWhyOthersDoNot() {
        var host = await OperationsHostAsync();
        var down = true;
        var failed = new List<Guid>();
        for (var i = 1; i <= 3; i++) failed.Add(await FailedAsync(host, Tag(), $"order:{i}", () => down));
        var trouble = await InTroubleAsync(host, Tag(), "order:4", () => down);
        var replaced = await FailedAsync(host, Tag(), "order:5", () => down);
        await WaitingAsync(host, "order:5");
        var waits = await WaitingAsync(host, "order:6");
        var filter = new WorkflowRunFilter { Workflow = WorkflowTestRegistration.Scripted, StartedFrom = DateTimeOffset.UtcNow.AddHours(-1) };
        down = false;

        var counted = await OkAsync(await CallAsync<RetryRuns, RepairedRuns>(host, new RetryRuns { Filter = filter, CountOnly = true }));
        var before = await GetAsync(host, failed[0]);
        var retried = await OkAsync(await CallAsync<RetryRuns, RepairedRuns>(host, new RetryRuns { Filter = filter }));
        await DrainAsync(host);

        counted.Should().BeEquivalentTo(new RepairedRuns { Repaired = 0, NotRepaired = [], Matched = 5, More = false });
        before!.State.Should().Be(WorkflowRunState.Failed, "the count changed nothing");
        retried.Should().BeEquivalentTo(new RepairedRuns {
            Repaired = 4, NotRepaired = [new RunsNotRepaired { Code = WorkflowOperationErrors.NewerRun, Count = 1 }], Matched = 5, More = false
        });
        foreach (var run in (Guid[])[.. failed, trouble]) (await GetAsync(host, run))!.State.Should().Be(WorkflowRunState.Succeeded);
        (await GetAsync(host, replaced))!.State.Should().Be(WorkflowRunState.Failed);
        (await GetAsync(host, waits))!.State.Should().Be(WorkflowRunState.Running);
        _trail.Records.Should().HaveCount(2);
        _trail.Records[0].Details.Should().Contain("countOnly", "true").And.Contain("matched", "5");
        _trail.Records[1].Action.Should().Be(WorkflowsModule.RetryRuns);
        _trail.Records[1].Details.Should().Contain("filter.workflow", WorkflowTestRegistration.Scripted).And.ContainKey("filter.startedFrom")
            .And.Contain("repaired", "4").And.Contain(WorkflowOperationErrors.NewerRun, "1");
    }

    // A run whose input cannot be read stalls at no step (spec 0161, FR-032), so there is no place to go on from.
    [Fact]
    public async Task Spec0165_FR015_FR019_ARunWhoseInputCannotBeRead_HasNoChangeToAccept() {
        var host = await OperationsHostAsync();
        var run = await WaitingAsync(host, "order:1");
        await StallAsync(host, run, position: null);

        var details = await OkAsync(await CallAsync<GetRun, WorkflowRunDetails>(host, new GetRun { Id = run }, Viewer));
        var refused = await CallAsync<AcceptRunChange, RepairedRun>(host, new AcceptRunChange { Id = run });
        var many = await OkAsync(await CallAsync<AcceptRunChanges, RepairedRuns>(host,
            new AcceptRunChanges { Filter = new WorkflowRunFilter { Workflow = WorkflowTestRegistration.Scripted } }));

        details.Stall.Should().BeEquivalentTo(new WorkflowRunStall { Reason = "The steps differ.", Position = null, Repeats = [] });
        refused.Error.Code.Should().Be(WorkflowOperationErrors.NothingToAccept);
        refused.Error.Kind.Should().Be(ErrorKind.Conflict);
        many.Should().BeEquivalentTo(new RepairedRuns {
            Repaired = 0, NotRepaired = [new RunsNotRepaired { Code = WorkflowOperationErrors.NothingToAccept, Count = 1 }], Matched = 1, More = false
        });
        (await GetAsync(host, run))!.Steps.Should().HaveCount(details.Steps.Count, "a refusal deletes nothing");
    }

    [Fact]
    public async Task Spec0165_FR020_AcceptChangeMany_TakesTheStalledRunsAlone() {
        var host = await OperationsHostAsync();
        var first = await WaitingAsync(host, "order:1");
        var second = await WaitingAsync(host, "order:2");
        var fits = await WaitingAsync(host, "order:3");
        await StallAsync(host, first, position: 1);
        await StallAsync(host, second, position: 1);

        var accepted = await OkAsync(await CallAsync<AcceptRunChanges, RepairedRuns>(host,
            new AcceptRunChanges { Filter = new WorkflowRunFilter { Workflow = WorkflowTestRegistration.Scripted } }));
        await DrainAsync(host);

        accepted.Should().BeEquivalentTo(new RepairedRuns { Repaired = 2, NotRepaired = [], Matched = 2, More = false });
        foreach (var run in (Guid[])[first, second, fits]) (await GetAsync(host, run))!.State.Should().Be(WorkflowRunState.Running);
    }

    [Fact]
    public async Task Spec0165_FR020_CancelMany_CancelsTheOpenRunsOfTheFilter_AndCountsTheOutcomes() {
        var host = await OperationsHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, Deploy(tag, "backup"));
        var deployed = await StartAsync(host, tag, "stack:7");
        await DrainAsync(host);
        var waits = await WaitingAsync(host, "stack:8");
        var ended = await FailedAsync(host, Tag(), "stack:9");

        var cancelled = await OkAsync(await CallAsync<CancelRuns, CancelledRuns>(host, new CancelRuns {
            Filter = new WorkflowRunFilter { Workflow = WorkflowTestRegistration.Scripted }, Undo = true
        }));
        await DrainAsync(host);

        cancelled.Matched.Should().Be(2);
        (cancelled.Cancelled + cancelled.Undoing).Should().Be(2);
        cancelled.Undoing.Should().BePositive("a run with a step to take back runs its undo first");
        foreach (var run in (Guid[])[deployed.RunId, waits]) (await GetAsync(host, run))!.State.Should().Be(WorkflowRunState.Cancelled);
        (await GetAsync(host, ended))!.State.Should().Be(WorkflowRunState.Failed);
        Steps.CallsOf(tag + "-undo").Should().ContainSingle();
        _trail.Records.Should().ContainSingle().Which.Details.Should().Contain("undo", "true").And.Contain("matched", "2");
    }

    [Fact]
    public async Task Spec0165_FR022_AChangeOfManyWhoseCallerGoesAway_RecordsWhatItDid_AndTheNextCallGoesOn() {
        using var caller = new CancellationTokenSource();
        var host = await OperationsHostAsync(configure: services =>
            CallObserver.Decorate<IWorkflows>(services, nameof(IWorkflows.CancelAsync), calls => {
                if (calls == 2) caller.Cancel();
            }));
        var runs = new List<Guid>();
        for (var i = 1; i <= 5; i++) runs.Add(await WaitingAsync(host, $"order:{i}"));
        var command = new CancelRuns { Filter = new WorkflowRunFilter { Workflow = WorkflowTestRegistration.Scripted }, Undo = false };

        var first = await OkAsync(await CallAsync<CancelRuns, CancelledRuns>(host, command, ct: caller.Token));
        var states = new List<WorkflowRunState>();
        foreach (var run in runs) states.Add((await GetAsync(host, run))!.State);
        var rest = await OkAsync(await CallAsync<CancelRuns, CancelledRuns>(host, command with { After = first.Next }));

        (first.Cancelled, first.Matched, first.More).Should().Be((2, 2, true), "the second was begun, and what is begun is finished");
        states.Count(static state => state == WorkflowRunState.Cancelled).Should().Be(2);
        (rest.Cancelled, rest.Matched, rest.More).Should().Be((3, 3, false));
        _trail.Records.Should().HaveCount(2);
        _trail.Records[0].Outcome.Should().Be(AuditOutcome.Succeeded);
        _trail.Records[0].Details.Should().Contain("cancelled", "2").And.Contain("matched", "2").And.Contain("more", "true")
            .And.Contain("interrupted", "true").And.Contain("filter.workflow", WorkflowTestRegistration.Scripted);
        _trail.Records[1].Details.Should().Contain("cancelled", "3").And.NotContainKey("interrupted");
    }

    [Fact]
    public async Task Spec0165_FR022_AChangeOfManyThatThrows_LeavesTheCountsForTheEntryOfTheFailure_AndOneNobodyWaitsFor_BeginsNone() {
        var audit = new AuditScope();
        audit.Begin("workflows.runs.retryMany", "Workflows", "op-1", null);
        Guid[] ids = [Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7()];
        var done = 0;

        var run = async (CancellationToken ct) => await RunsByFilter.ChangeAsync(audit, false, ids, false, null, _ => {
            if (done == 1) throw new InvalidOperationException("The database is away.");

            done++;
            return ValueTask.CompletedTask;
        }, () => [("repaired", done)], ct);

        await run.Invoking(change => change(new CancellationToken(true))).Should().ThrowAsync<OperationCanceledException>();
        done.Should().Be(0);
        audit.BuildRecord(AuditOutcome.Failed, null).Details.Should().BeEmpty();
        await run.Invoking(change => change(Ct)).Should().ThrowAsync<InvalidOperationException>();
        audit.BuildRecord(AuditOutcome.Failed, null).Details.Should().Contain("repaired", "1").And.Contain("matched", "1")
            .And.Contain("more", "true").And.Contain("interrupted", "true");
    }

    [Fact]
    public async Task Spec0165_FR020_AChangeOfMany_RefusesAnEmptyFilter_AndACursorItDidNotAnswer_AndGoesOnAfterOneItDid() {
        var host = await OperationsHostAsync();
        var older = await WaitingAsync(host, "order:1");
        await Task.Delay(5, Ct);
        var newer = await WaitingAsync(host, "order:2");
        var filter = new WorkflowRunFilter { Workflow = WorkflowTestRegistration.Scripted };

        (await CallAsync<RetryRuns, RepairedRuns>(host, new RetryRuns { Filter = new WorkflowRunFilter() })).Error.Code
            .Should().Be(WorkflowOperationErrors.EmptyFilter);
        (await CallAsync<AcceptRunChanges, RepairedRuns>(host, new AcceptRunChanges { Filter = new WorkflowRunFilter() })).Error.Code
            .Should().Be(WorkflowOperationErrors.EmptyFilter);
        (await CallAsync<CancelRuns, CancelledRuns>(host, new CancelRuns { Filter = new WorkflowRunFilter(), Undo = false })).Error.Code
            .Should().Be(WorkflowOperationErrors.EmptyFilter);
        (await CallAsync<CancelRuns, CancelledRuns>(host, new CancelRuns { Filter = filter, Undo = false, After = "page 2" })).Error.Code
            .Should().Be(WorkflowOperationErrors.MalformedCursor);
        (await CallAsync<CancelRuns, CancelledRuns>(host, new CancelRuns { Filter = filter with { TraceId = "x" }, Undo = false })).Error.Code
            .Should().Be(WorkflowOperationErrors.InvalidRequest);
        // As a call that looked at the newer run answers it, when more match than one call looks at.
        var rest = await OkAsync(await CallAsync<CancelRuns, CancelledRuns>(host,
            new CancelRuns { Filter = filter, Undo = false, After = newer.ToString("N") }));

        rest.Matched.Should().Be(1);
        (await GetAsync(host, older))!.State.Should().Be(WorkflowRunState.Cancelled);
        (await GetAsync(host, newer))!.State.Should().Be(WorkflowRunState.Running);
    }

    [Fact]
    public async Task Spec0165_FR010_TheNewOperations_AreRefusedWithoutTheirPermission() {
        var host = await OperationsHostAsync();
        var filter = new WorkflowRunFilter { InTrouble = true };

        (await CallAsync<ListWorkflows, WorkflowList>(host, new ListWorkflows(), "clerk")).Error.Kind.Should().Be(ErrorKind.Forbidden);
        Result<object>[] asViewer = [
            Untyped(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = Guid.CreateVersion7(), Preview = true }, Viewer)),
            Untyped(await CallAsync<RetryRuns, RepairedRuns>(host, new RetryRuns { Filter = filter, CountOnly = true }, Viewer)),
            Untyped(await CallAsync<AcceptRunChanges, RepairedRuns>(host, new AcceptRunChanges { Filter = filter }, Viewer)),
            Untyped(await CallAsync<CancelRuns, CancelledRuns>(host, new CancelRuns { Filter = filter, Undo = true }, Viewer))
        ];
        asViewer.Should().OnlyContain(static r => !r.IsSuccess && r.Error.Kind == ErrorKind.Forbidden);
    }

    // A run that waits for the approval.
    private static async Task<Guid> WaitingAsync(JobTestHost host, string key) {
        var tag = Tag();
        WorkflowScripts.On(tag, WaitForApproval);
        var start = await StartAsync(host, tag, key);
        await DrainAsync(host);
        return start.RunId;
    }

    // A run whose second step failed for good, once it succeeded in the first.
    private async Task<Guid> FailedAsync(JobTestHost host, string tag, string key, Func<bool>? fails = null) {
        return await TwoStepsAsync(host, tag, key, AppError.Conflict("The card was declined."), fails, WorkflowRunState.Failed);
    }

    // An open run whose last advance failed in its second step with an error that is worth another attempt.
    private async Task<Guid> InTroubleAsync(JobTestHost host, string tag, string key, Func<bool>? fails = null) {
        return await TwoStepsAsync(host, tag, key, AppError.Internal("The ledger is busy."), fails, WorkflowRunState.Running);
    }

    private async Task<Guid> TwoStepsAsync(JobTestHost host, string tag, string key, AppError error, Func<bool>? fails, WorkflowRunState state) {
        Steps.On(tag + "-charge", call => Task.FromResult(fails is null || fails()
            ? Result<StepValue>.Failure(error)
            : Result<StepValue>.Success(new StepValue(call.Tag, 1))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var reserved = await run.StepAsync("reserve", new ReadStep(input.Tag));
            if (!reserved.IsSuccess) return reserved.Error;
            var charged = await run.StepAsync("charge", new WriteStep(input.Tag + "-charge"));
            return charged.IsSuccess ? Result.Success() : charged.Error;
        });
        var start = await StartAsync(host, tag, key);
        await DrainAsync(host);
        (await GetAsync(host, start.RunId))!.State.Should().Be(state);
        return start.RunId;
    }

    // As an advance of a build whose code no longer fits leaves the run (spec 0083, FR-030).
    private static Task StallAsync(JobTestHost host, Guid runId, int? position) {
        return host.ExecuteAsync(
            $"""
             UPDATE elarion_workflow_runs SET stalled_on_utc = {DateTimeOffset.UtcNow}, stall_reason = {"The steps differ."},
                 stall_position = {position}
             WHERE id = {runId}
             """);
    }
}
