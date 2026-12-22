using System.Collections.Concurrent;
using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>Steps that run as jobs (spec 0083, FR-012) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowJobStepTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowJobStepTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Steps that run as jobs (spec 0083, FR-012) on SQLite.</summary>
public sealed class SqliteWorkflowJobStepTests(SqliteJobStoreFixture fixture)
    : WorkflowJobStepTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// Steps that run as jobs (spec 0083, FR-012, FR-022): a step whose handler is a <c>[Job]</c> is enqueued as that job,
/// under the step's id and with the run's job as its parent; the run waits, not due, and the job's end makes it due in the
/// statement that ends the job, so the next advance records the job's answer and goes on. On a fresh database per test;
/// the runs advance on the test support's drain, with the test host's replay check, unless a test starts a worker.
/// </summary>
public abstract class WorkflowJobStepTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private StepScript Steps { get; } = new();

    [Fact]
    public async Task Spec0083_FR012_AStepThatIsAJob_RunsAsThatJob_WithItsQueueKeyAndRetries_AndTheRunGoesOnWithItsAnswer() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var attempts = 0;
        Steps.On(tag, call => Task.FromResult(Interlocked.Increment(ref attempts) == 1
            ? Result<StepValue>.Failure(AppError.Internal("The index is busy."))
            : Result<StepValue>.Success(new StepValue(call.Tag, 5))));
        var after = tag + "-after";
        WorkflowScripts.On(tag, async (input, run) => {
            var indexed = await run.StepAsync("index", new JobStep(input.Tag, 1));
            if (!indexed.IsSuccess) return indexed.Error;
            var next = await run.StepAsync("after", new ReadStep(after, indexed.Value.Number + 1));
            return next.IsSuccess ? Result.Success() : next.Error;
        });

        var start = await StartAsync(host, tag, "index:1");
        var reports = await DrainUntilEndedAsync(host, start.RunId);

        reports.Should().OnlyContain(static r => r.Error == null || r.Error.Message == "The index is busy.",
            "the replay check of every advance found the method fit its record");
        var stepId = StepIds.Of(start.RunId, "index");
        var job = await host.GetAsync(stepId);
        job.Name.Should().Be(WorkflowTestRegistration.StepJob, "the step ran as its job, under the step's id");
        job.Queue.Should().Be(WorkflowTestRegistration.StepQueue);
        job.Key.Should().Be("step:" + tag);
        job.State.Should().Be(JobState.Succeeded);
        job.Attempts.Should().Be(2, "the job's own retry policy retried it");
        (await ParentOfAsync(host, stepId)).Should().Be(start.RunId, "the job names the run it belongs to");
        Steps.CallsOf(tag).Should().HaveCount(2).And.OnlyContain(c => c.IsJob && c.JobId == stepId);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1, "the job's writes committed once, with its end");
        Steps.CallsOf(after).Should().ContainSingle().Which.Number.Should().Be(6, "the method got the job's answer");
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Advances.Should().Be(2, "one advance enqueued the job, one went on with its answer");
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("index", WorkflowStepState.Succeeded), ("after", WorkflowStepState.Succeeded));
        run.Steps[0].StepId.Should().Be(stepId);
        run.Steps[0].Answer.Should().Contain(tag).And.Contain("5");
    }

    [Fact]
    public async Task Spec0083_FR012_ANoTransactionStepJob_KeepsItsAnswer_ForTheRun() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        Steps.On(tag, static call => Task.FromResult(Result<StepValue>.Success(new StepValue(call.Tag, 41))));
        var seen = new ConcurrentBag<int>();
        WorkflowScripts.On(tag, async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            if (!mailed.IsSuccess) return mailed.Error;
            seen.Add(mailed.Value.Number);
            return Result.Success();
        });

        var start = await StartAsync(host, tag, "mail:1");
        await DrainUntilEndedAsync(host, start.RunId);

        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        seen.Should().NotBeEmpty().And.OnlyContain(static n => n == 41);
        (await host.GetAsync(StepIds.Of(start.RunId, "mail"))).Name.Should().Be(WorkflowTestRegistration.OnceStepJob);
    }

    [Fact]
    public async Task Spec0083_FR012_FR022_ARunThatWaitsForItsStepsJob_IsNotDue_HoldsNoMemory_AndNoAdvanceIsInProgress() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WeakReference? canary = null;
        WorkflowScripts.On(tag, async (input, run) => {
            var held = new object();
            canary ??= new WeakReference(held);
            var indexed = await run.StepAsync("index", new JobStep(input.Tag));
            GC.KeepAlive(held);
            return indexed.IsSuccess ? Result.Success() : indexed.Error;
        });
        await PauseAsync(host, WorkflowTestRegistration.StepQueue);

        var start = await StartAsync(host, tag, "wait:1");
        var reports = await DrainAsync(host);

        reports.Should().ContainSingle("the advance enqueued the job and ended").Which.Error.Should().BeNull();
        var waiting = await host.GetAsync(start.RunId);
        waiting.State.Should().Be(JobState.Waiting);
        waiting.DueAt.Should().Be(JobStatements.NotDue, "no clock makes the run due: only its job's end does");
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"running"}"))
            .Should().Be(0, "no advance is in progress while the run waits");
        (await host.GetAsync(StepIds.Of(start.RunId, "index"))).State.Should().Be(JobState.Waiting);
        var run = await GetAsync(host, start.RunId);
        run!.Steps.Should().ContainSingle().Which.State.Should().Be(WorkflowStepState.Waiting);
        for (var i = 0; i < 10 && canary!.IsAlive; i++) {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10, Ct);
        }

        canary!.IsAlive.Should().BeFalse("nothing holds the method of a run that waits for its step's job");

        await ResumeAsync(host, WorkflowTestRegistration.StepQueue);
        await DrainAsync(host);

        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR012_ACrashAfterTheEnqueue_BeforeTheAdvanceEnded_DoesNotEnqueueTwice() {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps, drain: false));
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var indexed = await run.StepAsync("index", new JobStep(input.Tag, 1));
            return indexed.IsSuccess ? Result.Success() : indexed.Error;
        });
        await PauseAsync(host, WorkflowTestRegistration.StepQueue);
        var start = await StartAsync(host, tag, "crash:1");
        var crash = new CrashAtTheWait(start.RunId, host.Crash);

        using (SqlCommandListeners.Add(crash)) {
            await host.StartWorkerAsync();
            await Wait.UntilAsync(() => crash.Fired, null, () => "the advance did not reach the write of its wait");
        }

        await ResumeAsync(host, WorkflowTestRegistration.StepQueue);
        var peer = await RunningPeerAsync(host, services => WorkflowTestRegistration.Add(services, Steps, drain: false));
        var run = await WaitForRunAsync(peer, start.RunId, static r => r.State != WorkflowRunState.Running);

        run.State.Should().Be(WorkflowRunState.Succeeded);
        run.Advances.Should().BeGreaterThanOrEqualTo(2, "the peer took the crashed advance over");
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE name = {WorkflowTestRegistration.StepJob}"))
            .Should().Be(1, "the replay found the step's waiting record and its job, and enqueued nothing");
        Steps.CallsOf(tag).Should().ContainSingle();
        run.Steps.Should().ContainSingle().Which.State.Should().Be(WorkflowStepState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR012_FR013_AStepJobThatFailedForGood_AnswersAFailedResult_AndTheMethodDecides() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        Steps.On(tag, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The index is unknown."))));
        var seen = new ConcurrentBag<AppError>();
        var fallback = tag + "-fallback";
        WorkflowScripts.On(tag, async (input, run) => {
            var indexed = await run.StepAsync("index", new JobStep(input.Tag));
            if (indexed.IsSuccess) return Result.Success();
            seen.Add(indexed.Error);
            var next = await run.StepAsync("fallback", new ReadStep(fallback));
            return next.IsSuccess ? Result.Success() : next.Error;
        });

        var start = await StartAsync(host, tag, "fail:1");
        await DrainUntilEndedAsync(host, start.RunId);

        var job = await host.GetAsync(StepIds.Of(start.RunId, "index"));
        job.State.Should().Be(JobState.Failed);
        job.Attempts.Should().Be(1, "a validation error is not tried again");
        seen.Should().NotBeEmpty().And.OnlyContain(static e => e.Kind == ErrorKind.Validation && e.Message == "The index is unknown.");
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded, "the method handled the failure with an if");
        run.Steps[0].State.Should().Be(WorkflowStepState.Failed);
        run.Steps[0].Error!.Message.Should().Be("The index is unknown.");
        Steps.CallsOf(fallback).Should().ContainSingle();
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0, "the failed job rolled back its writes");
    }

    [Fact]
    public async Task Spec0083_FR012_TheJobsEndAndTheWakeUp_CommitTogether_AndAnotherNodeGoesOnWithACancelledAnswer() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var seen = new ConcurrentBag<AppError>();
        WorkflowScripts.On(tag, async (input, run) => {
            var indexed = await run.StepAsync("index", new JobStep(input.Tag));
            if (!indexed.IsSuccess) seen.Add(indexed.Error);
            return Result.Success();
        });
        await PauseAsync(host, WorkflowTestRegistration.StepQueue);
        var start = await StartAsync(host, tag, "cancel:1");
        await DrainAsync(host);
        var stepId = StepIds.Of(start.RunId, "index");

        await using (var scope = host.CreateScope()) {
            await using var work = await scope.UnitOfWork.BeginAsync(default, Ct);
            (await scope.Get<IJobs>().CancelAsync(stepId, Ct)).Should().Be(JobCancelOutcome.Cancelled);
            await work.RollbackAsync(Ct);
        }

        (await host.GetAsync(stepId)).State.Should().Be(JobState.Waiting);
        (await host.GetAsync(start.RunId)).DueAt.Should().Be(JobStatements.NotDue, "the end rolled back, and its wake-up too");

        await using (var scope = host.CreateScope())
            (await scope.Get<IJobs>().CancelAsync(stepId, Ct)).Should().Be(JobCancelOutcome.Cancelled);

        var cancelled = await host.GetAsync(stepId);
        cancelled.State.Should().Be(JobState.Cancelled);
        (await host.GetAsync(start.RunId)).DueAt.Should().Be(cancelled.EndedAt!.Value,
            "the run was made due in the statement that ended its step's job");

        // A node that saw none of it, with nothing in memory: the run is due by its row alone.
        var peer = Peer(host, services => WorkflowTestRegistration.Add(services, Steps));
        await DrainAsync(peer);

        var run = await GetAsync(peer, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps[0].State.Should().Be(WorkflowStepState.Failed);
        run.Steps[0].Error!.Code.Should().Be(WorkflowErrors.StepCancelled);
        seen.Should().NotBeEmpty().And.OnlyContain(static e => e.Code == WorkflowErrors.StepCancelled);
        Steps.CallsOf(tag).Should().BeEmpty("the cancelled job never ran");
    }

    [Fact]
    public async Task Spec0083_FR012_AStepJobThatEndsBeforeTheRunsWaitIsWritten_StillWakesTheRun() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var indexed = await run.StepAsync("index", new JobStep(input.Tag));
            return indexed.IsSuccess ? Result.Success() : indexed.Error;
        });
        await PauseAsync(host, WorkflowTestRegistration.StepQueue);
        var start = await StartAsync(host, tag, "race:1");
        var stepId = StepIds.Of(start.RunId, "index");
        var race = new EndBeforeTheWait(stepId);

        using (SqlCommandListeners.Add(race))
            await DrainAsync(host);

        race.Fired.Should().BeTrue("the job ended after the advance committed it and before the run's wait was written");
        (await host.GetAsync(stepId)).State.Should().Be(JobState.Cancelled);
        // Without the wake-up the run would wait, never due; the same drain found it due and went on.
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed, "the method answered the step's failure");
        run.Advances.Should().Be(2);
        run.Error!.Code.Should().Be(WorkflowErrors.StepCancelled);
        run.Steps.Should().ContainSingle().Which.Error!.Code.Should().Be(WorkflowErrors.StepCancelled);
    }

    [Fact]
    public async Task Spec0083_FR012_AnEnqueueAnsweredByAWaitingJobOfTheKey_EnqueuesNothing_AndTheStepFails() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var seen = new ConcurrentBag<AppError>();
        WorkflowScripts.On(tag, async (input, run) => {
            var kept = await run.StepAsync("refresh", new KeepJobStep(input.Tag));
            if (!kept.IsSuccess) seen.Add(kept.Error);
            return Result.Success();
        });
        // A job of the step's key that waits, due only later, so the drain leaves it alone.
        var waiting = await host.EnqueueAsync(new KeepJobStep(tag, 9), new JobOptions { DueAt = DateTimeOffset.UtcNow.AddHours(1) });

        var start = await StartAsync(host, tag, "keep:1");
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Should().ContainSingle().Which.Error!.Code.Should().Be(WorkflowErrors.StepJobTaken);
        run.Steps[0].Error!.Message.Should().Contain("'refresh'").And.Contain(waiting.Id.ToString());
        seen.Should().NotBeEmpty().And.OnlyContain(static e => e.Code == WorkflowErrors.StepJobTaken);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE name = {WorkflowTestRegistration.KeepStepJob}"))
            .Should().Be(1, "nothing was enqueued for the step");
        (await ParentOfAsync(host, waiting.Id)).Should().BeNull("the waiting job was left as it was");
    }

    [Fact]
    public async Task Spec0083_FR012_FR007_AStepJob_RunsInTheTenantOfItsRun() {
        var host = await WorkflowHostAsync(static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var indexed = await run.StepAsync("index", new JobStep(input.Tag));
            return indexed.IsSuccess ? Result.Success() : indexed.Error;
        });

        var start = await StartAsync(host, tag, "tenant:1", tenant: "acme");
        await DrainUntilEndedAsync(host, start.RunId);

        Steps.CallsOf(tag).Should().ContainSingle().Which.TenantId.Should().Be("acme", "the job runs in the run's tenant");
        (await host.ValueAsync<string>($"SELECT tenant_id FROM elarion_jobs WHERE id = {StepIds.Of(start.RunId, "index")}"))
            .Should().Be("acme");
        (await GetAsync(host, start.RunId, tenant: "acme"))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0083_FR012_FR041_AMethodThatNamesItsJobStepOtherwiseOnReplay_FailsTheRunOnATestsDrain() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var calls = 0;
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync($"index-{Interlocked.Increment(ref calls)}", new JobStep(input.Tag));
            return Result.Success();
        });
        await PauseAsync(host, WorkflowTestRegistration.StepQueue);

        var start = await StartAsync(host, tag, "replay:1");
        var reports = await DrainAsync(host);

        var error = reports.Should().ContainSingle().Which.Error!;
        error.Code.Should().Be(WorkflowErrors.ReplayDiffers);
        error.Message.Should().Contain("'index-2'").And.Contain("'index-1'");
        (await GetAsync(host, start.RunId))!.State.Should().Be(WorkflowRunState.Failed);
    }

    private Task<JobTestHost> WorkflowHostAsync(Action<IServiceCollection>? configure = null) {
        return HostAsync(configure: services => {
            configure?.Invoke(services);
            WorkflowTestRegistration.Add(services, Steps);
        });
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
            () => $"run {runId} is {last?.State} after {last?.Advances} advance(s), error {last?.Error?.Message}");
        return last!;
    }

    private static async Task<IReadOnlyList<JobAttemptReport>> DrainAsync(JobTestHost host) {
        return await host.Services.GetRequiredService<IJobTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }

    // Drains until the run ended: a step's job that is retried waits for its policy's delay (ten milliseconds here).
    private static async Task<List<JobAttemptReport>> DrainUntilEndedAsync(JobTestHost host, Guid runId) {
        var reports = new List<JobAttemptReport>();
        for (var round = 0; round < 50; round++) {
            reports.AddRange(await DrainAsync(host));
            if ((await host.GetAsync(runId)).State is not (JobState.Waiting or JobState.Running)) return reports;

            await Task.Delay(20, Ct);
        }

        throw new InvalidOperationException($"The run {runId} did not end.");
    }

    private static Task<Guid?> ParentOfAsync(JobTestHost host, Guid jobId) {
        return host.ValueAsync<Guid?>($"SELECT parent_id FROM elarion_jobs WHERE id = {jobId}");
    }

    private static Task<int> PauseAsync(JobTestHost host, string queue) {
        return host.ExecuteAsync(
            $"INSERT INTO elarion_job_queue_pauses (queue, paused_on_utc) VALUES ({queue}, {DateTimeOffset.UtcNow})");
    }

    private static Task<int> ResumeAsync(JobTestHost host, string queue) {
        return host.ExecuteAsync($"DELETE FROM elarion_job_queue_pauses WHERE queue = {queue}");
    }

    private static bool Names(DbCommand command, Guid id) {
        var text = id.ToString();
        foreach (DbParameter parameter in command.Parameters)
            if (parameter.Value is Guid guid ? guid == id
                : string.Equals(parameter.Value?.ToString(), text, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    // Kills the node at the write that lets its run wait for its step's job, after the advance committed the job: the
    // statement runs, but nothing after it commits. Only this test's run is matched, so other tests' commands pass by.
    private sealed class CrashAtTheWait(Guid runId, Action crash) : ISqlCommandListener {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public void OnCommand(DbCommand command) {
            try {
                if (!command.CommandText.Contains("SET state =", StringComparison.Ordinal)
                    || !command.CommandText.Contains("due_on_utc =", StringComparison.Ordinal)
                    || !Names(command, runId) || !DueNever(command)
                    || Interlocked.Exchange(ref _fired, 1) == 1)
                    return;

                crash();
            }
            catch {
                // A listener of every command of the process never throws into another test's statement.
            }
        }

        private static bool DueNever(DbCommand command) {
            foreach (DbParameter parameter in command.Parameters)
                if (parameter.Value is DateTimeOffset due ? due == JobStatements.NotDue
                    : parameter.Value is DateTime time ? time.Year == JobStatements.NotDue.Year
                    : parameter.Value?.ToString()?.StartsWith("9999-01-01", StringComparison.Ordinal) == true)
                    return true;

            return false;
        }
    }

    // Ends the step's job just before the worker looks whether it ended, in the worker's own transaction: as an end that
    // committed between the advance's commit and the write of the run's wait. Its wake-up found the run still running.
    private sealed class EndBeforeTheWait(Guid stepId) : ISqlCommandListener {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public void OnCommand(DbCommand command) {
            try {
                if (!command.CommandText.StartsWith("SELECT state FROM", StringComparison.Ordinal) || !Names(command, stepId)
                    || Interlocked.Exchange(ref _fired, 1) == 1)
                    return;

                using var end = command.Connection!.CreateCommand();
                end.Transaction = command.Transaction;
                end.CommandText = "UPDATE elarion_jobs SET state = 'cancelled', ended_on_utc = due_on_utc WHERE id = @id";
                var id = end.CreateParameter();
                id.ParameterName = "id";
                id.Value = command.Parameters[0].Value;
                end.Parameters.Add(id);
                end.ExecuteNonQuery();
            }
            catch {
                // A listener of every command of the process never throws into another test's statement.
            }
        }
    }
}
