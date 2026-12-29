using System.Globalization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Substitution;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Schedules in the job store (spec 0069, FR-001 to FR-021, FR-037, FR-038, SC-004): the step of the claim that enqueues
/// a schedule's job once across nodes, by a clock the test moves. Most tests drive the step one claim at a time on a
/// node whose worker does not run; the ones of several running nodes let the workers poll.
/// </summary>
public abstract class ScheduleStoreTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Name = "test.scheduled";
    private const string FormerName = "test.scheduled-former";

    // PostgreSQL keeps microseconds: the clock starts at a time the store keeps whole, at the start of a minute.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
    private readonly Variables _variables = new();

    private DateTimeOffset Now => _clock.GetUtcNow();

    [Fact]
    public async Task Spec0069_FR001_FR007_AnOccurrenceEnqueuesTheJobOnce_ThoughTwoNodesHandleItAtTheSameTime() {
        var host = await ScheduledHostAsync(Every("1m"));
        var peer = ScheduledPeer(host, Every("1m"));

        for (var occurrence = 0; occurrence < 5; occurrence++) {
            await Task.WhenAll(StepAsync(host), StepAsync(peer));
            // Run it, or the waiting run covers the next time (FR-014).
            await DrainAsync(host);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        var jobs = await JobsAsync(host);
        jobs.Should().HaveCount(5, "an interval starts at once, and each of the five times enqueued once");
        jobs.Select(static job => job.PlannedFor).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Spec0069_FR007_TwoRunningNodes_RunEachTimeOnce() {
        var host = await ScheduledHostAsync(Cron("* * * * *"), running: true);
        await ScheduledPeerAsync(host, Cron("* * * * *"), running: true);
        // The first poll creates the row; a cron expression starts at its next time.
        await Wait.UntilAsync(async () => await RowCountAsync(host) == 1);

        for (var minute = 1; minute <= 5; minute++) {
            _clock.Advance(TimeSpan.FromMinutes(1));
            var expected = minute;
            await Wait.UntilAsync(async () => await host.CountBusinessRowsAsync(ScheduledJob.Scheduled) == expected,
                describe: () => $"run {expected}");
        }

        // A few more polls of both nodes, and still once per time.
        var polls = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > polls + 5);
        (await host.CountBusinessRowsAsync(ScheduledJob.Scheduled)).Should().Be(5);
        (await JobsAsync(host)).Should().HaveCount(5);
    }

    [Fact]
    public async Task Spec0069_FR007_APollInWhichNoTimeIsDue_ReadsNoScheduleRow_AndOneThatIsDueReadsOnce() {
        var host = await ScheduledHostAsync(Cron("30 10 * * *"), running: true);
        await Wait.UntilAsync(async () => await RowCountAsync(host) == 1);
        var polls = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > polls + 20);

        // The first poll read the rows, and the claim that created the row left this node's copy current.
        host.Upkeep.ScheduleReads.Should().Be(1, "a poll in which no time is due by the node's copy sends no statement");

        _clock.SetUtcNow(new DateTimeOffset(2026, 6, 1, 10, 30, 0, TimeSpan.Zero));
        await Wait.UntilAsync(async () => await host.CountBusinessRowsAsync(ScheduledJob.Scheduled) == 1);
        polls = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > polls + 20);
        host.Upkeep.ScheduleReads.Should().Be(host.Services.GetRequiredService<INodeHints>().ReachesOtherNodes ? 2 : 1,
            "one of several nodes reads the time that came due once, and it is handled in the claim");
    }

    // ADR-0322: the step reads the row it locks, and nobody else is there to have handled the time.
    [Fact]
    public async Task OnTheOnlyNode_ATimeThatIsDue_IsHandledOnce_WithoutReadingTheRowsFirst() {
        var host = await RunningHostAsync(configure: AddClockAnd(services => {
            services.AddElarionNodeHints(static options => options.SeveralNodes = false);
            AddScheduled<ScheduledJob>(services, Name, Cron("30 10 * * *"));
        }));
        await Wait.UntilAsync(async () => await RowCountAsync(host) == 1);

        for (var day = 1; day <= 3; day++) {
            _clock.SetUtcNow(new DateTimeOffset(2026, 6, day, 10, 30, 0, TimeSpan.Zero));
            var expected = day;
            await Wait.UntilAsync(async () => await host.CountBusinessRowsAsync(ScheduledJob.Scheduled) == expected);
        }

        (await JobsAsync(host)).Should().HaveCount(3);
        host.Upkeep.ScheduleReads.Should().Be(1);
    }

    [Fact]
    public async Task Spec0069_FR024_OnOneDatabase_AScheduleRunsOnce_InNoTenant() {
        var host = await HostAsync(configure: AddClockAnd(services => {
            services.AddSingleton<Elarion.Abstractions.MultiTenancy.ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
            AddScheduled<ScheduledJob>(services, Name, Every("1h"));
        }));
        await StepAsync(host);
        await DrainAsync(host);

        Script.CallsOf(ScheduledJob.Scheduled).Should().ContainSingle().Which.TenantId.Should().BeNull();
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE tenant_id IS NULL AND schedule_name = {Name}"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Spec0069_FR008_FR016_TimesMissedWhileNoNodeRan_LeadToOneRun_PlannedForTheLast() {
        var host = await ScheduledHostAsync(Cron("*/5 * * * *"));
        await StepAsync(host);
        (await JobsAsync(host)).Should().BeEmpty("a cron expression starts at its next time");

        _clock.Advance(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(7));
        await StepAsync(host);

        var job = (await JobsAsync(host)).Should().ContainSingle().Which;
        job.PlannedFor.Should().Be(new DateTimeOffset(2026, 6, 1, 13, 5, 0, TimeSpan.Zero));
        await DrainAsync(host);
        var call = Script.CallsOf(ScheduledJob.Scheduled).Should().ContainSingle().Which;
        call.PlannedFor.Should().Be(job.PlannedFor, "the handler reads the time its run was planned for");
    }

    [Fact]
    public async Task Spec0069_FR016_AJobEnqueuedOtherwise_HasNoPlannedTime() {
        var host = await ScheduledHostAsync(Every("1h"));
        var tag = Tag();
        var plain = await host.EnqueueAsync(new PlainJob(tag));
        await DrainAsync(host);

        Script.CallsOf(tag).Should().ContainSingle().Which.PlannedFor.Should().BeNull();
        (await host.GetAsync(plain.Id)).PlannedFor.Should().BeNull();
    }

    [Fact]
    public async Task Spec0069_FR009_ACronScheduleStartsAtItsNextTime_AndAnIntervalAtOnce() {
        var cron = await ScheduledHostAsync(Cron("30 10 * * *"));
        await StepAsync(cron);
        (await JobsAsync(cron)).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromMinutes(29));
        await StepAsync(cron);
        (await JobsAsync(cron)).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await StepAsync(cron);
        (await JobsAsync(cron)).Should().ContainSingle().Which.PlannedFor.Should().Be(Now);

        var every = await ScheduledHostAsync(Every("1h"));
        await StepAsync(every);
        (await JobsAsync(every)).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0069_FR010_EveryCountsFromTheTimeTheScheduleLastEnqueued_AcrossARestart() {
        var host = await ScheduledHostAsync(Every("1h"));
        await StepAsync(host);
        await DrainAsync(host);
        var started = Now;
        _clock.Advance(TimeSpan.FromMinutes(59));
        await StepAsync(host);
        (await JobsAsync(host)).Should().HaveCount(1);

        // A node of a later deployment, with a worker that never saw the schedule.
        var restarted = ScheduledPeer(host, Every("1h"));
        await StepAsync(restarted);
        (await JobsAsync(host)).Should().HaveCount(1);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await StepAsync(restarted);

        var jobs = await JobsAsync(host);
        jobs.Should().HaveCount(2);
        jobs[1].PlannedFor.Should().Be(started + TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task Spec0069_FR012_TwoDefinitionsAtOnce_AsInARollingDeployment_EnqueueEachTimeOnce() {
        var hourly = await ScheduledHostAsync(Every("1h"));
        var halfHourly = ScheduledPeer(hourly, Every("30m"));
        await StepAsync(hourly);
        await DrainAsync(hourly);

        for (var step = 0; step < 4; step++) {
            _clock.Advance(TimeSpan.FromMinutes(30));
            await Task.WhenAll(StepAsync(hourly), StepAsync(halfHourly));
            await DrainAsync(hourly);
        }

        // Each node computes the next time from the row: the shorter definition decides, and no time runs twice.
        var jobs = await JobsAsync(hourly);
        jobs.Should().HaveCount(5);
        jobs.Select(static job => job.PlannedFor).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Spec0069_FR013_TwoRunsOfAScheduleWithoutAKey_DoNotRunAtTheSameTime() {
        var host = await ScheduledHostAsync(Every("1h"));
        var schedules = Schedules(host);
        var first = await schedules.RunNowAsync(Name, Ct);
        var second = await schedules.RunNowAsync(Name, Ct);

        Script.On(ScheduledJob.Scheduled, async call => {
            await Script.GateAsync(Name, call.Token);
            return Result.Success();
        });
        await host.Worker.StartAsync(Ct);
        await Wait.UntilAsync(() => Script.CallsOf(ScheduledJob.Scheduled).Count == 1);
        var polls = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > polls + 5);

        // The schedule's job has the job's name as its key.
        (await host.GetAsync(first!.Id)).State.Should().NotBe((await host.GetAsync(second!.Id)).State);
        Script.Release(Name);
        await host.WaitForStateAsync(second.Id, JobState.Succeeded);
        await host.Worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Spec0069_FR014_ATimeThatComesDueWhileTheRunWaits_IsCoveredByIt_ThenAndLater() {
        var host = await ScheduledHostAsync(Every("1m"));
        await StepAsync(host);
        var waiting = (await JobsAsync(host)).Should().ContainSingle().Which;

        _clock.Advance(TimeSpan.FromMinutes(1));
        await StepAsync(host);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await StepAsync(host);

        var covering = (await JobsAsync(host)).Should().ContainSingle("the waiting run covers the times").Which;
        covering.Id.Should().Be(waiting.Id);
        covering.PlannedFor.Should().Be(Now, "a run that covers several times is planned for the latest");

        await DrainAsync(host);
        await StepAsync(host);
        (await JobsAsync(host)).Should().ContainSingle("the run ended, and its times were handled; none is due");

        _clock.Advance(TimeSpan.FromMinutes(1));
        await StepAsync(host);
        (await JobsAsync(host)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Spec0069_FR015_ATimeThatComesDueWhileTheRunWaitsForARetry_EndsItAsFailed_AndTakesItsPlace() {
        var host = await ScheduledHostAsync(Every("1m"),
            shape: static d => d with { RetryPolicy = JobStoreRegistration.SlowRetry });
        Script.On(ScheduledJob.Scheduled, static call => Task.FromResult(call.Attempt == 1
            ? Result.Failure(AppError.Internal("Down.", "test.down"))
            : Result.Success()));
        await StepAsync(host);
        await DrainAsync(host);
        var retrying = (await JobsAsync(host)).Should().ContainSingle().Which;
        retrying.State.Should().Be(JobState.Waiting, "it waits ten seconds for its retry");

        _clock.Advance(TimeSpan.FromMinutes(1));
        await StepAsync(host);

        var jobs = await JobsAsync(host);
        jobs.Should().HaveCount(2);
        jobs[0].State.Should().Be(JobState.Failed);
        jobs[0].LastError!.Code.Should().Be("job.overtaken");
        jobs[1].State.Should().Be(JobState.Waiting);
        jobs[1].PlannedFor.Should().Be(Now);
    }

    [Fact]
    public async Task Spec0092_FR003_ATimeThatComesDueWhileTheRunIsPostponed_IsCoveredByIt_AlsoWhenItFailedBefore() {
        var host = await ScheduledHostAsync(Every("1m"),
            shape: static d => d with { RetryPolicy = JobStoreRegistration.SlowRetry });
        Script.On(ScheduledJob.Scheduled, static call => Task.FromResult(call.Attempt switch {
            1 => Result.Failure(AppError.Internal("Down.", "test.down")),
            2 => Result.Failure(AppError.RetryAfter(TimeSpan.FromMinutes(30), "Busy.")),
            _ => Result.Success()
        }));
        await StepAsync(host);
        await DrainAsync(host);
        _clock.Advance(TimeSpan.FromSeconds(10));
        await DrainAsync(host);
        var postponed = (await JobsAsync(host)).Should().ContainSingle().Which;
        postponed.Postponement!.Waits.Should().BeTrue();

        _clock.Advance(TimeSpan.FromMinutes(1));
        await StepAsync(host);

        var job = (await JobsAsync(host)).Should().ContainSingle("a new run would be refused as well").Which;
        job.State.Should().Be(JobState.Waiting);
        job.DueAt.Should().Be(postponed.DueAt);
        job.PlannedFor.Should().Be(Now - TimeSpan.FromSeconds(10), "the schedule's time was ten seconds ago");
    }

    [Fact]
    public async Task Spec0069_FR017_TheSchedulesAreListed_WithDefinitionNextTimeLastTimeLastJobAndPause() {
        var host = await ScheduledHostAsync(Cron("0 3 * * *", "Europe/Vienna"));
        var schedules = Schedules(host);

        var unseen = (await schedules.ListAsync(Ct)).Should().ContainSingle().Which;
        unseen.Name.Should().Be(Name);
        unseen.Cron.Should().Be("0 3 * * *");
        unseen.TimeZone.Should().Be("Europe/Vienna");
        unseen.IsEnabled.Should().BeTrue();
        unseen.HandledUntil.Should().BeNull("no worker saw it yet");
        unseen.NextAt.Should().Be(new DateTimeOffset(2026, 6, 2, 1, 0, 0, TimeSpan.Zero));

        await StepAsync(host);
        _clock.SetUtcNow(new DateTimeOffset(2026, 6, 2, 1, 0, 0, TimeSpan.Zero));
        await StepAsync(host);
        (await schedules.PauseAsync(Name, "maintenance", Ct)).Should().BeTrue();

        var listed = (await schedules.GetAsync(Name, Ct))!;
        listed.HandledUntil.Should().Be(Now);
        listed.LastJobId.Should().Be((await JobsAsync(host)).Single().Id);
        listed.IsPaused.Should().BeTrue();
        listed.PauseNote.Should().Be("maintenance");
        listed.NextAt.Should().BeNull("a paused schedule has no next run");
        (await schedules.GetAsync("test.unknown", Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0069_FR018_FR019_APauseOnOneNodeHoldsOnAnother_AndAResumeDoesNotCatchUp() {
        var host = await ScheduledHostAsync(Every("10m"));
        var other = ScheduledPeer(host, Every("10m"));
        await StepAsync(other);
        await DrainAsync(other);
        var schedules = Schedules(host);
        (await schedules.PauseAsync(Name, "migration", Ct)).Should().BeTrue();

        for (var step = 0; step < 3; step++) {
            _clock.Advance(TimeSpan.FromMinutes(10));
            await StepAsync(other);
        }

        (await JobsAsync(host)).Should().ContainSingle("only the run from before the pause");
        (await RowAsync(host)).HandledUntil.Should().Be(Now, "a paused schedule's times are handled as they pass");

        _clock.Advance(TimeSpan.FromMinutes(5));
        (await schedules.ResumeAsync(Name, Ct)).Should().BeTrue();
        await StepAsync(other);
        (await JobsAsync(host)).Should().ContainSingle("the times of the pause are not caught up");

        _clock.Advance(TimeSpan.FromMinutes(10));
        await StepAsync(other);
        (await JobsAsync(host)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Spec0069_FR018_APauseLeavesARunInProgressAlone() {
        var host = await ScheduledHostAsync(Every("1h"));
        await StepAsync(host);
        var running = (await JobsAsync(host)).Should().ContainSingle().Which;
        await ClaimAsAsync(host, running.Id, Guid.CreateVersion7());

        (await Schedules(host).PauseAsync(Name, null, Ct)).Should().BeTrue();

        (await host.GetAsync(running.Id)).State.Should().Be(JobState.Running);
    }

    [Fact]
    public async Task Spec0082_FR016_PausingAPausedSchedule_ReplacesTheNote_AndKeepsTheTimeOfTheFirstPause() {
        var host = await ScheduledHostAsync(Every("1h"));
        await StepAsync(host);
        var schedules = Schedules(host);
        var pausedAt = Now;
        (await schedules.PauseAsync(Name, "migration", Ct)).Should().BeTrue();

        _clock.Advance(TimeSpan.FromMinutes(30));
        (await schedules.PauseAsync(Name, "migration takes longer", Ct)).Should().BeTrue();

        var schedule = (await schedules.GetAsync(Name, Ct))!;
        schedule.PauseNote.Should().Be("migration takes longer");
        schedule.PausedAt.Should().Be(pausedAt, "paused since is when the runs stopped");
        (await RowAsync(host)).PausedOnUtc.Should().Be(pausedAt);
    }

    [Fact]
    public async Task Spec0069_FR019_EnablingAScheduleDoesNotCatchUp() {
        _variables["on"] = "false";
        var host = await ScheduledHostAsync(Every("10m") with { Enabled = "${on}" });
        // A node polls while it is off: its times are handled as they pass.
        for (var step = 0; step < 3; step++) {
            await StepAsync(host);
            _clock.Advance(TimeSpan.FromMinutes(10));
        }

        await StepAsync(host);

        (await JobsAsync(host)).Should().BeEmpty();
        _variables["on"] = "true";
        _clock.Advance(TimeSpan.FromMinutes(5));
        await StepAsync(host);
        (await JobsAsync(host)).Should().BeEmpty("the switched-off times were handled as they passed");

        _clock.Advance(TimeSpan.FromMinutes(5));
        await StepAsync(host);
        (await JobsAsync(host)).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0069_FR020_RunNowEnqueuesTheJob_WithoutChangingTheSchedule() {
        var host = await ScheduledHostAsync(Every("1h"));
        await StepAsync(host);
        await DrainAsync(host);
        var before = await RowAsync(host);

        _clock.Advance(TimeSpan.FromMinutes(10));
        var now = await Schedules(host).RunNowAsync(Name, Ct);

        now.Should().NotBeNull();
        var job = await host.GetAsync(now!.Id);
        job.State.Should().Be(JobState.Waiting);
        job.PlannedFor.Should().BeNull("it was not planned by the clock");
        (await RowAsync(host)).HandledUntil.Should().Be(before.HandledUntil);
        _clock.Advance(TimeSpan.FromMinutes(50));
        await DrainAsync(host);
        await StepAsync(host);
        (await JobsAsync(host)).Should().HaveCount(3, "the next time still comes an hour after the last");
        (await Schedules(host).RunNowAsync("test.unknown", Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0069_FR021_TheLastTwentySucceededRunsOfASchedule_AreKept_WhateverTheRetentionOfOtherJobs() {
        var host = await ScheduledHostAsync(Every("1h"));
        var ended = Now - TimeSpan.FromDays(30);
        for (var run = 0; run < 25; run++)
            await StoreRunAsync(host, Name, ended + TimeSpan.FromHours(run));
        // Young runs beyond the twenty go too, as an hourly job's runs do within a day.
        for (var run = 0; run < 3; run++)
            await StoreRunAsync(host, "test.other-scheduled", Now - TimeSpan.FromMinutes(run));
        var plain = await StoreRunAsync(host, null, ended);

        var purged = await PurgeAsync(host, succeeded: TimeSpan.FromDays(7));

        purged.Should().Be(6, "five runs past the twenty, and the plain job past its retention");
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE schedule_name = {Name}")).Should().Be(20);
        (await host.ValueAsync<DateTimeOffset>(
                $"SELECT min(ended_on_utc) FROM elarion_jobs WHERE schedule_name = {Name}"))
            .Should().Be(ended + TimeSpan.FromHours(5), "the newest twenty are kept");
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE id = {plain}")).Should().Be(0);
        (await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_jobs WHERE schedule_name = {"test.other-scheduled"}")).Should().Be(3);
    }

    [Fact]
    public async Task Spec0069_FR037_ARenamedJobKeepsItsSchedulesPauseNoteAndTime_AlsoAfterTheFormerNameIsDropped() {
        var former = await HostAsync(configure: AddClockAnd(services => AddScheduled<ScheduledJob>(services, FormerName, Every("10m"))));
        await StepAsync(former);
        (await Schedules(former).PauseAsync(FormerName, "audit", Ct)).Should().BeTrue();
        var handled = (await RowAsync(former, FormerName)).HandledUntil;

        var renamed = Peer(former, AddClockAnd(services => AddScheduled<ScheduledJob>(services, Name, Every("10m"),
            static d => d with { Aliases = [FormerName] })));
        await StepAsync(renamed);

        var row = await RowAsync(renamed, Name);
        row.PausedOnUtc.Should().NotBeNull();
        row.PauseNote.Should().Be("audit");
        row.HandledUntil.Should().Be(handled);
        (await RowAsync(renamed, FormerName)).RenamedTo.Should().Be(Name);
        var info = (await Schedules(renamed).GetAsync(FormerName, Ct))!;
        info.Name.Should().Be(Name, "the former name finds the renamed job");
        info.PauseNote.Should().Be("audit");

        // A later version drops the alias: the row under the new name holds.
        var later = Peer(former, AddClockAnd(services => AddScheduled<ScheduledJob>(services, Name, Every("10m"))));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await StepAsync(later);
        (await RowAsync(later, Name)).PauseNote.Should().Be("audit");
        (await JobsOfBothAsync(later)).Should().ContainSingle("the run from before the pause, and none while paused");
    }

    [Fact]
    public async Task Spec0069_FR038_NodesWithTheFormerAndTheNewName_EnqueueEachTimeOnce_AndAPauseHoldsOnBoth() {
        var former = await HostAsync(configure: AddClockAnd(services => AddScheduled<ScheduledJob>(services, FormerName, Every("10m"))));
        await StepAsync(former);
        await DrainAsync(former);
        var renamed = Peer(former, AddClockAnd(services => AddScheduled<ScheduledJob>(services, Name, Every("10m"),
            static d => d with { Aliases = [FormerName] })));

        for (var step = 0; step < 4; step++) {
            _clock.Advance(TimeSpan.FromMinutes(10));
            // Either node first, then both at once.
            if (step % 2 == 0) {
                await StepAsync(former);
                await StepAsync(renamed);
            }
            else {
                await Task.WhenAll(StepAsync(renamed), StepAsync(former));
            }

            await DrainAsync(renamed);
        }

        var runs = await JobsOfBothAsync(former);
        runs.Should().HaveCount(5, "the first time and four more, each once");
        runs.Select(static job => job.PlannedFor).Should().OnlyHaveUniqueItems();

        // Paused through the former name on the node of the former version: the new one holds too.
        (await Schedules(former).PauseAsync(FormerName, "hold", Ct)).Should().BeTrue();
        _clock.Advance(TimeSpan.FromMinutes(10));
        await StepAsync(renamed);
        await StepAsync(former);
        (await JobsOfBothAsync(former)).Should().HaveCount(5);
        (await RowAsync(renamed, Name)).PauseNote.Should().Be("hold");
    }

    [Fact]
    public async Task Spec0069_FR037_AFormerNameTakenByAnotherJob_StartsAScheduleOfItsOwn() {
        var former = await HostAsync(configure: AddClockAnd(services => AddScheduled<ScheduledJob>(services, FormerName, Every("10m"))));
        await StepAsync(former);
        await Schedules(former).PauseAsync(FormerName, "old", Ct);
        var renamed = Peer(former, AddClockAnd(services => AddScheduled<ScheduledJob>(services, Name, Every("10m"),
            static d => d with { Aliases = [FormerName] })));
        await StepAsync(renamed);

        // A later version drops the alias, and another job takes the free name.
        var taken = Peer(former, AddClockAnd(services => {
            AddScheduled<ScheduledJob>(services, Name, Every("10m"));
            AddScheduled<OtherScheduledJob>(services, FormerName, Every("10m"));
        }));
        await StepAsync(taken);

        var own = await RowAsync(taken, FormerName);
        own.RenamedTo.Should().BeNull();
        own.PausedOnUtc.Should().BeNull("the pause belongs to the renamed job");
        (await RowAsync(taken, Name)).PauseNote.Should().Be("old");
        (await JobsOfBothAsync(taken)).Where(static job => job.Name == FormerName)
            .Should().HaveCount(2, "the new job's interval starts at once, beside the first job's first run");
    }

    [Fact]
    public async Task Spec0069_FR038_ATimeThatWaitsForARunUnderTheFormerName_IsHandledWhenThatRunEnds_WithoutARestart() {
        const string gate = "former-run";
        Script.Default = async call => {
            await Script.GateAsync(gate, call.Token);
            return Result.Success();
        };
        var former = await HostAsync(configure: AddClockAnd(services => AddScheduled<ScheduledJob>(services, FormerName, Every("10m"))));
        await StepAsync(former);
        // The only node from now on knows the new name: its upkeep moves the row, and its worker runs the former name's job.
        var renamed = Peer(former, AddClockAnd(services => AddScheduled<ScheduledJob>(services, Name, Every("10m"),
            static d => d with { Aliases = [FormerName] })));
        await renamed.StartWorkerAsync();
        await Wait.UntilAsync(async () => await renamed.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_queue_messages WHERE state = {"running"} AND key = {"job:" + FormerName}") == 1);
        await Wait.UntilAsync(async () => (await RowAsync(renamed, FormerName)).RenamedTo == Name);

        _clock.Advance(TimeSpan.FromMinutes(10));
        var polls = renamed.Worker.Polls;
        await Wait.UntilAsync(() => renamed.Worker.Polls > polls + 10);
        (await JobsOfBothAsync(renamed)).Should().ContainSingle("the time waits while the run under another key goes on");

        Script.Release(gate);
        await Wait.UntilAsync(async () => (await JobsOfBothAsync(renamed)).Count == 2,
            describe: () => "the next run, once the former name's run ended");
        (await JobsAsync(renamed)).Should().ContainSingle("the next run is the new name's");
    }

    [Fact]
    public async Task Spec0069_FR038_ANodeOfTheOldestVersion_FollowsTwoRenames_AndResetsNoForwardingRow() {
        const string first = "test.scheduled-first";
        const string second = "test.scheduled-second";
        var oldest = await HostAsync(configure: AddClockAnd(services => AddScheduled<ScheduledJob>(services, first, Every("10m"))));
        // Renamed first to second, then second to Name, by nodes of two later versions; Name's row is paused.
        var handled = Now - TimeSpan.FromMinutes(11);
        await oldest.ExecuteAsync(
            $"""
             INSERT INTO elarion_job_schedules (name, handled_until, last_job_id, paused_on_utc, pause_note, renamed_to)
             VALUES ({first}, {handled}, NULL, NULL, NULL, {second}),
                    ({second}, {handled}, NULL, NULL, NULL, {Name}),
                    ({Name}, {handled}, NULL, {handled}, {"kept"}, NULL)
             """);

        await StepAsync(oldest);

        (await RowAsync(oldest, first)).RenamedTo.Should().Be(second);
        (await RowAsync(oldest, second)).RenamedTo.Should().Be(Name);
        var paused = await RowAsync(oldest, Name);
        paused.PausedOnUtc.Should().Be(handled);
        paused.PauseNote.Should().Be("kept");
        paused.HandledUntil.Should().Be(Now, "the pause holds the time on the row the chain ends at");
        (await JobsOfAsync(oldest, first, second, Name)).Should().BeEmpty();

        await oldest.ExecuteAsync(
            $"UPDATE elarion_job_schedules SET paused_on_utc = NULL, pause_note = NULL WHERE name = {Name}");
        _clock.Advance(TimeSpan.FromMinutes(10));
        await StepAsync(oldest);

        var run = (await JobsOfAsync(oldest, first, second, Name)).Should().ContainSingle().Subject;
        (await RowAsync(oldest, Name)).LastJobId.Should().Be(run.Id, "the run is enqueued through the row the chain ends at");
        (await RowAsync(oldest, first)).RenamedTo.Should().Be(second);
        (await RowAsync(oldest, second)).RenamedTo.Should().Be(Name);
    }

    [Fact]
    public async Task Spec0069_SC004_NodesKilledAtRandomOver100Times_LeaveEachTimesEffectOnce() {
        var random = new Random(4);
        Script.Default = static async call => {
            await call.WriteRowAsync(call.PlannedFor!.Value.ToString("O", CultureInfo.InvariantCulture));
            return Result.Success();
        };
        var first = await ScheduledHostAsync(Cron("* * * * *"), running: true);
        var nodes = new List<JobTestHost> { first, await ScheduledPeerAsync(first, Cron("* * * * *"), running: true) };
        await Wait.UntilAsync(async () => await RowCountAsync(first) == 1);
        var kills = 0;

        for (var minute = 1; minute <= 100; minute++) {
            _clock.Advance(TimeSpan.FromMinutes(1));
            if (random.Next(10) == 0) {
                // Killed at once, or a moment later while the run may be under way.
                var victim = random.Next(nodes.Count);
                if (random.Next(2) == 0) await Task.Delay(random.Next(5, 60), Ct);
                nodes[victim].Crash();
                nodes.RemoveAt(victim);
                nodes.Add(await ScheduledPeerAsync(first, Cron("* * * * *"), running: true));
                kills++;
            }

            var planned = Now.ToString("O", CultureInfo.InvariantCulture);
            await Wait.UntilAsync(async () => await first.CountBusinessRowsAsync(planned) >= 1,
                describe: () => $"the effect of {planned}; {Diagnostics()}");
        }

        kills.Should().BeGreaterThan(0);
        var start = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        for (var minute = 1; minute <= 100; minute++) {
            var planned = (start + TimeSpan.FromMinutes(minute)).ToString("O", CultureInfo.InvariantCulture);
            (await first.CountBusinessRowsAsync(planned)).Should().Be(1, $"the time {planned} took effect once");
        }
    }

    // A host whose clock is the test's, with the variables, and the scheduled job of the test.
    private Task<JobTestHost> ScheduledHostAsync(JobSchedule schedule, bool running = false,
        Func<JobDescriptor, JobDescriptor>? shape = null) {
        var configure = AddClockAnd(services => AddScheduled<ScheduledJob>(services, Name, schedule, shape));
        return running ? RunningHostAsync(configure: configure) : HostAsync(configure: configure);
    }

    private JobTestHost ScheduledPeer(JobTestHost host, JobSchedule schedule) {
        return Peer(host, AddClockAnd(services => AddScheduled<ScheduledJob>(services, Name, schedule)));
    }

    private async Task<JobTestHost> ScheduledPeerAsync(JobTestHost host, JobSchedule schedule, bool running) {
        var peer = ScheduledPeer(host, schedule);
        if (running) await peer.StartWorkerAsync();
        return peer;
    }

    private Action<IServiceCollection> AddClockAnd(Action<IServiceCollection> then) {
        return services => {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IVariableSource>(_variables);
            then(services);
        };
    }

    // The job of a schedule as the generator registers it: without [JobKey], keyed by its name (FR-013).
    internal static void AddScheduled<TCommand>(IServiceCollection services, string name, JobSchedule schedule,
        Func<JobDescriptor, JobDescriptor>? shape = null) where TCommand : class, ITestJob, new() {
        TestJobs.Add<TCommand>(services, name, descriptor => {
            var shaped = shape?.Invoke(descriptor) ?? descriptor;
            return shaped with {
                Schedule = schedule with { CreateCommand = static () => new TCommand() },
                Key = shaped.Key ?? (_ => name)
            };
        }, isolation: System.Data.IsolationLevel.ReadUncommitted);
    }

    private static JobSchedule Every(string every) {
        return new JobSchedule { Every = every, CreateCommand = static () => new ScheduledJob() };
    }

    private static JobSchedule Cron(string cron, string? timeZone = null) {
        return new JobSchedule { Cron = cron, TimeZone = timeZone, CreateCommand = static () => new ScheduledJob() };
    }

    // One schedule step of the node, as the claim of its worker makes it.
    private static Task StepAsync(JobTestHost host) {
        return JobDrain.StartSchedulesAsync(host.Services);
    }

    private static Task DrainAsync(JobTestHost host) {
        return JobDrain.RunAsync(host.Services);
    }

    private static ISchedules Schedules(JobTestHost host) {
        return new ScopedSchedules(host);
    }

    // The schedule's jobs, oldest first.
    private static Task<List<JobInfo>> JobsAsync(JobTestHost host) {
        return JobsOfAsync(host, Name);
    }

    private static Task<List<JobInfo>> JobsOfBothAsync(JobTestHost host) {
        return JobsOfAsync(host, Name, FormerName);
    }

    private static async Task<List<JobInfo>> JobsOfAsync(JobTestHost host, params string[] scheduleNames) {
        await using var scope = host.CreateScope();
        IReadOnlyCollection<string> names = scheduleNames;
        var ids = await scope.Session.QueryValuesAsync<Guid>(
            $"SELECT id FROM elarion_jobs WHERE schedule_name IN {names} ORDER BY enqueued_on_utc, id", Ct);
        var jobs = new List<JobInfo>(ids.Count);
        foreach (var id in ids) jobs.Add(await host.GetAsync(id));
        return jobs;
    }

    private static Task<long> RowCountAsync(JobTestHost host) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_schedules");
    }

    private static async Task<ScheduleRead> RowAsync(JobTestHost host, string name = Name) {
        await using var scope = host.CreateScope();
        await using var store = JobStores.OpenForCaller(scope.Get<IServiceProvider>());
        var rows = await ScheduleRows.ReadAllAsync(store, Ct);
        return rows[name];
    }

    // A succeeded run as the store keeps it, of the schedule's row name, or a plain job for null.
    private static async Task<Guid> StoreRunAsync(JobTestHost host, string? scheduleName, DateTimeOffset ended) {
        var id = Guid.CreateVersion7();
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_jobs (id, name, queue, command, state, enqueued_on_utc, attempts, ended_on_utc, schedule_name, holds_key)
             VALUES ({id}, {scheduleName ?? "test.plain"}, {"default"}, {"{}"}, {"succeeded"}, {ended}, 1, {ended}, {scheduleName}, {false})
             """);
        return id;
    }

    private Task<int> PurgeAsync(JobTestHost host, TimeSpan succeeded) {
        return PurgeAsync(host, Now, succeeded, TimeSpan.FromDays(30));
    }

    // Configuration a test changes while the nodes run.
    private sealed class Variables : IVariableSource {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _values = new();

        public string? this[string key] {
            set => _values[key] = value;
        }

        public bool TryGetValue(string key, out string? value) {
            return _values.TryGetValue(key, out value);
        }
    }

    // ISchedules on a scope of its own per call, as an operator's request has.
    private sealed class ScopedSchedules(JobTestHost host) : ISchedules {
        public ValueTask<IReadOnlyList<ScheduleInfo>> ListAsync(CancellationToken ct = default) {
            return CallAsync(schedules => schedules.ListAsync(ct));
        }

        public ValueTask<ScheduleInfo?> GetAsync(string name, CancellationToken ct = default) {
            return CallAsync(schedules => schedules.GetAsync(name, ct));
        }

        public ValueTask<bool> PauseAsync(string name, string? note = null, CancellationToken ct = default) {
            return CallAsync(schedules => schedules.PauseAsync(name, note, ct));
        }

        public ValueTask<bool> ResumeAsync(string name, CancellationToken ct = default) {
            return CallAsync(schedules => schedules.ResumeAsync(name, ct));
        }

        public ValueTask<EnqueuedJob?> RunNowAsync(string name, CancellationToken ct = default) {
            return CallAsync(schedules => schedules.RunNowAsync(name, ct));
        }

        private async ValueTask<T> CallAsync<T>(Func<ISchedules, ValueTask<T>> call) {
            await using var scope = host.CreateScope();
            return await call(scope.Get<ISchedules>());
        }
    }
}

/// <summary>Schedules on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlScheduleStoreTests(PostgreSqlJobStoreFixture fixture)
    : ScheduleStoreTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Schedules on SQLite.</summary>
public sealed class SqliteScheduleStoreTests(SqliteJobStoreFixture fixture)
    : ScheduleStoreTests(fixture), IClassFixture<SqliteJobStoreFixture>;
