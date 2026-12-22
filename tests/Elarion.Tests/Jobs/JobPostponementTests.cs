using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Tests.Services;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A job postponed by a busy service (spec 0092, ADR-0252): <see cref="JobError.RetryAfter"/> makes the job wait without
/// using up an attempt, for a limited time in all, and may hold the job's queue until then. The tests drain the store by a
/// clock of their own, except where two nodes, a running job or the telemetry are the point.
/// </summary>
public abstract class JobPostponementTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Reports = "reports";
    private const string Busy = "The service is busy.";

    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    // Whole seconds: PostgreSQL keeps microseconds. In the past, so the leases, which use the database's clock, and the
    // due times do not meet.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero));

    // Postponing

    [Fact]
    public async Task Spec0092_FR001_FR004_FR024_RetryAfter_UsesUpNoAttempt_AndTheJobWaitsForTheDelay() {
        var host = await DrainHostAsync();
        var job = await PostponingAsync(host, times: 12, FiveMinutes);

        var first = (await DrainAsync(host)).Should().ContainSingle().Which;

        first.Postponed.Should().BeTrue();
        first.Error!.Code.Should().Be(JobError.RetryAfterCode);
        first.Job.State.Should().Be(JobState.Waiting);
        first.Job.DueAt.Should().Be(_clock.GetUtcNow() + FiveMinutes);
        first.Job.Attempts.Should().Be(1, "a start is counted, as an interrupted one is");
        first.Job.LastError.Should().BeNull("a postponement is no failure");
        first.Job.Postponement.Should().Be(new JobPostponement {
            Waits = true, Count = 1, Total = FiveMinutes, Limit = Day, Reason = Busy
        });

        _clock.Advance(FiveMinutes - TimeSpan.FromSeconds(1));
        (await DrainAsync(host)).Should().BeEmpty("the delay has not passed");

        // Two more postponements than the ten attempts a job has.
        _clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 11; i++) {
            (await DrainAsync(host)).Should().ContainSingle().Which.Postponed.Should().BeTrue();
            _clock.Advance(FiveMinutes);
        }

        var last = (await DrainAsync(host)).Should().ContainSingle().Which;

        last.Postponed.Should().BeFalse();
        last.Job.State.Should().Be(JobState.Succeeded);
        last.Job.Attempts.Should().Be(13);
        (await FailuresAsync(host, job)).Should().Be(0);
        last.Job.Postponement.Should().Be(new JobPostponement {
            Waits = false, Count = 12, Total = 12 * FiveMinutes, Limit = Day, Reason = Busy
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(400)]
    public async Task Spec0092_FR002_FR009_ADelayBelowASecond_WaitsAndCountsOne(int milliseconds) {
        var host = await DrainHostAsync();
        await PostponingAsync(host, times: 1, TimeSpan.FromMilliseconds(milliseconds));

        var run = (await DrainAsync(host)).Should().ContainSingle().Which;

        run.Job.DueAt.Should().Be(_clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        run.Job.Postponement!.Total.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Spec0092_FR001_FR024_AFailureAfterAPostponement_IsTheFirst_AndKeepsWhatWasPostponed() {
        var host = await DrainHostAsync();
        var tag = Tag();
        Script.On(tag, static call => Task.FromResult(call.Attempt switch {
            1 or 3 => Result.Failure(JobError.RetryAfter(FiveMinutes, Busy)),
            _ => Result.Failure(AppError.Internal("Down.", "test.down"))
        }));
        var job = await host.EnqueueAsync(new SlowRetryJob(tag));

        await DrainAsync(host);
        _clock.Advance(FiveMinutes);
        var failed = (await DrainAsync(host)).Should().ContainSingle().Which;

        failed.Postponed.Should().BeFalse();
        failed.Job.State.Should().Be(JobState.Waiting, "the policy gives two attempts, and one failed");
        failed.Job.LastError!.Code.Should().Be("test.down");
        failed.Job.Postponement!.Waits.Should().BeFalse("the job waits for its retry");
        failed.Job.Postponement.Total.Should().Be(FiveMinutes);
        (await FailuresAsync(host, job.Id)).Should().Be(1);

        _clock.Advance(TimeSpan.FromSeconds(10));
        var again = (await DrainAsync(host)).Should().ContainSingle().Which;
        again.Job.LastError!.Code.Should().Be("test.down", "a postponement leaves the last failure as it was");
        again.Job.Postponement!.Waits.Should().BeTrue();
        again.Job.Postponement.Count.Should().Be(2);

        _clock.Advance(FiveMinutes);
        (await DrainAsync(host)).Should().ContainSingle().Which.Job.State.Should().Be(JobState.Failed);
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0092_FR003_APostponedJob_WhileANewerWaits_EndsAsSuperseded_AndIsMerged(string rule) {
        var host = await DrainHostAsync();
        var key = Tag();
        var tag = Tag();
        EnqueuedJob? newer = null;
        var later = new JobOptions { Delay = TimeSpan.FromHours(1) };
        Script.On(tag, async _ => {
            // Enqueued while this one runs, so both would wait.
            newer = rule switch {
                "keep" => await host.EnqueueAsync(new KeepJob(Tag(), key), later),
                "replace" => await host.EnqueueAsync(new ReplaceJob(Tag(), key), later),
                _ => await host.EnqueueAsync(new MergeJob(Tag(), key, ["new"]), later)
            };
            return Result.Failure(JobError.RetryAfter(FiveMinutes, Busy));
        });
        _ = rule switch {
            "keep" => await host.EnqueueAsync(new KeepJob(tag, key)),
            "replace" => await host.EnqueueAsync(new ReplaceJob(tag, key)),
            _ => await host.EnqueueAsync(new MergeJob(tag, key, ["old"]))
        };

        var run = (await DrainAsync(host)).Should().ContainSingle().Which;

        run.Job.State.Should().Be(JobState.Superseded);
        run.Postponed.Should().BeFalse("the job waits no more");
        (await host.GetAsync(newer!.Id)).State.Should().Be(JobState.Waiting);
        if (rule == "merge") {
            var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {newer.Id}");
            System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.MergeJob)!.Items
                .Should().Equal("old", "new");
        }
    }

    [Fact]
    public async Task Spec0092_FR003_APostponedJob_IsCancelled_AsAnyWaitingOne() {
        var host = await DrainHostAsync();
        var job = await PostponingAsync(host, times: 1, FiveMinutes);
        await DrainAsync(host);

        await using (var scope = host.CreateScope())
            (await scope.Get<IJobs>().CancelAsync(job, Ct)).Should().Be(JobCancelOutcome.Cancelled);

        var cancelled = await host.GetAsync(job);
        cancelled.State.Should().Be(JobState.Cancelled);
        cancelled.Postponement!.Waits.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0092_FR001_AnAnswerGivenWhileTheNodeStops_StillPostpones() {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, static async call => {
            // The handler learns of the shutdown and answers what the service said all the same.
            await Task.Delay(Timeout.Infinite, call.Token).ContinueWith(static _ => { }, TaskScheduler.Default);
            return Result.Failure(JobError.RetryAfter(TimeSpan.FromHours(1), Busy));
        });
        var job = await host.EnqueueAsync(new FailOnInterruptJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        await host.StopWorkerAsync();

        var waiting = await host.GetAsync(job.Id);
        waiting.State.Should().Be(JobState.Waiting, Diagnostics());
        waiting.Postponement!.Reason.Should().Be(Busy);
    }

    // The limit

    [Fact]
    public async Task Spec0092_FR007_FR010_ADelayThatWouldPassTheLimit_EndsTheJobAsFailedAtOnce_NamingLimitAndReason() {
        var host = await DrainHostAsync(maxPostponed: TimeSpan.FromMinutes(12));
        var job = await PostponingAsync(host, times: 10, FiveMinutes);

        await DrainAsync(host);
        _clock.Advance(FiveMinutes);
        await DrainAsync(host);
        _clock.Advance(FiveMinutes);
        var last = (await DrainAsync(host)).Should().ContainSingle().Which;

        last.Postponed.Should().BeFalse();
        last.Job.State.Should().Be(JobState.Failed, "10 of 12 minutes are used, and 5 more were asked for");
        last.Error!.Code.Should().Be(JobError.PostponedTooLongCode);
        last.Job.LastError!.Code.Should().Be(JobError.PostponedTooLongCode);
        last.Job.LastError.Message.Should().Contain("00:12:00").And.Contain(Busy);
        last.Job.Postponement.Should().Be(new JobPostponement {
            Waits = false, Count = 2, Total = 2 * FiveMinutes, Limit = TimeSpan.FromMinutes(12), Reason = Busy
        });
        (await FailuresAsync(host, job)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0092_FR010_ADelayThatUsesTheLimitUp_IsStillWaited_AndAnEndlessOneFails() {
        var host = await DrainHostAsync(maxPostponed: 2 * FiveMinutes);
        await PostponingAsync(host, times: 2, FiveMinutes);
        await DrainAsync(host);
        _clock.Advance(FiveMinutes);

        (await DrainAsync(host)).Single().Postponed.Should().BeTrue("the sum is the limit, not over it");
        _clock.Advance(FiveMinutes);
        (await DrainAsync(host)).Single().Job.State.Should().Be(JobState.Succeeded);

        await PostponingAsync(host, times: 1, TimeSpan.MaxValue);
        (await DrainAsync(host)).Single().Job.State.Should().Be(JobState.Failed);
    }

    [Fact]
    public async Task Spec0092_FR011_ARetryByAnOperator_GivesAFreshPostponedTime() {
        var host = await DrainHostAsync(maxPostponed: FiveMinutes);
        var job = await PostponingAsync(host, times: 10, FiveMinutes);
        await DrainAsync(host);
        _clock.Advance(FiveMinutes);
        (await DrainAsync(host)).Single().Job.State.Should().Be(JobState.Failed);

        await using (var scope = host.CreateScope())
            (await scope.Get<IJobs>().RetryAsync(job, Ct)).Should().Be(JobRetryOutcome.Waiting);

        (await host.GetAsync(job)).Postponement.Should().BeNull();
        (await DrainAsync(host)).Single().Postponed.Should().BeTrue();
        (await host.GetAsync(job)).Postponement!.Count.Should().Be(1);
    }

    [Theory]
    [InlineData("keep", false)]
    [InlineData("replace", true)]
    [InlineData("merge", true)]
    public async Task Spec0092_FR011_FR012_ANewCommand_GivesAFreshPostponedTime_AndKeepDoesNot(string rule, bool fresh) {
        var host = await DrainHostAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Failure(JobError.RetryAfter(FiveMinutes, Busy))));
        Task<EnqueuedJob> Enqueue(JobOptions? options = null) => rule switch {
            "keep" => host.EnqueueAsync(new KeepJob(tag, key), options),
            "replace" => host.EnqueueAsync(new ReplaceJob(tag, key), options),
            _ => host.EnqueueAsync(new MergeJob(tag, key, ["a"]), options)
        };
        var job = await Enqueue();
        await DrainAsync(host);
        (await host.GetAsync(job.Id)).Postponement!.Count.Should().Be(1);

        var second = await Enqueue(new JobOptions { Delay = TimeSpan.FromHours(1) });

        second.Id.Should().Be(job.Id);
        var waiting = await host.GetAsync(job.Id);
        if (fresh) waiting.Postponement.Should().BeNull();
        else waiting.Postponement!.Count.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0092_FR001_FR003_AnEnqueueUnderKeep_DoesNotCallTheBusyServiceEarlier(bool underAFormerName) {
        var host = await DrainHostAsync();
        var key = Tag();
        var tag = Postponing(times: 100, TimeSpan.FromHours(1), hold: false);
        Task<EnqueuedJob> Enqueue() => underAFormerName
            ? host.EnqueueAsync(new RenamedKeepJob(Tag(), key))
            : host.EnqueueAsync(new KeepJob(tag, key));
        Guid job;
        if (underAFormerName) {
            job = await StoreUnderAsync(host, "test.renamed-keep-former", "renamed:" + key,
                RenamedCommand("keep", tag, key), _clock.GetUtcNow() + TimeSpan.FromHours(1));
            await host.ExecuteAsync(
                $"UPDATE elarion_jobs SET postponed = {true}, postponed_count = 1, postponed_ms = 3600000 WHERE id = {job}");
        }
        else {
            job = (await Enqueue()).Id;
            await DrainAsync(host);
        }

        // More than the limit of a day allows, if each of them counted another hour.
        for (var i = 0; i < 30; i++) {
            (await Enqueue()).Should().Be(new EnqueuedJob { Id = job, Outcome = EnqueueOutcome.Kept });
            (await DrainAsync(host)).Should().BeEmpty("the service is busy for an hour");
        }

        var waiting = await host.GetAsync(job);
        waiting.DueAt.Should().Be(_clock.GetUtcNow() + TimeSpan.FromHours(1));
        waiting.Postponement!.Total.Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task Spec0092_FR003_APostponedJob_GivesItsKeyFree_AndIsFoundAndCancelledByIt() {
        var host = await DrainHostAsync();
        var key = Tag();
        await host.EnqueueAsync(new KeyedJob(Postponing(times: 1, FiveMinutes, hold: false), key));
        await DrainAsync(host);
        var sameKey = await host.EnqueueAsync(new KeyedJob(Tag(), key));
        (await DrainAsync(host)).Should().ContainSingle("a job that waits takes no key").Which.Job.Id.Should().Be(sameKey.Id);

        var kept = await host.EnqueueAsync(new KeepJob(Postponing(times: 1, FiveMinutes, hold: false), key));
        await DrainAsync(host);
        await using var scope = host.CreateScope();

        (await scope.Get<IJobs>().FindWaitingAsync<KeepJob>(key, Ct))!.Id.Should().Be(kept.Id);
        (await scope.Get<IJobs>().CancelWaitingAsync<KeepJob>(key, Ct)).Should().Be(CancelWaitingOutcome.Cancelled);
        (await host.GetAsync(kept.Id)).State.Should().Be(JobState.Cancelled);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0092_FR011_ANewCommand_ForAJobUnderAFormerName_GivesAFreshPostponedTimeToo(string rule) {
        var host = await DrainHostAsync();
        var key = Tag();
        var id = await StoreUnderAsync(host, FormerNameOf(host, rule), KeyOf(host, rule, key), RenamedCommand(rule, Tag(), key),
            _clock.GetUtcNow() + FiveMinutes);
        await host.ExecuteAsync(
            $"""
             UPDATE elarion_jobs SET postponed = {true}, postponed_count = 3, postponed_ms = 9000, postponed_reason = {Busy}
             WHERE id = {id}
             """);

        var enqueued = await EnqueueRenamedAsync(host, rule, Tag(), key);

        enqueued.Id.Should().Be(id);
        (await host.GetAsync(id)).Postponement.Should().BeNull();
    }

    [Fact]
    public async Task Spec0092_FR012_ATakeoverAfterACrash_KeepsThePostponedTime() {
        var host = await DrainHostAsync();
        var job = await PostponingAsync(host, times: 1, FiveMinutes);
        await DrainAsync(host);
        await ClaimAsAsync(host, job, await DeadWorkerAsync(host, suspected: true), attempt: 2);
        // Something due, so the drain claims and the claim sweeps the dead worker's job.
        await host.EnqueueAsync(new PlainJob(Tag()));

        await DrainAsync(host);

        (await LossesAsync(host, job)).Should().Be(1, "the claim moved the lost run");
        (await host.GetAsync(job)).Postponement!.Total.Should().Be(FiveMinutes);
    }

    // Holding the queue

    [Fact]
    public async Task Spec0092_FR013_FR016_FR017_FR030_AHeldQueue_StartsNoJobUntilTheDelayPassed_OthersGoOn() {
        var host = await DrainHostAsync();
        var holder = await PostponingReportAsync(host, times: 1, FiveMinutes, hold: true);
        var second = await host.EnqueueAsync(new ReportJob(Tag()));
        var other = await host.EnqueueAsync(new PlainJob(Tag()));

        var runs = await DrainAsync(host);

        runs.Select(static run => run.Job.Id).Should().BeEquivalentTo([holder, other.Id]);
        var held = await host.GetAsync(second.Id);
        held.State.Should().Be(JobState.Waiting);
        held.Postponement.Should().BeNull("only the job that asked is postponed");
        held.DueAt.Should().Be(_clock.GetUtcNow(), "a hold does not move the others' due times");
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        var enqueued = await host.EnqueueAsync(new ReportJob(Tag()));
        enqueued.Outcome.Should().Be(EnqueueOutcome.Created, "a held queue takes jobs");

        _clock.Advance(FiveMinutes - TimeSpan.FromSeconds(1));
        (await DrainAsync(host)).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromSeconds(1));
        (await DrainAsync(host)).Select(static run => run.Job.Id).Should()
            .Equal([second.Id, enqueued.Id, holder], "in the order of their due times");
    }

    [Fact]
    public async Task Spec0092_SC001_SC002_ABatchAgainstAServiceThatRefusesForSixHours_EndsWithoutAFailedJob_AndAsksOncePerDelay() {
        var host = await DrainHostAsync();
        var busyUntil = _clock.GetUtcNow().AddHours(6);
        var refused = 0;
        var tag = Tag();
        Script.On(tag, _ => {
            if (_clock.GetUtcNow() >= busyUntil) return Task.FromResult(Result.Success());

            refused++;
            return Task.FromResult(Result.Failure(JobError.RetryAfter(TimeSpan.FromMinutes(10), Busy, holdQueue: true)));
        });
        for (var i = 0; i < 50; i++) await host.EnqueueAsync(new ReportJob(tag));

        var asked = new List<int>();
        while (_clock.GetUtcNow() < busyUntil) {
            asked.Add((await DrainAsync(host)).Count);
            _clock.Advance(TimeSpan.FromMinutes(10));
        }

        await DrainAsync(host);

        asked.Should().HaveCount(36).And.OnlyContain(static calls => calls == 1, "one job at a time runs on the test");
        refused.Should().Be(36);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = 'succeeded'")).Should().Be(50);
    }

    [Fact]
    public async Task Spec0092_FR001_WithoutHoldQueue_TheQueueGoesOn() {
        var host = await DrainHostAsync();
        await PostponingReportAsync(host, times: 1, FiveMinutes, hold: false);
        var second = await host.EnqueueAsync(new ReportJob(Tag()));

        (await DrainAsync(host)).Should().HaveCount(2);

        (await host.GetAsync(second.Id)).State.Should().Be(JobState.Succeeded);
        (await HoldsAsync(host)).Should().Be(0);
    }

    [Theory]
    [InlineData(10, 5, "first")]
    [InlineData(5, 10, "second")]
    public async Task Spec0092_FR015_TheLaterOfTwoHoldsCounts(int first, int second, string reason) {
        var host = await DrainHostAsync();
        await using (var scope = host.CreateScope()) {
            foreach (var (minutes, text) in new[] { (first, "first"), (second, "second") })
                await JobStatements.HoldQueueAsync(scope.Get<ISqlSession>(), JobTables.Default, Reports,
                    new JobQueueHold(_clock.GetUtcNow() + TimeSpan.FromMinutes(minutes), text), Ct);
        }

        var queue = await QueueAsync(host);

        queue.HeldUntil.Should().Be(_clock.GetUtcNow() + TimeSpan.FromMinutes(10));
        queue.HoldReason.Should().Be(reason);
    }

    [Fact]
    public async Task Spec0092_FR014_AHold_LastsNoLongerThanTheLimit_AndAppliesWhenTheSameAnswerEndsTheJob() {
        var host = await DrainHostAsync(maxPostponed: FiveMinutes);
        await PostponingReportAsync(host, times: 1, TimeSpan.FromHours(3), hold: true);
        var second = await host.EnqueueAsync(new ReportJob(Tag()));

        var run = (await DrainAsync(host)).Should().ContainSingle().Which;

        run.Job.State.Should().Be(JobState.Failed);
        run.Job.Postponement.Should().BeNull("the job never waited");
        (await QueueAsync(host)).HeldUntil.Should().Be(_clock.GetUtcNow() + FiveMinutes);
        _clock.Advance(FiveMinutes);
        (await DrainAsync(host)).Should().ContainSingle().Which.Job.Id.Should().Be(second.Id);
    }

    [Fact]
    public async Task Spec0092_FR018_FR025_Resume_EndsTheHoldAndThePause_AndTheEndOfAHoldEndsNoPause() {
        var host = await DrainHostAsync();
        var holder = await PostponingReportAsync(host, times: 1, FiveMinutes, hold: true);
        await DrainAsync(host);
        var second = await host.EnqueueAsync(new ReportJob(Tag()));
        await PauseAsync(host);

        var both = await QueueAsync(host);
        both.HeldUntil.Should().Be(_clock.GetUtcNow() + FiveMinutes);
        both.HoldReason.Should().Be(Busy);
        both.PausedAt.Should().NotBeNull();

        await using (var scope = host.CreateScope()) await scope.Get<JobQueues>().ResumeAsync(Reports, Ct);

        var resumed = await QueueAsync(host);
        resumed.HeldUntil.Should().BeNull();
        resumed.HoldReason.Should().BeNull();
        resumed.PausedAt.Should().BeNull();
        (await DrainAsync(host)).Should().ContainSingle("the postponed job still waits for its own time")
            .Which.Job.Id.Should().Be(second.Id);

        await HoldAsync(host, TimeSpan.FromMinutes(1));
        await PauseAsync(host);
        _clock.Advance(FiveMinutes);
        (await DrainAsync(host)).Should().BeEmpty("the hold ended and the pause did not");
        var paused = await QueueAsync(host);
        paused.HeldUntil.Should().BeNull("a hold that ended is not shown");
        paused.PausedAt.Should().NotBeNull();
        (await host.GetAsync(holder)).State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task Spec0092_FR013_FR016_FR019_EveryNode_HonoursAHold_ARunningJobGoesOn_AndANewNodeHonoursItToo() {
        var host = await RunningHostAsync();
        var peer = await RunningPeerAsync(host);
        var running = Tag();
        Script.On(running, async call => {
            await Script.GateAsync(running, call.Token);
            return Result.Success();
        });
        var goesOn = await host.EnqueueAsync(new ReportJob(running));
        await host.WaitForStateAsync(goesOn.Id, JobState.Running);
        var holder = await PostponingReportAsync(host, times: 1, TimeSpan.FromHours(1), hold: true);
        await host.WaitForAsync(holder, static info => info.Postponement is { Waits: true });

        var jobs = new List<Guid>();
        for (var i = 0; i < 4; i++) jobs.Add((await peer.EnqueueAsync(new ReportJob(Tag()))).Id);
        await PollsAsync(host);
        await PollsAsync(peer);
        Script.Release(running);
        await host.WaitForStateAsync(goesOn.Id, JobState.Succeeded);
        foreach (var id in jobs) (await host.GetAsync(id)).State.Should().Be(JobState.Waiting, Diagnostics());

        await host.StopWorkerAsync();
        await peer.StopWorkerAsync();
        var next = await RunningPeerAsync(host);
        await PollsAsync(next);
        foreach (var id in jobs) (await next.GetAsync(id)).State.Should().Be(JobState.Waiting, Diagnostics());

        await using (var scope = next.CreateScope()) await scope.Get<JobQueues>().ResumeAsync(Reports, Ct);
        foreach (var id in jobs) await next.WaitForStateAsync(id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0092_FR017_AHoldEndsByItself_OnNodesThatPoll() {
        var host = await RunningHostAsync();
        var peer = await RunningPeerAsync(host);
        var holder = await PostponingReportAsync(host, times: 1, TimeSpan.FromSeconds(3), hold: true);
        await host.WaitForAsync(holder, static info => info.Postponement is not null);
        var until = await host.ValueAsync<DateTimeOffset>($"SELECT held_until FROM elarion_job_queue_holds");
        var beside = await peer.EnqueueAsync(new ReportJob(Tag()));

        await host.WaitForStateAsync(beside.Id, JobState.Succeeded);
        await host.WaitForStateAsync(holder, JobState.Succeeded);

        (await host.GetAsync(beside.Id)).StartedAt.Should().BeOnOrAfter(until);
        (await host.GetAsync(holder)).StartedAt.Should().BeOnOrAfter(until);
    }

    [Fact]
    public async Task Spec0092_FR013_AHoldWhoseJobWaitsForAnOpenEnqueue_KeepsNoNodeFromClaiming() {
        Assert.SkipUnless(IsPostgreSql, "On SQLite the open enqueue holds the write lock, so nothing is claimed beside it.");
        var host = await RunningHostAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Failure(JobError.RetryAfter(TimeSpan.FromHours(1), Busy, holdQueue: true));
        });
        // In the queue "default", and the job beside it in "reports", which the hold does not reach.
        var postponed = await host.EnqueueAsync(new KeepJob(tag, key));
        await host.WaitForStateAsync(postponed.Id, JobState.Running);
        await using var scope = host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
        await scope.Get<IJobs>().EnqueueAsync(new KeepJob(Tag(), key), new JobOptions { Delay = TimeSpan.FromHours(1) }, Ct);
        Script.Release(tag);
        // The end of the attempt now waits for the one place among the waiting jobs, which the open enqueue took.
        await Wait.UntilAsync(async () => await WaitingEndsAsync(holdingTheClaimLock: false) > 0);

        (await WaitingEndsAsync(holdingTheClaimLock: true)).Should().Be(0,
            "every node's claim waits for that lock, for as long as the application keeps its transaction open");

        var other = await host.EnqueueAsync(new ReportJob(Tag()));

        await host.WaitForStateAsync(other.Id, JobState.Succeeded);
        (await HoldsAsync(host)).Should().Be(0, "the hold commits with the end");
        await unit.CommitAsync(Ct);
        await host.WaitForStateAsync(postponed.Id, JobState.Superseded);
        (await HoldsAsync(host)).Should().Be(1);

        // The sessions of this database that wait for another transaction to end.
        Task<long> WaitingEndsAsync(bool holdingTheClaimLock) => host.ValueAsync<long>(
            $"""
             SELECT count(*) FROM pg_stat_activity a JOIN pg_locks w ON w.pid = a.pid
             WHERE a.datname = current_database() AND NOT w.granted AND w.locktype = 'transactionid'
               AND ({!holdingTheClaimLock} OR EXISTS (
                   SELECT 1 FROM pg_locks l WHERE l.pid = a.pid AND l.locktype = 'advisory' AND l.granted))
             """);
    }

    [Fact]
    public async Task Spec0092_FR013_AnAttemptThatWasTakenOver_HoldsNothing() {
        var host = await DrainHostAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            // Another worker took the job over while this attempt ran.
            await host.ExecuteAsync($"UPDATE elarion_jobs SET attempt = 7 WHERE id = {call.JobId!.Value}");
            return Result.Failure(JobError.RetryAfter(FiveMinutes, Busy, holdQueue: true));
        });
        // Without a transaction, whose write lock on SQLite would refuse the test's.
        await host.EnqueueAsync(new NoTransactionJob(tag));

        await DrainAsync(host);

        (await HoldsAsync(host)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0092_FR021_TheOverdueJobsOfAHeldQueue_AreNoUnknownWork_AndThePurgeDeletesHoldsThatEnded() {
        var host = await DrainHostAsync();
        await StoreUnderAsync(host, "test.gone", Tag(), "{}", _clock.GetUtcNow().AddDays(-1));
        await host.ExecuteAsync($"UPDATE elarion_jobs SET queue = {Reports}");
        await HoldAsync(host, FiveMinutes);
        JobStoreWorker store;
        await using (var scope = host.CreateScope()) {
            var provider = await JobStatements.ProviderOfAsync(scope.Get<ISqlSession>(), Ct);
            store = new JobStoreWorker("", host.Services.GetRequiredService<IServiceScopeFactory>(), provider);
        }

        (await store.UnknownOverdueAsync(["test.plain"], _clock.GetUtcNow(), TestTimings.Short, Ct)).Should().BeEmpty();
        await store.PurgeAsync(_clock.GetUtcNow(), Day, Day, Ct);
        (await HoldsAsync(host)).Should().Be(1, "the hold has not ended");

        _clock.Advance(2 * FiveMinutes);
        (await store.UnknownOverdueAsync(["test.plain"], _clock.GetUtcNow(), TestTimings.Short, Ct)).Should().Equal("test.gone");
        await store.PurgeAsync(_clock.GetUtcNow(), Day, Day, Ct);
        (await HoldsAsync(host)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0092_FR020_InAStoreTenantsShare_AHoldHoldsEveryTenantsJobsOfTheQueue() {
        var host = await HostAsync(configure: services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
            Drained(services, null);
        });
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Failure(JobError.RetryAfter(FiveMinutes, Busy, holdQueue: true))));
        await BeforeOthersAsync(EnqueueInAsync(host, "acme", new ReportJob(tag)));
        var globex = await EnqueueInAsync(host, "globex", new ReportJob(Tag()));

        (await DrainAsync(host)).Should().ContainSingle();

        (await host.ValueAsync<string>($"SELECT state FROM elarion_jobs WHERE id = {globex.Id}")).Should().Be("waiting");
    }

    // What an operator sees

    [Fact]
    public async Task Spec0092_FR023_FR025_TheListAndTheJob_AnswerThePostponement_WithoutALimitForAnUnknownName() {
        var host = await DrainHostAsync(services => JobOperationsTests.ComposeModule(services, new RecordingAuditTrail()));
        var job = await PostponingAsync(host, times: 1, FiveMinutes);
        await DrainAsync(host);

        var listed = (await CallAsync<ListJobs, JobPage>(host, new ListJobs())).Items.Single(info => info.Id == job);
        var got = (await CallAsync<GetJob, JobDetails>(host, new GetJob { Id = job })).Job;
        await host.ExecuteAsync($"UPDATE elarion_jobs SET name = {"test.gone"} WHERE id = {job}");
        var unknown = (await CallAsync<GetJob, JobDetails>(host, new GetJob { Id = job })).Job;

        listed.Postponement.Should().Be(new JobPostponement {
            Waits = true, Count = 1, Total = FiveMinutes, Limit = Day, Reason = Busy
        });
        got.Postponement.Should().Be(listed.Postponement);
        unknown.Postponement.Should().Be(listed.Postponement! with { Limit = null });
    }

    [Fact]
    public async Task Spec0092_FR026_TheClientEvent_SaysThatAWaitingJobIsPostponed_AndNoMoreOnceItRuns() {
        var publisher = new RecordingPublisher();
        var host = await RunningHostAsync(configure: JobChangedTests.Events(publisher));
        var postponing = Tag();
        var failing = Tag();
        Script.On(postponing, static _ => Task.FromResult(Result.Failure(JobError.RetryAfter(TimeSpan.FromHours(1), Busy))));
        Script.On(failing, static _ => throw new InvalidOperationException("Fails."));

        var postponed = await host.EnqueueAsync(new PlainJob(postponing));
        var failed = await host.EnqueueAsync(new SlowRetryJob(failing));

        (await WaitingAgainAsync(postponed.Id)).Postponed.Should().BeTrue();
        (await WaitingAgainAsync(failed.Id)).Postponed.Should().BeFalse();
        publisher.Of(postponed.Id).Where(static p => p.Event.State != JobState.Waiting).Should()
            .OnlyContain(static p => p.Event.Postponed == false);

        async Task<JobChanged> WaitingAgainAsync(Guid id) {
            JobChanged? found = null;
            await Wait.UntilAsync(() => (found = publisher.Of(id).Select(static p => p.Event)
                .FirstOrDefault(static e => e is { State: JobState.Waiting, Attempts: 1 })) is not null);
            return found!;
        }
    }

    [Fact]
    public async Task Spec0092_FR029_APostponedAttempt_HasItsOwnOutcome_NoErrorStatus_AndIsNoRetry() {
        var name = "tel." + Guid.NewGuid().ToString("N");
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        using var spans = new ActivityCollector(JobTelemetry.ActivitySourceName);
        var host = await RunningHostAsync(configure: services =>
            TestJobs.Add<TelemetryJob>(services, name, static d => d with { Queue = "tel" }));
        var tag = Tag();
        Script.On(tag, static call => Task.FromResult(call.Attempt == 1
            ? Result.Failure(JobError.RetryAfter(TimeSpan.Zero, Busy))
            : Result.Success()));

        var job = await host.EnqueueAsync(new TelemetryJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        await Wait.UntilAsync(() => Of("elarion.jobs.attempt.duration").Count == 2);

        Of("elarion.jobs.postponed").Should().ContainSingle().Which.HasTag(JobTelemetry.QueueTag, "tel").Should().BeTrue();
        Of("elarion.jobs.retried").Should().BeEmpty();
        Of("elarion.jobs.attempt.duration").Select(static m => m.Tags[JobTelemetry.OutcomeTag])
            .Should().BeEquivalentTo(["postponed", "succeeded"]);
        var span = spans.Activities.Should().ContainSingle(a => Equals(a.GetTag(JobTelemetry.NameTag), name)
                                                                && Equals(a.GetTag(JobTelemetry.OutcomeTag), "postponed")).Which;
        span.Status.Should().Be(ActivityStatusCode.Unset);

        List<MeterCollector.Measurement> Of(string instrument) => [
            .. meters.Measurements.Where(m => m.InstrumentName == instrument && m.HasTag(JobTelemetry.NameTag, name))
        ];
    }

    // A node without a worker, whose store the test drains by the test's clock.
    private Task<JobTestHost> DrainHostAsync(Action<IServiceCollection>? configure = null, TimeSpan? maxPostponed = null) {
        return HostAsync(configure: services => {
            Drained(services, maxPostponed);
            configure?.Invoke(services);
        });
    }

    private void Drained(IServiceCollection services, TimeSpan? maxPostponed) {
        services.RemoveAll<JobWorker>();
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(_clock);
        if (maxPostponed is not { } limit) return;

        for (var i = 0; i < services.Count; i++)
            if (services[i].ImplementationInstance is JobDescriptor descriptor)
                services[i] = ServiceDescriptor.Singleton(descriptor with { MaxPostponed = limit });
    }

    private static Task<IReadOnlyList<JobAttemptReport>> DrainAsync(JobTestHost host) {
        return host.Services.GetRequiredService<IJobTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }

    private async Task<Guid> PostponingAsync(JobTestHost host, int times, TimeSpan delay) {
        return await BeforeOthersAsync(host.EnqueueAsync(new PlainJob(Postponing(times, delay, hold: false))));
    }

    private async Task<Guid> PostponingReportAsync(JobTestHost host, int times, TimeSpan delay, bool hold) {
        return await BeforeOthersAsync(host.EnqueueAsync(new ReportJob(Postponing(times, delay, hold))));
    }

    // What the test enqueues next is due later: jobs due at one time run in no order a test can rely on.
    private async Task<Guid> BeforeOthersAsync(Task<EnqueuedJob> enqueue) {
        var job = await enqueue;
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return job.Id;
    }

    // The tag of a job that postpones itself so often and then succeeds.
    private string Postponing(int times, TimeSpan delay, bool hold) {
        var tag = Tag();
        var left = times;
        Script.On(tag, _ => Task.FromResult(left-- > 0
            ? Result.Failure(JobError.RetryAfter(delay, Busy, hold))
            : Result.Success()));
        return tag;
    }

    private async Task HoldAsync(JobTestHost host, TimeSpan time) {
        await using var scope = host.CreateScope();
        await JobStatements.HoldQueueAsync(scope.Get<ISqlSession>(), JobTables.Default, Reports,
            new JobQueueHold(_clock.GetUtcNow() + time, Busy), Ct);
    }

    private static async Task PauseAsync(JobTestHost host) {
        await using var scope = host.CreateScope();
        await scope.Get<JobQueues>().PauseAsync(Reports, null, Ct);
    }

    private static async Task<QueueInfo> QueueAsync(JobTestHost host) {
        await using var scope = host.CreateScope();
        return (await scope.Get<JobQueues>().ListAsync(null, Ct)).Single(static queue => queue.Name == Reports);
    }

    private static Task<long> HoldsAsync(JobTestHost host) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_queue_holds");
    }

    private static async Task PollsAsync(JobTestHost host, int polls = 5) {
        var from = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls >= from + polls);
    }

    private static async Task<TResponse> CallAsync<TRequest, TResponse>(JobTestHost host, TRequest request) {
        await using var scope = host.CreateScope();
        scope.Get<JobOperationsTests.TestCaller>().Role = JobOperationsTests.Operator;
        var result = await scope.Get<IHandler<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
        result.IsSuccess.Should().BeTrue();
        return result.Value;
    }

    private static JobDescriptor Renamed(JobTestHost host, string rule) {
        return host.Services.GetRequiredService<JobCatalog>().For(rule == "replace" ? typeof(RenamedReplaceJob) : typeof(RenamedMergeJob));
    }

    private static string FormerNameOf(JobTestHost host, string rule) => Renamed(host, rule).Aliases[0];

    private static string KeyOf(JobTestHost host, string rule, string key) {
        return Renamed(host, rule).Key!(rule == "replace" ? new RenamedReplaceJob("", key) : new RenamedMergeJob("", key, []));
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlJobPostponementTests(PostgreSqlJobStoreFixture fixture)
    : JobPostponementTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

public sealed class SqliteJobPostponementTests(SqliteJobStoreFixture fixture)
    : JobPostponementTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>What a postponed end makes of a job's row (spec 0092), as the pure function decides it.</summary>
public sealed class JobPostponeOutcomeTests {
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Spec0092_FR001_FR009_APostponedEnd_KeepsFailuresAndLosses_AndAddsTheDelay() {
        var next = JobOutcomes.Postpone(Row(failures: 9, losses: 2, count: 3, TimeSpan.FromHours(2)),
            JobError.RetryAfter(TimeSpan.FromHours(1), "Busy."), TimeSpan.FromDays(1), Now);

        next.Should().BeEquivalentTo(new JobNext {
            State = JobStates.Waiting, DueAt = Now.AddHours(1), Failures = 9, Losses = 2,
            Postponed = new JobPostponed(4, TimeSpan.FromHours(3), "Busy.")
        });
    }

    [Fact]
    public void Spec0092_FR010_FR014_PastALoweredLimit_TheJobFails_AndTheHoldIsCapped() {
        // A build that lowered the limit reads a sum above it.
        var next = JobOutcomes.Postpone(Row(1, 0, 3, TimeSpan.FromHours(5)),
            JobError.RetryAfter(TimeSpan.FromHours(4), "Busy.", holdQueue: true), TimeSpan.FromHours(3), Now);

        next.State.Should().Be(JobStates.Failed);
        next.Failures.Should().Be(1);
        next.Error!.Code.Should().Be(JobError.PostponedTooLongCode);
        next.QueueHold.Should().Be(new JobQueueHold(Now.AddHours(3), "Busy."));
    }

    [Fact]
    public void Spec0092_FR007_ALimitOfCenturies_StaysATimeTheStoreCanKeep() {
        var next = JobOutcomes.Postpone(Row(0, 0, 0, TimeSpan.Zero),
            JobError.RetryAfter(TimeSpan.MaxValue, "Busy.", holdQueue: true), TimeSpan.MaxValue, Now);

        next.DueAt.Should().Be(JobStatements.NotDue);
        next.QueueHold!.Until.Should().Be(JobStatements.NotDue);
    }

    [Fact]
    public void Spec0092_FR005_RetryAfter_IsAnInternalErrorForADirectCaller() {
        var error = JobError.RetryAfter(TimeSpan.FromMinutes(1), holdQueue: true);

        error.Kind.Should().Be(ErrorKind.Internal);
        error.Code.Should().Be(JobError.RetryAfterCode);
        JobError.TryGetRetryAfter(error, out var delay).Should().BeTrue();
        delay.Should().Be(TimeSpan.FromMinutes(1));
        ((JobRetryAfterData)error.Data!).HoldQueue.Should().BeTrue();
    }

    private static JobRow Row(int failures, int losses, int count, TimeSpan postponed) {
        return new JobRow {
            Id = Guid.CreateVersion7(), Name = "test.job", Queue = "default", Command = "{}", State = JobStates.Running,
            SingleWaiting = false, DueOnUtc = Now, Attempt = 1, Failures = failures, Losses = losses, CancelRequested = false,
            EnqueuedOnUtc = Now, PostponedCount = count, PostponedMs = (long)postponed.TotalMilliseconds
        };
    }
}
