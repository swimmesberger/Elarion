using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>Waiting for signals and time (spec 0083, FR-017 to FR-022) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowWaitTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowWaitTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Waiting for signals and time (spec 0083, FR-017 to FR-022) on SQLite.</summary>
public sealed class SqliteWorkflowWaitTests(SqliteJobStoreFixture fixture)
    : WorkflowWaitTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// Waiting (spec 0083, FR-017 to FR-022): a run waits for a signal until a timeout, or for a time, as a job that is not
/// due before then and holds nothing; a signal is kept until a wait takes it, in the order sent, and makes a waiting run
/// due in the transaction that sends it. On a fresh database per test, with a fake clock, the runs advancing on the test
/// support's drain with the test host's replay check.
/// </summary>
public abstract class WorkflowWaitTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private StepScript Steps { get; } = new();

    private FakeTimeProvider Clock { get; } = new(Start);

    [Fact]
    public async Task Spec0083_FR018_FR020_ARunWaitsForASignal_AndGoesOnWithItsValue_WhenACommandSendsIt() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var seen = new ConcurrentQueue<Approval?>();
        WorkflowScripts.On(tag, async (input, run) => {
            var approval = await run.WaitAsync(ScriptedWorkflow.Approval, timeout: TimeSpan.FromDays(3));
            seen.Enqueue(approval);
            if (approval is not { Granted: true }) return AppError.BusinessRule("The deployment was not approved.");

            var deployed = await run.StepAsync("deploy", new ReadStep(input.Tag));
            return deployed.IsSuccess ? Result.Success() : deployed.Error;
        });
        var start = await StartAsync(host, tag, "stack:1");

        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();

        var waiting = await host.GetAsync(start.RunId);
        waiting.State.Should().Be(JobState.Waiting);
        waiting.DueAt.Should().Be(Start.AddDays(3), "the run is due by itself at the wait's timeout");
        var wait = (await GetAsync(host, start.RunId))!.Steps.Should().ContainSingle().Subject;
        wait.Name.Should().Be("@signal:approval#1");
        wait.State.Should().Be(WorkflowStepState.Waiting);
        wait.Until.Should().Be(Start.AddDays(3));
        seen.Should().BeEmpty("the method waits");

        Clock.Advance(TimeSpan.FromDays(1));
        (await SignalAsync(host, "stack:1", new Approval(true, "ops"))).Should().Be(WorkflowSignalOutcome.Accepted);

        (await host.GetAsync(start.RunId)).DueAt.Should().Be(Clock.GetUtcNow(), "the signal made the run due as it committed");
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("@signal:approval#1", WorkflowStepState.Succeeded), ("deploy", WorkflowStepState.Succeeded));
        run.Steps[0].Answer.Should().Contain("ops");
        seen.Should().NotBeEmpty().And.OnlyContain(static a => a != null && a.Granted && a.By == "ops");
        Steps.CallsOf(tag).Should().ContainSingle();
        (await SignalRowsAsync(host)).Should().Be(0, "the wait took the signal");
    }

    [Fact]
    public async Task Spec0083_FR018_ATimeoutThatPasses_AnswersNothing_AndTheMethodDecides() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var reminder = tag + "-reminder";
        WorkflowScripts.On(tag, async (_, run) => {
            var approval = await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            if (approval is not null) return Result.Success();

            var reminded = await run.StepAsync("remind", new ReadStep(reminder));
            return reminded.IsSuccess ? Result.Success() : reminded.Error;
        });
        var start = await StartAsync(host, tag, "timeout:1");
        await DrainAsync(host);

        Clock.Advance(TimeSpan.FromDays(3) - TimeSpan.FromSeconds(1));
        (await DrainAsync(host)).Should().BeEmpty("the timeout has not passed");
        Clock.Advance(TimeSpan.FromSeconds(1));
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded, "a wait that times out does not fail the run by itself");
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("@signal:approval#1", WorkflowStepState.TimedOut), ("remind", WorkflowStepState.Succeeded));
        run.Steps[0].Answer.Should().BeNull();
        Steps.CallsOf(reminder).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0083_FR019_SignalsSentBeforeTheWaits_AreKept_AndTakenInTheOrderSent_ByTwoWaitsRecordedApart() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var seen = new ConcurrentQueue<(string?, string?)>();
        WorkflowScripts.On(tag, async (_, run) => {
            await run.DelayAsync(TimeSpan.FromHours(1));
            var first = await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(1));
            var second = await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(1));
            seen.Enqueue((first?.By, second?.By));
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "kept:1");
        await DrainAsync(host);

        (await SignalAsync(host, "kept:1", new Approval(true, "first"))).Should().Be(WorkflowSignalOutcome.Accepted);
        (await SignalAsync(host, "kept:1", new Approval(true, "second"))).Should().Be(WorkflowSignalOutcome.Accepted);
        (await DrainAsync(host)).Should().ContainSingle("the signal woke the run, whose delay had not passed")
            .Which.Error.Should().BeNull();
        (await host.GetAsync(start.RunId)).DueAt.Should().Be(Start.AddHours(1), "the run waits for its delay again");
        (await SignalRowsAsync(host)).Should().Be(2, "the run keeps both signals");

        Clock.Advance(TimeSpan.FromHours(1));
        (await DrainAsync(host)).Should().ContainSingle("both waits were answered at once by the kept signals");

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Select(static s => s.Name).Should().Equal("@delay#1", "@signal:approval#1", "@signal:approval#2");
        run.Steps[1].Answer.Should().Contain("first");
        run.Steps[2].Answer.Should().Contain("second");
        seen.Should().NotBeEmpty().And.OnlyContain(static s => s.Item1 == "first" && s.Item2 == "second");
        (await SignalRowsAsync(host)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0083_FR020_ASignalInAUnitOfWorkThatRollsBack_SendsNothing_AndOneThatCommits_WakesTheRun() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, ApprovedOrNot);
        var start = await StartAsync(host, tag, "uow:1");
        await DrainAsync(host);

        await using (var scope = host.CreateScope()) {
            await using var work = await scope.UnitOfWork.BeginAsync(default, Ct);
            (await scope.Get<IWorkflows>().SignalAsync(ScriptedWorkflow.Approval, "uow:1", new Approval(true), Ct))
                .Should().Be(WorkflowSignalOutcome.Accepted);
            await work.RollbackAsync(Ct);
        }

        (await SignalRowsAsync(host)).Should().Be(0, "the signal rolled back with the caller's transaction");
        (await host.GetAsync(start.RunId)).DueAt.Should().Be(Start.AddDays(3), "the wake-up rolled back too");
        (await DrainAsync(host)).Should().BeEmpty();

        await using (var scope = host.CreateScope()) {
            await using var work = await scope.UnitOfWork.BeginAsync(default, Ct);
            (await scope.Get<IWorkflows>().SignalAsync(ScriptedWorkflow.Approval, "uow:1", new Approval(true), Ct))
                .Should().Be(WorkflowSignalOutcome.Accepted);
            await work.CommitAsync(Ct);
        }

        await DrainAsync(host);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR020_ASignalThatCommitsBetweenTheAdvancesLastLookAndItsEnd_IsNotLost() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, ApprovedOrNot);
        var start = await StartAsync(host, tag, "race:1");
        var value = Json(host, new Approval(true, "racer"));
        var race = new SignalBeforeTheEnd(start.RunId, value);

        IReadOnlyList<JobAttemptReport> reports;
        using (SqlCommandListeners.Add(race))
            reports = await DrainAsync(host);

        race.Fired.Should().BeTrue("a signal committed after the advance found none and before its end was written");
        // Without the end's look the run would wait for its timeout, three days; the same drain found it due.
        reports.Should().HaveCount(2).And.OnlyContain(static r => r.Error == null);
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Should().ContainSingle().Which.Answer.Should().Contain("racer");
    }

    [Fact]
    public async Task Spec0083_FR020_ASignalThatHoldsTheRunWhileTheAdvanceEnds_IsSeenByTheEnd() {
        Assert.SkipUnless(IsPostgreSql, "Only PostgreSQL lets a sender hold the run's row while the advance's end waits for it; "
                                        + "SQLite has one writer, so the two never overlap.");
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, ApprovedOrNot);
        var start = await StartAsync(host, tag, "held:1");
        using var gate = new PauseBeforeTheEnd(start.RunId);

        using (SqlCommandListeners.Add(gate)) {
            var drain = Task.Run(() => DrainAsync(host), Ct);
            await Wait.UntilAsync(() => gate.Reached, null, () => "the advance did not reach its end");

            await using var scope = host.CreateScope();
            await using var work = await scope.UnitOfWork.BeginAsync(default, Ct);
            (await scope.Get<IWorkflows>().SignalAsync(ScriptedWorkflow.Approval, "held:1", new Approval(true, "holder"), Ct))
                .Should().Be(WorkflowSignalOutcome.Accepted, "the run is open; it is advancing");
            gate.Release();
            await Wait.UntilAsync(async () => await host.ValueAsync<long>(
                    $"""
                     SELECT count(*) FROM pg_stat_activity
                     WHERE wait_event_type = {"Lock"} AND query LIKE {"SELECT id FROM elarion_jobs WHERE id =%"}
                     """) > 0,
                null, () => "the advance's end did not wait for the sender's lock on the run");
            await work.CommitAsync(Ct);

            var reports = await drain;
            reports.Should().HaveCount(2, "the end saw the signal once the sender committed, and left the run due");
        }

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Should().ContainSingle().Which.Answer.Should().Contain("holder");
    }

    [Fact]
    public async Task Spec0083_FR020_ASignalToAKeyWithoutARun_OrToAnEndedRun_AnswersSo_AndKeepsNothing() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static (_, _) => ValueTask.FromResult(Result.Success()));
        var ended = await StartAsync(host, tag, "ended:1");
        await DrainAsync(host);
        var waitingTag = Tag();
        WorkflowScripts.On(waitingTag, ApprovedOrNot);
        var open = await StartAsync(host, waitingTag, "open:1");
        await DrainAsync(host);

        (await SignalAsync(host, "nobody:1", new Approval(true))).Should().Be(WorkflowSignalOutcome.NoSuchRun);
        (await SignalAsync(host, "ended:1", new Approval(true))).Should().Be(WorkflowSignalOutcome.Finished);
        (await SignalByIdAsync(host, Guid.CreateVersion7(), new Approval(true))).Should().Be(WorkflowSignalOutcome.NoSuchRun);
        (await SignalByIdAsync(host, ended.RunId, new Approval(true))).Should().Be(WorkflowSignalOutcome.Finished);
        (await SignalRowsAsync(host)).Should().Be(0, "nothing is kept for a run that is not open");

        (await SignalByIdAsync(host, open.RunId, new Approval(true))).Should().Be(WorkflowSignalOutcome.Accepted);
        await DrainAsync(host);
        (await GetAsync(host, open.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR017_ASignalNoWorkflowDeclares_OrOneOfAnotherWorkflow_IsRefusedByName() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, ApprovedOrNot);
        await using var scope = host.CreateScope();
        var workflows = scope.Get<IWorkflows>();
        var other = await workflows.StartAsync<RenamedWorkflow, ScriptInput>(new ScriptInput(tag), "other:1", Ct);

        var stray = () => workflows.SignalAsync(StraySignals.Stray, "other:1", new Approval(true), Ct).AsTask();
        var elsewhere = () => workflows.SignalAsync(ScriptedWorkflow.Approval, other.RunId, new Approval(true), Ct).AsTask();

        (await stray.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("'stray'").And.Contain("declared by no composed workflow");
        (await elsewhere.Should().ThrowAsync<ArgumentException>()).Which.Message
            .Should().Contain("'approval'").And.Contain(WorkflowTestRegistration.Renamed);
    }

    [Fact]
    public async Task Spec0083_FR017_AWaitForASignalItsWorkflowDoesNotDeclare_FailsTheRun_NamingTheSignal() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (_, run) => {
            await run.WaitAsync(StraySignals.Stray, TimeSpan.FromDays(1));
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "stray:1");

        var error = (await DrainAsync(host)).Should().ContainSingle().Which.Error!;

        error.Code.Should().Be(WorkflowErrors.SignalUndeclared);
        error.Message.Should().Contain("'stray'").And.Contain(WorkflowTestRegistration.Scripted);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Failed);
    }

    [Fact]
    public async Task Spec0083_FR021_ARunThatSleepsUntilTomorrowEight_GoesOnAtEight_OnANodeThatRestarted() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var eight = new DateTimeOffset(Start.UtcDateTime.Date.AddDays(1).AddHours(8), TimeSpan.Zero);
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.DelayUntilAsync(new DateTimeOffset(run.StartedAt.UtcDateTime.Date.AddDays(1).AddHours(8), TimeSpan.Zero));
            var deployed = await run.StepAsync("deploy", new ReadStep(input.Tag));
            return deployed.IsSuccess ? Result.Success() : deployed.Error;
        });
        var start = await StartAsync(host, tag, "night:1");
        await DrainAsync(host);
        (await host.GetAsync(start.RunId)).DueAt.Should().Be(eight);

        // Every node restarted: a node with nothing in memory, on the same database and clock.
        var restarted = Peer(host, services => {
            services.AddSingleton<TimeProvider>(Clock);
            WorkflowTestRegistration.Add(services, Steps);
        });
        Clock.SetUtcNow(eight.AddSeconds(-1));
        (await DrainAsync(restarted)).Should().BeEmpty("it is not eight yet");
        Clock.SetUtcNow(eight);
        (await DrainAsync(restarted)).Should().ContainSingle().Which.Error.Should().BeNull();

        var run = await GetAsync(restarted, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("@delay#1", WorkflowStepState.Succeeded), ("deploy", WorkflowStepState.Succeeded));
        run.Steps[0].Until.Should().Be(eight);
        Steps.CallsOf(tag).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0083_FR021_ATimeThatHasPassed_AndADelayOfZero_GoOnAtOnce_InTheSameAdvance() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.DelayUntilAsync(run.StartedAt.AddHours(-1));
            await run.DelayAsync(TimeSpan.Zero);
            var after = await run.StepAsync("after", new ReadStep(input.Tag));
            return after.IsSuccess ? Result.Success() : after.Error;
        });
        var start = await StartAsync(host, tag, "past:1");

        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Select(static s => (s.Name, s.State, s.Until)).Should().Equal(
            ("@delay#1", WorkflowStepState.Succeeded, Start.AddHours(-1)),
            ("@delay#2", WorkflowStepState.Succeeded, Start),
            ("after", WorkflowStepState.Succeeded, null));
    }

    [Fact]
    public async Task Spec0083_FR021_AReplayBeforeTheDelayEnds_WaitsForTheInstantRecordedFirst() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.DelayAsync(TimeSpan.FromHours(1));
            var after = await run.StepAsync("after", new ReadStep(input.Tag));
            return after.IsSuccess ? Result.Success() : after.Error;
        });
        var start = await StartAsync(host, tag, "replay:1");
        await DrainAsync(host);

        // A signal the method does not wait for wakes the run half way: its replay computes no new deadline.
        Clock.Advance(TimeSpan.FromMinutes(30));
        (await SignalAsync(host, "replay:1", new Approval(true))).Should().Be(WorkflowSignalOutcome.Accepted);
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();

        (await host.GetAsync(start.RunId)).DueAt.Should().Be(Start.AddHours(1), "not an hour after the replay");
        (await GetAsync(host, start.RunId))!.Steps.Should().ContainSingle().Which.Until.Should().Be(Start.AddHours(1));
        Steps.CallsOf(tag).Should().BeEmpty();

        Clock.Advance(TimeSpan.FromMinutes(30));
        await DrainAsync(host);
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        Steps.CallsOf(tag).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0083_FR022_ARunThatWaitsForASignalOrATime_HoldsNoMemory_AndNoAdvanceIsInProgress(bool delays) {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WeakReference? canary = null;
        WorkflowScripts.On(tag, async (_, run) => {
            var held = new object();
            canary ??= new WeakReference(held);
            if (delays)
                await run.DelayAsync(TimeSpan.FromDays(1));
            else
                await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(1));
            GC.KeepAlive(held);
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "memory:1");

        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();

        var waiting = await host.GetAsync(start.RunId);
        waiting.State.Should().Be(JobState.Waiting);
        waiting.DueAt.Should().Be(Start.AddDays(1));
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"running"}"))
            .Should().Be(0, "no advance is in progress while the run waits");
        for (var i = 0; i < 10 && canary!.IsAlive; i++) {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10, Ct);
        }

        canary!.IsAlive.Should().BeFalse("nothing holds the method of a run that waits");
    }

    [Fact]
    public async Task Spec0083_FR007_ASignal_IsSentInTheRunsTenant() {
        var host = await WorkflowHostAsync(static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        var tag = Tag();
        WorkflowScripts.On(tag, ApprovedOrNot);
        var start = await StartAsync(host, tag, "tenant:1", tenant: "acme");
        await DrainAsync(host);

        (await SignalAsync(host, "tenant:1", new Approval(true), tenant: "globex")).Should().Be(WorkflowSignalOutcome.NoSuchRun);
        (await SignalAsync(host, "tenant:1", new Approval(true))).Should().Be(WorkflowSignalOutcome.NoSuchRun,
            "a run of a tenant is no run of the key outside it");
        (await SignalByIdAsync(host, start.RunId, new Approval(true), tenant: "globex")).Should().Be(WorkflowSignalOutcome.NoSuchRun);
        (await SignalRowsAsync(host)).Should().Be(0);
        (await SignalAsync(host, "tenant:1", new Approval(true), tenant: "acme")).Should().Be(WorkflowSignalOutcome.Accepted);
        await DrainAsync(host);

        (await GetAsync(host, start.RunId, tenant: "acme"))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR014_AStepNameThatStartsWithTheMarkOfWaits_IsRefused() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.StepAsync("@signal:approval#1", new ReadStep(input.Tag));
            return Result.Success();
        });
        await StartAsync(host, tag, "mark:1");

        var report = (await DrainAsync(host)).Should().ContainSingle().Subject;

        report.Error!.Message.Should().Contain("'@signal:approval#1'").And.Contain("starts with '@'");
        Steps.CallsOf(tag).Should().BeEmpty();
    }

    [Fact]
    public void Spec0083_FR017_ASignalsName_FollowsTheRulesOfAStoredName() {
        new Signal<Approval>("stacks.approval-2").Name.Should().Be("stacks.approval-2");
        var empty = () => new Signal<Approval>("");
        var spaced = () => new Signal<Approval>("an approval");
        var tooLong = () => new Signal<Approval>(new string('a', Signal.MaxNameLength + 1));

        empty.Should().Throw<ArgumentException>().WithMessage("*empty*");
        spaced.Should().Throw<ArgumentException>().WithMessage("*' ' is not allowed*");
        tooLong.Should().Throw<ArgumentException>().WithMessage("*longer than 100*");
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

    private static async Task<WorkflowStart> StartAsync(JobTestHost host, string tag, string key, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
    }

    private static async Task<WorkflowSignalOutcome> SignalAsync(JobTestHost host, string key, Approval value,
        string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().SignalAsync(ScriptedWorkflow.Approval, key, value, Ct);
    }

    private static async Task<WorkflowSignalOutcome> SignalByIdAsync(JobTestHost host, Guid runId, Approval value,
        string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().SignalAsync(ScriptedWorkflow.Approval, runId, value, Ct);
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static async Task<IReadOnlyList<JobAttemptReport>> DrainAsync(JobTestHost host) {
        return await host.Services.GetRequiredService<IJobTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }

    private static Task<long> SignalRowsAsync(JobTestHost host) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_signals");
    }

    // A signal's value as the store keeps it, with the host's metadata.
    private static string Json(JobTestHost host, Approval value) {
        var json = host.Services.GetRequiredService<IElarionJsonSerialization>();
        return JsonSerializer.Serialize(value, json.GetTypeInfo<Approval>());
    }

    private static bool Names(DbCommand command, Guid id) {
        var text = id.ToString();
        foreach (DbParameter parameter in command.Parameters)
            if (parameter.Value is Guid guid ? guid == id
                : string.Equals(parameter.Value?.ToString(), text, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    // The statement that begins the end of an advance that waits for a signal: the lock of the run's own row.
    private static bool IsTheEndsLock(DbCommand command, Guid runId) {
        return command.CommandText.StartsWith("SELECT id FROM elarion_jobs WHERE id =", StringComparison.Ordinal)
               && Names(command, runId);
    }

    // Writes a signal in the end's own transaction, just before the end locks the run: as a signal that committed after
    // the advance found none and before the end was written. Its wake-up found the run still running.
    private sealed class SignalBeforeTheEnd(Guid runId, string value) : ISqlCommandListener {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public void OnCommand(DbCommand command) {
            try {
                if (!IsTheEndsLock(command, runId) || Interlocked.Exchange(ref _fired, 1) == 1) return;

                using var signal = command.Connection!.CreateCommand();
                signal.Transaction = command.Transaction;
                signal.CommandText =
                    """
                    INSERT INTO elarion_workflow_signals (run_id, name, value, sent_on_utc)
                    SELECT id, 'approval', @value, enqueued_on_utc FROM elarion_jobs WHERE id = @id
                    """;
                var id = signal.CreateParameter();
                id.ParameterName = "id";
                id.Value = command.Parameters[0].Value;
                signal.Parameters.Add(id);
                var json = signal.CreateParameter();
                json.ParameterName = "value";
                json.Value = value;
                signal.Parameters.Add(json);
                signal.ExecuteNonQuery();
            }
            catch {
                // A listener of every command of the process never throws into another test's statement.
            }
        }
    }

    // Holds the end of an advance just before it locks the run, until the test releases it.
    private sealed class PauseBeforeTheEnd(Guid runId) : ISqlCommandListener, IDisposable {
        private readonly ManualResetEventSlim _release = new();
        private int _reached;

        public bool Reached => Volatile.Read(ref _reached) == 1;

        public void OnCommand(DbCommand command) {
            if (!IsTheEndsLock(command, runId) || Interlocked.Exchange(ref _reached, 1) == 1) return;

            _release.Wait(Wait.Default);
        }

        public void Release() {
            _release.Set();
        }

        public void Dispose() {
            _release.Set();
            _release.Dispose();
        }
    }
}
