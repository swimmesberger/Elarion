using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>Cancelling a run (spec 0083, FR-024, FR-028) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowCancelTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowCancelTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Cancelling a run (spec 0083, FR-024, FR-028) on SQLite.</summary>
public sealed class SqliteWorkflowCancelTests(SqliteJobStoreFixture fixture)
    : WorkflowCancelTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// Cancelling a run (spec 0083, FR-024, FR-028): a run that waits, for a signal, a time or its step's job, ends at once, or
/// runs the undos of its recorded steps first; a run that advances is asked to stop. The cancel is written in the caller's
/// unit of work and is not lost when it races the end of an advance. On a fresh database per test, with a fake clock, the
/// runs advancing on the test support's drain with the test host's replay check.
/// </summary>
public abstract class WorkflowCancelTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private StepScript Steps { get; } = new();

    private FakeTimeProvider Clock { get; } = new(Start);

    [Theory]
    [InlineData("signal", false)]
    [InlineData("signal", true)]
    [InlineData("delay", false)]
    [InlineData("delay", true)]
    public async Task Spec0083_FR028_ARunThatWaitsForASignalOrATime_EndsAtOnceWhenCancelled_OrRunsItsUndosFirst(
        string waitsFor, bool undo) {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var undoTag = tag + "-undo";
        var deploy = tag + "-deploy";
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("reserve", new ReadStep(input.Tag, 1), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            if (waitsFor == "signal")
                await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            else
                await run.DelayAsync(TimeSpan.FromDays(3));
            var deployed = await run.StepAsync("deploy", new ReadStep(deploy));
            return deployed.IsSuccess ? Result.Success() : deployed.Error;
        });
        var start = await StartAsync(host, tag, "stack:1");
        await DrainAsync(host);
        (await host.DueAtAsync(start.RunId)).Should().Be(Start.AddDays(3));

        var outcome = await CancelAsync(host, start.RunId, undo);

        var record = waitsFor == "signal" ? "@signal:approval#1" : "@delay#1";
        if (!undo) {
            outcome.Should().Be(WorkflowCancelOutcome.Cancelled);
            (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Cancelled, "a waiting run ends at once");
            (await DrainAsync(host)).Should().BeEmpty();
            var ended = await GetAsync(host, start.RunId);
            ended!.State.Should().Be(WorkflowRunState.Cancelled);
            ended.UndoIncomplete.Should().BeFalse();
            ended.Steps.Select(static s => s.Name).Should().Equal("reserve", record);
            Steps.CallsOf(undoTag).Should().BeEmpty("a cancel without undo takes nothing back");
        } else {
            outcome.Should().Be(WorkflowCancelOutcome.Undoing);
            (await host.DueAtAsync(start.RunId)).Should().Be(Start, "the run is due at once to run its undos");
            (await DrainAsync(host)).Should().ContainSingle().Which.Error!.Code.Should().Be(WorkflowErrors.Cancelled);
            var ended = await GetAsync(host, start.RunId);
            ended!.State.Should().Be(WorkflowRunState.Cancelled);
            ended.UndoIncomplete.Should().BeFalse();
            ended.Error!.Message.Should().Contain("the undos of its steps ran");
            ended.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
                ("reserve", WorkflowStepState.Succeeded), (record, WorkflowStepState.Waiting),
                ("@undo:reserve", WorkflowStepState.Succeeded));
            Steps.CallsOf(undoTag).Select(static c => c.Number).Should().Equal([1], "the undo of reserve ran once, with its answer");
        }

        Steps.CallsOf(deploy).Should().BeEmpty("a cancelled run sends no new step");
        (await SignalAsync(host, "stack:1")).Should().Be(WorkflowSignalOutcome.Finished);
        (await CancelAsync(host, start.RunId, undo)).Should().Be(WorkflowCancelOutcome.AlreadyEnded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0083_FR028_ARunThatWaitsForItsStepsJob_CancelsTheJob_AndEndsAtOnce_OrTakesTheStepBackFirst(bool undo) {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var undoTag = tag + "-undo";
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("reserve", new ReadStep(input.Tag, 1), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            var indexed = await run.StepAsync("index", new JobStep(input.Tag, 2), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            return indexed.IsSuccess ? Result.Success() : indexed.Error;
        });
        await PauseAsync(host, WorkflowTestRegistration.StepQueue);
        var start = await StartAsync(host, tag, "index:1");
        await DrainAsync(host);
        var stepJob = StepIdOf(start.RunId, "index");
        (await host.GetAsync(stepJob)).State.Should().Be(JobState.Waiting, "the step's queue is paused");

        var outcome = await CancelAsync(host, start.RunId, undo);

        (await host.GetAsync(stepJob)).State.Should().Be(JobState.Cancelled, "the job a waiting step runs as never runs");
        if (!undo) {
            outcome.Should().Be(WorkflowCancelOutcome.Cancelled);
            (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Cancelled);
            (await DrainAsync(host)).Should().BeEmpty();
            Steps.CallsOf(undoTag).Should().BeEmpty();
        } else {
            outcome.Should().Be(WorkflowCancelOutcome.Undoing);
            (await DrainAsync(host)).Should().ContainSingle().Which.Error!.Code.Should().Be(WorkflowErrors.Cancelled);
            var ended = await GetAsync(host, start.RunId);
            ended!.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
                ("reserve", WorkflowStepState.Succeeded), ("index", WorkflowStepState.Failed),
                ("@undo:index", WorkflowStepState.Succeeded), ("@undo:reserve", WorkflowStepState.Succeeded));
            ended.Steps[1].Error!.Code.Should().Be(WorkflowErrors.StepCancelled);
            Steps.CallsOf(undoTag).Select(static c => c.Number).Should().Equal([-1, 1],
                "the cancelled step's undo is made from an empty answer, then the earlier step's");
        }

        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Cancelled);
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1], "the step's job never ran");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Spec0083_FR028_ARunThatAdvances_IsAskedToStop_SendsNoFurtherStep_AndEndsCancelled(bool undo, bool told) {
        var tag = Tag();
        var undoTag = tag + "-undo";
        var gated = tag + "-gated";
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("before", new WriteStep(input.Tag, 1), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            await run.StepAsync("notify", new OnceStep(gated, 2), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            var after = await run.StepAsync("after", new WriteStep(input.Tag, 3));
            return after.IsSuccess ? Result.Success() : after.Error;
        });

        var (host, run) = await CancelDuringAsync(tag, gated, undo, told, static call => new StepValue(call.Tag, call.Number));

        run.State.Should().Be(WorkflowRunState.Cancelled);
        run.Error!.Code.Should().Be(WorkflowErrors.Cancelled);
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1], "the step after the request was never sent");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        Steps.CallsOf(gated).Should().ContainSingle();
        if (!undo) {
            run.Advances.Should().Be(1, "the advance that saw the request ended the run");
            run.Steps.Select(static s => s.Name).Should().Equal("before", "notify");
            Steps.CallsOf(undoTag).Should().BeEmpty();
        } else {
            run.Advances.Should().Be(2, "the advance that saw the request left the run due, and the next ran the undos");
            run.Steps.Select(static s => s.Name).Should().Equal("before", "notify", "@undo:notify", "@undo:before");
            Steps.CallsOf(undoTag).Select(static c => c.Number).Should().Equal([2, 1],
                "the step that ran while the request came has a record, and is taken back too");
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Spec0083_FR028_ARunAskedToStopDuringItsLastStep_EndsCancelled_AndTakesThatStepBack(bool undo, bool told) {
        var tag = Tag();
        var undoTag = tag + "-undo";
        var gated = tag + "-gated";
        WorkflowScripts.On(tag, async (_, run) => {
            var charged = await run.StepAsync("charge", new OnceStep(gated, 2), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            return charged.IsSuccess ? Result.Success() : charged.Error;
        });

        var (_, run) = await CancelDuringAsync(tag, gated, undo, told, static call => new StepValue(call.Tag, call.Number));

        run.State.Should().Be(WorkflowRunState.Cancelled, "the advance saw the request before the method returned");
        run.UndoIncomplete.Should().BeFalse();
        run.Steps.Select(static s => s.Name).Should().Equal(undo ? ["charge", "@undo:charge"] : ["charge"]);
        Steps.CallsOf(gated).Should().ContainSingle();
        Steps.CallsOf(undoTag).Select(static c => c.Number).Should().Equal(undo ? [2] : []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0083_FR026_FR028_AStepThatFailsForGoodWhileTheRunIsAskedToStop_IsTakenBackWithoutAnAnswer(bool told) {
        var tag = Tag();
        var undoTag = tag + "-undo";
        var gated = tag + "-gated";
        WorkflowScripts.On(tag, async (_, run) => {
            var charged = await run.StepAsync("charge", new OnceStep(gated, 2), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            return charged.IsSuccess ? Result.Success() : charged.Error;
        });

        var (_, run) = await CancelDuringAsync(tag, gated, undo: true, told,
            static _ => AppError.BusinessRule("Only half of it was charged."));

        run.State.Should().Be(WorkflowRunState.Cancelled);
        run.Steps.Select(static s => s.Name).Should().Equal("charge", "@undo:charge");
        run.Steps[0].State.Should().Be(WorkflowStepState.Failed);
        Steps.CallsOf(gated).Should().ContainSingle();
        Steps.CallsOf(undoTag).Select(static c => c.Number).Should().Equal([-1], "the undo of a failed step gets no answer");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0083_FR028_AStepThatStopsWhenItIsAskedTo_HasNoRecord_AndIsNotTakenBack(bool undo) {
        var tag = Tag();
        var undoTag = tag + "-undo";
        var gated = tag + "-gated";
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("before", new WriteStep(input.Tag, 1), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            await run.StepAsync("notify", new OnceStep(gated, 2), undo: r => new ReadStep(undoTag, r?.Number ?? -1));
            return Result.Success();
        });

        var (_, run) = await CancelDuringAsync(tag, gated, undo, told: true, static call => {
            call.Token.ThrowIfCancellationRequested();
            return new StepValue(call.Tag, call.Number);
        });

        run.State.Should().Be(WorkflowRunState.Cancelled);
        run.Error!.Code.Should().Be(WorkflowErrors.Cancelled);
        run.Steps.Select(static s => s.Name).Should().Equal(undo ? ["before", "@undo:before"] : ["before"]);
        Steps.CallsOf(gated).Should().ContainSingle("a cancelled run does not try the step again");
        Steps.CallsOf(undoTag).Select(static c => c.Number).Should().Equal(undo ? [1] : []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0083_FR028_ACancelInAUnitOfWorkThatRollsBack_ChangesNothing(bool undo) {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, ApprovedOrNot);
        var start = await StartAsync(host, tag, "uow:1");
        await DrainAsync(host);

        await using (var scope = host.CreateScope()) {
            await using var work = await scope.UnitOfWork.BeginAsync(default, Ct);
            (await scope.Get<IWorkflows>().CancelAsync(start.RunId, undo, Ct))
                .Should().Be(undo ? WorkflowCancelOutcome.Undoing : WorkflowCancelOutcome.Cancelled);
            await work.RollbackAsync(Ct);
        }

        (await host.DueAtAsync(start.RunId)).Should().Be(Start.AddDays(3));
        (await host.ValueAsync<long>(
                $"SELECT count(*) FROM elarion_workflow_runs WHERE id = {start.RunId} AND cancel_mode IS NULL"))
            .Should().Be(1, "the run holds no cancel");
        (await DrainAsync(host)).Should().BeEmpty();

        (await SignalAsync(host, "uow:1")).Should().Be(WorkflowSignalOutcome.Accepted);
        await DrainAsync(host);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0083_FR028_ACancelThatCommitsBetweenTheAdvancesLastLookAndItsEnd_IsNotLost(bool undo) {
        Assert.SkipUnless(IsPostgreSql, "SQLite has one writer: another cannot commit once the end's transaction is open.");
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var undoTag = tag + "-undo";
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("reserve", new ReadStep(input.Tag, 1), undo: _ => new ReadStep(undoTag, 1));
            return await ApprovedOrNot(input, run);
        });
        var start = await StartAsync(host, tag, "race:1");
        var race = new BeforeTheNextLock(start.RunId, "@signal:approval#1",
            () => Task.Run(() => CancelAsync(host, start.RunId, undo)).GetAwaiter().GetResult());

        IReadOnlyList<DrainReport> reports;
        using (SqlCommandListeners.Add(race))
            reports = await DrainAsync(host);

        race.Fired.Should().BeTrue("a cancel committed after the advance's last hold and before its end was written");
        // Without the end's look the run would wait for its timeout, three days; the same drain found it due.
        reports.Should().HaveCount(2);
        reports[1].Error!.Code.Should().Be(WorkflowErrors.Cancelled);
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Cancelled);
        Steps.CallsOf(undoTag).Should().HaveCount(undo ? 1 : 0);
    }

    [Fact]
    public async Task Spec0083_FR028_ACancelOfAnEndedRun_AnswersAlreadyEnded_AndOfNoRun_NotFound_ByIdAndByKey() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static (_, _) => ValueTask.FromResult(Result.Success()));
        var ended = await StartAsync(host, tag, "ended:1");
        await DrainAsync(host);
        var waitingTag = Tag();
        WorkflowScripts.On(waitingTag, ApprovedOrNot);
        await StartAsync(host, waitingTag, "open:1");
        await DrainAsync(host);

        (await CancelAsync(host, ended.RunId, undo: false)).Should().Be(WorkflowCancelOutcome.AlreadyEnded);
        (await CancelAsync(host, ended.RunId, undo: true)).Should().Be(WorkflowCancelOutcome.AlreadyEnded);
        (await CancelByKeyAsync(host, "ended:1", undo: false)).Should().Be(WorkflowCancelOutcome.AlreadyEnded);
        (await CancelAsync(host, Guid.CreateVersion7(), undo: false)).Should().Be(WorkflowCancelOutcome.NotFound);
        (await CancelByKeyAsync(host, "nobody:1", undo: true)).Should().Be(WorkflowCancelOutcome.NotFound);
        (await GetAsync(host, ended.RunId))!.State.Should().Be(WorkflowRunState.Succeeded, "nothing changed");

        (await CancelByKeyAsync(host, "open:1", undo: false)).Should().Be(WorkflowCancelOutcome.Cancelled);
        (await CancelByKeyAsync(host, "open:1", undo: false)).Should().Be(WorkflowCancelOutcome.AlreadyEnded);
    }

    [Fact]
    public async Task Spec0083_FR007_FR028_ARun_IsCancelledInItsTenantOnly() {
        var host = await WorkflowHostAsync(static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        var tag = Tag();
        WorkflowScripts.On(tag, ApprovedOrNot);
        var start = await StartAsync(host, tag, "tenant:1", tenant: "acme");
        await DrainAsync(host);

        (await CancelAsync(host, start.RunId, undo: false, tenant: "globex")).Should().Be(WorkflowCancelOutcome.NotFound);
        (await CancelByKeyAsync(host, "tenant:1", undo: false, tenant: "globex")).Should().Be(WorkflowCancelOutcome.NotFound);
        (await CancelByKeyAsync(host, "tenant:1", undo: false)).Should().Be(WorkflowCancelOutcome.NotFound,
            "a run of a tenant is no run of the key outside it");
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Running);

        (await CancelByKeyAsync(host, "tenant:1", undo: true, tenant: "acme")).Should().Be(WorkflowCancelOutcome.Undoing);
        await DrainAsync(host);
        (await GetAsync(host, start.RunId, tenant: "acme"))!.State.Should().Be(WorkflowRunState.Cancelled);
    }

    private static async ValueTask<Result> ApprovedOrNot(ScriptInput input, IWorkflowRun run) {
        var approval = await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
        return approval is { Granted: true } ? Result.Success() : AppError.BusinessRule("The deployment was not approved.");
    }

    private Task<JobTestHost> WorkflowHostAsync(Action<IServiceCollection>? configure = null) {
        return HostAsync(configure: services => {
            services.AddSingleton<TimeProvider>(Clock);
            configure?.Invoke(services);
            WorkflowTestRegistration.Add(services, Steps);
        });
    }

    // Cancels the run while its step of the tag runs, which then answers. A step that is told gets its token cancelled first, as
    // on the node whose worker runs it. One that is not told ends before the node learns of the request: a drain would learn it
    // from the renewal of its lease, and that is too far away to come.
    private async Task<(JobTestHost Host, WorkflowRunInfo Run)> CancelDuringAsync(string tag, string gated, bool undo, bool told,
        Func<StepCall, Result<StepValue>> answer) {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Steps.On(gated, async call => {
            reached.TrySetResult();
            await release.Task;
            if (told) await call.StopRequestedAsync();
            return answer(call);
        });
        var host = await HostAsync(configure: services => {
            WorkflowTestRegistration.Add(services, Steps, drain: !told);
            services.Configure<QueuesOptions>(static options => options.LeaseDuration = TimeSpan.FromHours(1));
        });
        if (told) await host.StartWorkerAsync();
        var start = await StartAsync(host, tag, "stop:1");
        var drain = told ? Task.CompletedTask : Task.Run(() => DrainAsync(host), Ct);
        await reached.Task.WaitAsync(Wait.Default, Ct);

        var outcome = await CancelAsync(host, start.RunId, undo);
        release.TrySetResult();
        await drain;

        outcome.Should().Be(WorkflowCancelOutcome.StopRequested);
        WorkflowRunInfo? run = null;
        await Wait.UntilAsync(async () => (run = await GetAsync(host, start.RunId))!.State != WorkflowRunState.Running, null,
            () => $"the run is {run?.State} after {run?.Advances} advance(s), error {run?.Error?.Message}");
        return (host, run!);
    }

    private static Guid StepIdOf(Guid runId, string name) {
        return Elarion.Workflows.StepIds.Of(runId, name);
    }

    private static async Task<WorkflowStart> StartAsync(JobTestHost host, string tag, string key, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
    }

    private static async Task<WorkflowCancelOutcome> CancelAsync(JobTestHost host, Guid runId, bool undo,
        string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().CancelAsync(runId, undo, Ct);
    }

    private static async Task<WorkflowCancelOutcome> CancelByKeyAsync(JobTestHost host, string key, bool undo,
        string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().CancelAsync<ScriptedWorkflow>(key, undo, Ct);
    }

    private static async Task<WorkflowSignalOutcome> SignalAsync(JobTestHost host, string key) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().SignalAsync(ScriptedWorkflow.Approval, key, new Approval(true), Ct);
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static async Task<IReadOnlyList<DrainReport>> DrainAsync(JobTestHost host) {
        return await host.DrainDueAsync();
    }

    private static Task<int> PauseAsync(JobTestHost host, string queue) {
        return host.ExecuteAsync(
            $"INSERT INTO elarion_queue_states (queue, paused_on_utc) VALUES ({queue}, {DateTimeOffset.UtcNow})");
    }
}
