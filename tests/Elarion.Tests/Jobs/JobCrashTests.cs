using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A job's data changes once, whatever crashes (spec 0068, FR-021, FR-022, FR-033, FR-037, FR-038, SC-003): a worker
/// stopped before the claim, in the handler, before and after the commit; a <c>[NoTransaction]</c> job runs again with
/// its id; a job whose process died three times ends as interrupted; and many kills while many jobs run leave every
/// transactional job's effect exactly once.
/// </summary>
public abstract class JobCrashTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR033_ACommittedJobThatNeverStarted_RunsWhenTheApplicationStartsAgain(StoreHost kind) {
        // Every process stopped before a claim: the job only waits, and the next start runs it.
        var host = await HostAsync(kind);
        var tag = Tag();
        var job = await host.EnqueueAsync(new PlainJob(tag));
        var restarted = await RunningPeerAsync(host);

        (await restarted.WaitForStateAsync(job.Id, JobState.Succeeded)).Attempts.Should().Be(1);
        (await restarted.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR021_AWorkerThatDiedRightAfterItsClaim_LeavesTheJobToBeRunOnce() {
        var host = await HostAsync();
        var tag = Tag();
        var job = await host.EnqueueAsync(new PlainJob(tag));
        await ClaimAsAsync(host, job.Id, await DeadWorkerAsync(host));
        await host.StartWorkerAsync();

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(2);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR021_AWorkerThatDiesInTheHandler_LeavesTheJobsDataChangedOnce(StoreHost kind) {
        // The handler of the dead process wrote and holds its transaction. On PostgreSQL another node takes the job over
        // and the late transaction rolls back when it ends; on SQLite the open transaction holds the write lock, nobody
        // takes the job over, and the late run's commit is the job's end.
        var host = await RunningHostAsync(kind);
        var tag = Tag();
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            if (call.Attempt == 1) await Script.GateAsync(tag, CancellationToken.None);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new PlainJob(tag));
        await Wait.UntilAsync(() => Script.CallsOf(tag).Count == 1);
        host.Crash();
        var peer = await RunningPeerAsync(host);
        if (IsPostgreSql) await peer.WaitForStateAsync(job.Id, JobState.Succeeded);

        Script.Release(tag);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);
        var done = await peer.WaitForStateAsync(job.Id, JobState.Succeeded);

        done.Attempts.Should().Be(IsPostgreSql ? 2 : 1);
        (await peer.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR021_AWorkerThatDiesBeforeTheCommit_LeavesNothingOfItsRun() {
        // The process dies before COMMIT: its transaction never commits, as when the handler throws once it wrote.
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            if (call.Attempt == 1) {
                host.Crash();
                throw new OperationCanceledException("The process died.");
            }

            return Result.Success();
        });
        var job = await host.EnqueueAsync(new PlainJob(tag));
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0 && Script.CallsOf(tag).Count == 1);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
        var peer = await RunningPeerAsync(host);

        var done = await peer.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(2);
        (await peer.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR021_AWorkerThatDiesAfterTheCommit_HasFinishedTheJob() {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            // Dead from now on: the commit still happens, with the job's end in it, and nothing after it.
            host.Crash();
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new PlainJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        var peer = await RunningPeerAsync(host);
        var claims = peer.Worker.Polls;
        var since = DateTime.UtcNow;
        await Wait.UntilAsync(() => peer.Worker.Polls > claims + 5
                                    && DateTime.UtcNow - since > TestTimings.Short.LeaseDuration + TestTimings.Short.SuspectWait * 2);

        var done = await peer.GetAsync(job.Id);
        done.State.Should().Be(JobState.Succeeded);
        done.Attempts.Should().Be(1);
        Script.CallsOf(tag).Should().HaveCount(1);
        (await peer.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR022_ANoTransactionJobWhoseProcessDied_RunsAgainWithTheSameJobId() {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            // The call to another system has happened; then the process dies.
            if (call.Attempt == 1) await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await Wait.UntilAsync(() => Script.CallsOf(tag).Count == 1);
        host.Crash();
        await RunningPeerAsync(host);

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        var calls = Script.CallsOf(tag);
        calls.Should().HaveCount(2);
        calls.Select(static call => call.JobId).Should().AllBeEquivalentTo(job.Id);
        calls.Select(static call => call.Attempt).Should().Equal(1, 2);
    }

    [Fact]
    public async Task Spec0068_FR037_AJobWhoseProcessDiedThreeTimes_EndsAsInterrupted_WithoutUsingUpAnAttempt() {
        var host = await HostAsync();
        var job = await host.EnqueueAsync(new NoTransactionJob(Tag()));
        var dead = await DeadWorkerAsync(host, suspected: true);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET losses = 2 WHERE id = {job.Id}");
        await ClaimAsAsync(host, job.Id, dead, attempt: 3);
        await host.StartWorkerAsync();

        var ended = await host.WaitForStateAsync(job.Id, JobState.Interrupted);
        (await LossesAsync(host, job.Id)).Should().Be(3);
        (await FailuresAsync(host, job.Id)).Should().Be(0);
        ended.EndedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0068_FR037_ALostRunWithRetry_WaitsAgain_AndCountsNoFailure() {
        var host = await HostAsync();
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Failure(AppError.Internal("Still failing.", "test.fail"))));
        var job = await host.EnqueueAsync(new QuickRetryJob(tag));
        // Two attempts failed before (two of three), then the process died during the third.
        await host.ExecuteAsync($"UPDATE elarion_jobs SET failures = 2 WHERE id = {job.Id}");
        await ClaimAsAsync(host, job.Id, await DeadWorkerAsync(host, suspected: true), attempt: 3);
        await host.StartWorkerAsync();

        // The lost run used up no attempt: the job runs a fourth time, which is its third failure.
        var ended = await host.WaitForStateAsync(job.Id, JobState.Failed);
        ended.Attempts.Should().Be(4);
        (await FailuresAsync(host, job.Id)).Should().Be(3);
        (await LossesAsync(host, job.Id)).Should().Be(1);
        Script.CallsOf(tag).Should().HaveCount(1);
    }

    [Fact]
    public async Task Spec0068_FR038_AJobWithOnInterruptedFail_WhoseProcessDied_EndsAsInterrupted_AndDoesNotRun() {
        var host = await HostAsync();
        var tag = Tag();
        var job = await host.EnqueueAsync(new FailOnInterruptJob(tag));
        await ClaimAsAsync(host, job.Id, await DeadWorkerAsync(host, suspected: true));
        await host.StartWorkerAsync();

        var ended = await host.WaitForStateAsync(job.Id, JobState.Interrupted);
        ended.Attempts.Should().Be(1);
        Script.CallsOf(tag).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0068_FR038_AWaitingJobWithOnInterruptedFail_RunsAfterARestart() {
        var host = await HostAsync();
        var tag = Tag();
        var job = await host.EnqueueAsync(new FailOnInterruptJob(tag));
        var restarted = await RunningPeerAsync(host);

        (await restarted.WaitForStateAsync(job.Id, JobState.Succeeded)).Attempts.Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR038_AJobWithOnInterruptedFail_CutOffByAShutdown_EndsAsInterrupted() {
        var host = await RunningHostAsync(configure: services => services.Configure<Elarion.Jobs.JobsOptions>(
            options => options.ShutdownGrace = TimeSpan.FromMilliseconds(200)));
        var tag = Tag();
        Script.On(tag, async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new FailOnInterruptJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        await host.StopWorkerAsync();

        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Interrupted);
    }

    [Fact]
    public async Task Spec0068_FR039_AShutdown_WaitsForTheGrace_ThenCancelsTheTokens_AndARetryJobWaitsAgain() {
        var host = await RunningHostAsync(configure: services => services.Configure<Elarion.Jobs.JobsOptions>(
            options => options.ShutdownGrace = TimeSpan.FromMilliseconds(300)));
        var finishing = Tag();
        var hanging = Tag();
        Script.On(finishing, async call => {
            await Script.GateAsync(finishing, CancellationToken.None);
            return Result.Success();
        });
        Script.On(hanging, async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });
        var finished = await host.EnqueueAsync(new NoTransactionJob(finishing));
        var cut = await host.EnqueueAsync(new NoTransactionJob(hanging));
        await host.WaitForStateAsync(finished.Id, JobState.Running);
        await host.WaitForStateAsync(cut.Id, JobState.Running);

        var stopping = host.StopWorkerAsync();
        Script.Release(finishing);
        await stopping;
        var late = await host.EnqueueAsync(new NoTransactionJob(Tag()));

        (await host.GetAsync(finished.Id)).State.Should().Be(JobState.Succeeded);
        var waiting = await host.GetAsync(cut.Id);
        waiting.State.Should().Be(JobState.Waiting);
        (await FailuresAsync(host, cut.Id)).Should().Be(0);
        (await LossesAsync(host, cut.Id)).Should().Be(0);
        (await host.GetAsync(late.Id)).State.Should().Be(JobState.Waiting);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_workers")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_SC003_KillingWorkersAtRandom_WhileAThousandJobsRun_LeavesEveryEffectExactlyOnce() {
        const int count = 1_000;
        var host = await HostAsync();
        var prefix = Tag();
        // Each handler writes its row, then lingers a little in its transaction, so a kill finds runs in flight.
        Script.Default = static async call => {
            await call.WriteRowAsync();
            await Task.Delay(Random.Shared.Next(0, 15), CancellationToken.None);
            return Result.Success();
        };
        await using (var scope = host.CreateScope()) {
            var jobs = scope.Get<IJobs>();
            await using var unit = await scope.UnitOfWork.BeginAsync(new Elarion.Abstractions.Pipeline.UnitOfWorkOptions(), Ct);
            for (var index = 0; index < count; index++)
                await jobs.EnqueueAsync(new PlainJob($"{prefix}-{index:D4}"), Ct);
            await unit.CommitAsync(Ct);
        }

        var random = new Random(68);
        var nodes = new[] { await RunningPeerAsync(host), await RunningPeerAsync(host) };
        var kills = 0;
        while (await PendingAsync(host) > 0) {
            await Task.Delay(random.Next(100, 600), Ct);
            if (kills >= 6) continue;

            var victim = random.Next(nodes.Length);
            nodes[victim].Crash();
            nodes[victim] = await RunningPeerAsync(host);
            kills++;
        }

        kills.Should().BeGreaterThan(0);
        (await host.ValueAsync<long>($"SELECT count(*) FROM store_demo_rows WHERE tag LIKE {prefix + "-%"}"))
            .Should().Be(count);
        (await host.ValueAsync<long>(
                $"SELECT count(*) FROM (SELECT tag FROM store_demo_rows WHERE tag LIKE {prefix + "-%"} GROUP BY tag HAVING count(*) <> 1) t"))
            .Should().Be(0);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state <> {"succeeded"}")).Should().Be(0);
    }

    private static Task<long> PendingAsync(JobTestHost host) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state IN ({"waiting"}, {"running"})");
    }

    // FR-033, a process that lives: a job whose run ended while the database was away, and one of a claim whose answer
    // was lost, run again once the database is back. No sweep looks at the jobs of a live worker; the worker's own
    // claim moves the running jobs that none of its runs owns.
    [Fact]
    public async Task Spec0068_FR033_AJobWhoseEndCouldNotBeWrittenInAnOutage_RunsAgain() {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            // The first attempt ends in the outage, the next one at once.
            if (call.Attempt == 1) await Script.GateAsync(tag, CancellationToken.None);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        // The database answers nothing about jobs for two leases, for every node: nobody can take the job over either.
        await host.ExecuteAsync($"ALTER TABLE elarion_job_workers RENAME TO elarion_job_workers_away");
        await host.ExecuteAsync($"ALTER TABLE elarion_jobs RENAME TO elarion_jobs_away");
        await Task.Delay(TestTimings.Short.LeaseDuration * 2, Ct);
        Script.Release(tag);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);
        await host.ExecuteAsync($"ALTER TABLE elarion_jobs_away RENAME TO elarion_jobs");
        await host.ExecuteAsync($"ALTER TABLE elarion_job_workers_away RENAME TO elarion_job_workers");

        await host.WaitForStateAsync(job.Id, JobState.Succeeded, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Spec0068_FR033_AJobThatWasClaimedButNeverStarted_RunsAgain() {
        // The state after a claim whose commit arrived but whose answer was lost: running under a live worker that has no
        // run for it.
        var host = await RunningHostAsync();
        await Wait.UntilAsync(() => host.Worker.WorkerIds.Count == 1);
        var tag = Tag();
        var job = await host.EnqueueAsync(new NoTransactionJob(tag), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await ClaimAsAsync(host, job.Id, host.Worker.WorkerIds.Values.Single());

        await host.WaitForStateAsync(job.Id, JobState.Succeeded, TimeSpan.FromSeconds(15));
    }

    // FR-033: one job that cannot be moved does not keep the others from running.
    [Fact]
    public async Task Spec0068_FR033_AnUnreadableJobOfADeadWorker_DoesNotStopTheOthers() {
        var host = await HostAsync();
        var dead = await DeadWorkerAsync(host, suspected: true);
        var lost = await host.EnqueueAsync(new MergeJob(Tag(), "k", ["a"]));
        await ClaimAsAsync(host, lost.Id, dead);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET command = {"{\"Tag\":5}"} WHERE id = {lost.Id}");
        // A newer one waits under the same key, so the lost one is to be merged into it.
        await host.EnqueueAsync(new MergeJob(Tag(), "k", ["b"]), new JobOptions { Delay = TimeSpan.FromHours(1) });
        var other = await host.EnqueueAsync(new PlainJob(Tag()));

        await host.StartWorkerAsync();

        await host.WaitForStateAsync(other.Id, JobState.Succeeded, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Spec0068_FR033_AnUnreadableJobOfADeadWorker_EndsAsFailed_AndLeavesTheNewerOneAsItWas() {
        var host = await HostAsync();
        var key = Tag();
        var lost = await host.EnqueueAsync(new MergeJob(Tag(), key, ["a"]));
        await ClaimAsAsync(host, lost.Id, await DeadWorkerAsync(host, suspected: true));
        await host.ExecuteAsync($"UPDATE elarion_jobs SET command = {"{\"Tag\":5}"} WHERE id = {lost.Id}");
        var newer = await host.EnqueueAsync(new MergeJob(Tag(), key, ["b"]), new JobOptions { Delay = TimeSpan.FromHours(1) });
        var before = await CommandAsync(host, newer.Id);

        await host.StartWorkerAsync();

        var failed = await host.WaitForStateAsync(lost.Id, JobState.Failed, TimeSpan.FromSeconds(15));
        failed.LastError!.Code.Should().Be("job.unreadable");
        (await host.GetAsync(newer.Id)).State.Should().Be(JobState.Waiting);
        (await CommandAsync(host, newer.Id)).Should().Be(before);
    }

    [Fact]
    public async Task Spec0068_FR033_AMergeThatThrows_ForAJobOfADeadWorker_EndsItAsFailed_AndTheOthersRun() {
        var host = await HostAsync();
        var key = Tag();
        var lost = await host.EnqueueAsync(new MergeJob(Tag(), key, [MergeJob.Refused]));
        await ClaimAsAsync(host, lost.Id, await DeadWorkerAsync(host, suspected: true));
        var newer = await host.EnqueueAsync(new MergeJob(Tag(), key, ["b"]), new JobOptions { Delay = TimeSpan.FromHours(1) });
        var before = await CommandAsync(host, newer.Id);
        var other = await host.EnqueueAsync(new PlainJob(Tag()));

        await host.StartWorkerAsync();

        await host.WaitForStateAsync(other.Id, JobState.Succeeded, TimeSpan.FromSeconds(15));
        var failed = await host.WaitForStateAsync(lost.Id, JobState.Failed);
        failed.LastError!.Code.Should().Be("job.merge_failed");
        failed.LastError.Message.Should().Contain("cannot be merged");
        (await host.GetAsync(newer.Id)).State.Should().Be(JobState.Waiting);
        (await CommandAsync(host, newer.Id)).Should().Be(before);
    }

    // FR-033 under the claim's lock, which the claims of every node wait for: moving a job of a dead worker waits for an
    // application's open command a short time at most. The job stays as it was, for the next claim, and every other job
    // of the claim goes on. The command holds the newer waiting job's row (an enqueue that kept it), the place of the one
    // waiting job (an enqueue that inserted one), or the job's own row (a cancel).
    [Theory]
    [InlineData("newer-job")]
    [InlineData("waiting-place")]
    [InlineData("own-row")]
    public async Task Spec0068_FR033_AJobOfADeadWorker_ThatAnOpenCommandHolds_StaysForTheNextClaim_AndTheClaimGoesOn(
        string held) {
        Assert.SkipUnless(IsPostgreSql,
            "SQLite has no row locks, and the claim holds its one write lock: no command is open beside it.");
        var host = await HostAsync();
        var dead = await DeadWorkerAsync(host, suspected: true);
        var key = Tag();
        var lost = held == "own-row"
            ? await host.EnqueueAsync(new PlainJob(Tag()))
            : await host.EnqueueAsync(new KeepJob(Tag(), key));
        await ClaimAsAsync(host, lost.Id, dead);
        if (held == "newer-job")
            await host.EnqueueAsync(new KeepJob(Tag(), key), new JobOptions { Delay = TimeSpan.FromHours(1) });
        var other = await host.EnqueueAsync(new PlainJob(Tag()));
        await ClaimAsAsync(host, other.Id, dead);
        var due = await host.EnqueueAsync(new PlainJob(Tag()));

        await using var scope = host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
        var jobs = scope.Get<IJobs>();
        if (held == "own-row")
            (await jobs.CancelAsync(lost.Id, Ct)).Should().Be(JobCancelOutcome.StopRequested);
        else
            (await jobs.EnqueueAsync(new KeepJob(Tag(), key), Ct)).Outcome
                .Should().Be(held == "newer-job" ? EnqueueOutcome.Kept : EnqueueOutcome.Created);

        var claim = await ClaimOnceAsync(host);

        claim.Claimed.Select(static job => job.Id).Should().Contain(due.Id);
        claim.Unmovable.Should().BeEmpty();
        (await LossesAsync(host, other.Id)).Should().Be(1);
        await ShouldBeUntouchedAsync(host, lost.Id, dead);

        await unit.CommitAsync(Ct);
        await ClaimOnceAsync(host);

        (await host.GetAsync(lost.Id)).State.Should().Be(held == "own-row" ? JobState.Cancelled : JobState.Superseded);
    }

    // The waits of one claim are bounded in sum, not per job: many jobs that open commands hold cost every node's claim a
    // short, fixed time, not one wait each.
    [Fact]
    public async Task Spec0068_FR033_ManyJobsOfADeadWorker_ThatAnOpenCommandHolds_KeepTheClaimShort() {
        Assert.SkipUnless(IsPostgreSql,
            "SQLite has no row locks, and the claim holds its one write lock: no command is open beside it.");
        const int count = 500;
        var host = await HostAsync();
        var dead = await DeadWorkerAsync(host, suspected: true);
        var command = System.Text.Json.JsonSerializer.Serialize(new PlainJob(Tag()), TestJobsJsonContext.Default.PlainJob);
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_jobs (id, name, queue, command, state, single_waiting, due_on_utc, attempt, failures,
                                       losses, worker_id, cancel_requested, enqueued_on_utc, started_on_utc)
             SELECT gen_random_uuid(), {"test.plain"}, {"default"}, {command}, {"running"}, {false}, now(), 1, 0, 0,
                    {dead}, {false}, now(), now()
             FROM generate_series(1, {count})
             """);
        var due = await host.EnqueueAsync(new PlainJob(Tag()));
        await using var scope = host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
        // What a cancel of each of them writes, in one statement.
        (await scope.Session.ExecuteAsync(
                $"UPDATE elarion_jobs SET cancel_requested = {true} WHERE worker_id = {dead} AND state = {"running"}", Ct))
            .Should().Be(count);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var claim = await ClaimOnceAsync(host);
        watch.Stop();

        claim.Claimed.Select(static job => job.Id).Should().Contain(due.Id);
        claim.Unmovable.Should().BeEmpty();
        (await host.ValueAsync<long>(
                $"""
                 SELECT count(*) FROM elarion_jobs
                 WHERE worker_id = {dead} AND state = {"running"} AND losses = 0 AND NOT cancel_requested
                 """))
            .Should().Be(count);
        // A wait of its own for each job, 20 ms, would hold the claims of every node for more than ten seconds here.
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        await unit.CommitAsync(Ct);
        await ClaimOnceAsync(host);

        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"cancelled"}")).Should().Be(count);
    }

    // The review's case through the worker's own loop: a command that has just kept the newer waiting job takes long. A
    // job held up so is no error: the worker logs none, polls on, runs the other jobs, and moves it once the command ends.
    [Fact]
    public async Task Spec0068_FR033_AJobOfADeadWorker_ThatAnOpenCommandHolds_IsNoErrorForTheWorker_AndMovesWhenItEnds() {
        Assert.SkipUnless(IsPostgreSql,
            "SQLite has no row locks, and the claim holds its one write lock: no command is open beside it.");
        var host = await HostAsync();
        var dead = await DeadWorkerAsync(host, suspected: true);
        var key = Tag();
        var lost = await host.EnqueueAsync(new KeepJob(Tag(), key));
        await ClaimAsAsync(host, lost.Id, dead);
        await host.EnqueueAsync(new KeepJob(Tag(), key), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await using var scope = host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
        (await scope.Get<IJobs>().EnqueueAsync(new KeepJob(Tag(), key), new JobOptions { Delay = TimeSpan.FromHours(2) }, Ct))
            .Outcome.Should().Be(EnqueueOutcome.Kept);

        await host.StartWorkerAsync();
        var due = await host.EnqueueAsync(new PlainJob(Tag()));

        await host.WaitForStateAsync(due.Id, JobState.Succeeded, TimeSpan.FromSeconds(15));
        var claims = host.Worker.Claims;
        await Wait.UntilAsync(() => host.Worker.Claims > claims + 3, TimeSpan.FromSeconds(15));
        await ShouldBeUntouchedAsync(host, lost.Id, dead);
        host.Logs.Entries.Where(static entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Error)
            .Should().BeEmpty();

        await unit.CommitAsync(Ct);

        await host.WaitForStateAsync(lost.Id, JobState.Superseded, TimeSpan.FromSeconds(15));
    }

    // Still running under the dead worker, never moved: nothing of a move was written.
    private static async Task ShouldBeUntouchedAsync(JobTestHost host, Guid id, Guid deadWorker) {
        (await host.GetAsync(id)).State.Should().Be(JobState.Running);
        (await host.ValueAsync<Guid>($"SELECT worker_id FROM elarion_jobs WHERE id = {id}")).Should().Be(deadWorker);
        (await LossesAsync(host, id)).Should().Be(0);
    }

    private static Task<string> CommandAsync(JobTestHost host, Guid id) {
        return host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {id}");
    }
}

/// <summary>Kills on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobCrashTests(PostgreSqlJobStoreFixture fixture)
    : JobCrashTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Kills on SQLite.</summary>
public sealed class SqliteJobCrashTests(SqliteJobStoreFixture fixture)
    : JobCrashTests(fixture), IClassFixture<SqliteJobStoreFixture>;
