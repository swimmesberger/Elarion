using System.Data.Common;
using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The metrics of jobs (spec 0068, FR-048), by job name, of what
/// committed, each once, on the node that wrote it. Each test registers its job under a name of its own, so what it
/// asserts on is its own though the collectors listen process-wide.
/// </summary>
public abstract class JobTelemetryTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private readonly string _name = "tel." + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0068_FR048_ASucceededAttempt_IsAnEndAndADuration_TaggedByNameQueueAndOutcomeOnly(bool transactional) {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var host = await RunningHostAsync(configure: Job(transactional: transactional));

        var job = await host.EnqueueAsync(new TelemetryJob(Tag()));
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.attempt.duration").Count == 1);

        Of(meters, "elarion.jobs.ended").Should().ContainSingle().Which.HasTag(JobTelemetry.OutcomeTag, "succeeded")
            .Should().BeTrue();
        Of(meters, "elarion.jobs.attempt.duration").Single().HasTag(JobTelemetry.OutcomeTag, "succeeded").Should().BeTrue();
        Of(meters, null).SelectMany(static m => m.Tags.Keys).Distinct().Should()
            .BeSubsetOf([JobTelemetry.NameTag, JobTelemetry.QueueTag, JobTelemetry.OutcomeTag],
                "a metric carries no key, command, tenant or id");
    }

    [Fact]
    public async Task Spec0068_FR048_FailedAttempts_CountAsRetries_ThenTheJobEndsAsFailed() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var host = await RunningHostAsync(configure: Job(shape: static d => d with { RetryPolicy = JobStoreRegistration.QuickRetry }));
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Failure(AppError.Internal("Down.", "test.down"))));

        var job = await host.EnqueueAsync(new TelemetryJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Failed);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.attempt.duration").Count == 3);

        Sum(meters, "elarion.jobs.retried").Should().Be(2);
        Of(meters, "elarion.jobs.ended").Should().ContainSingle().Which.HasTag(JobTelemetry.OutcomeTag, "failed")
            .Should().BeTrue();
        Of(meters, "elarion.jobs.attempt.duration").Select(static m => m.Tags[JobTelemetry.OutcomeTag])
            .Should().BeEquivalentTo(["retry", "retry", "failed"]);
    }

    [Fact]
    public async Task Spec0068_FR048_ACancelledRunningJob_AndACancelledWaitingJob_EachEndOnceAsCancelled() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var host = await RunningHostAsync(configure: Job(transactional: false));
        var tag = Tag();
        Script.On(tag, static async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });
        var running = await host.EnqueueAsync(new TelemetryJob(tag));
        var waiting = await host.EnqueueAsync(new TelemetryJob(Tag()), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await host.WaitForStateAsync(running.Id, JobState.Running);

        await using (var scope = host.CreateScope()) {
            (await scope.Get<IJobs>().CancelAsync(running.Id, Ct)).Should().Be(JobCancelOutcome.StopRequested);
            (await scope.Get<IJobs>().CancelAsync(waiting.Id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
        }

        await host.WaitForStateAsync(running.Id, JobState.Cancelled);
        await Wait.UntilAsync(() => Sum(meters, "elarion.jobs.ended") == 2);
        Of(meters, "elarion.jobs.ended").Should().OnlyContain(static m => m.HasTag(JobTelemetry.OutcomeTag, "cancelled"));
    }

    [Fact]
    public async Task Spec0068_FR048_AWaitingJobCancelledInATransactionThatRollsBack_IsNotCounted() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var host = await HostAsync(configure: Job());
        var job = await host.EnqueueAsync(new TelemetryJob(Tag()), new JobOptions { Delay = TimeSpan.FromHours(1) });

        await using (var scope = host.CreateScope()) {
            await using var tx = await scope.Get<Elarion.Abstractions.Pipeline.IUnitOfWork>()
                .BeginAsync(Elarion.Abstractions.Pipeline.UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IJobs>().CancelAsync(job.Id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
        }

        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Waiting);
        Of(meters, "elarion.jobs.ended").Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0068_FR048_ARetryThatANewerJobMakesPointless_EndsAsSuperseded_AndIsNoRetry() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var host = await RunningHostAsync(configure: Job(shape: static d => d with {
            WhenWaiting = WhenWaiting.Replace, Key = static c => "tel:" + ((TelemetryJob)c).Tag,
            RetryPolicy = JobStoreRegistration.QuickRetry
        }, isolation: System.Data.IsolationLevel.ReadUncommitted));
        var tag = Tag();
        Script.On(tag, async call => {
            if (call.Attempt > 1 || call.JobId is null) return Result.Success();

            await Script.GateAsync(tag, call.Token);
            return Result.Failure(AppError.Internal("Down.", "test.down"));
        });
        var older = await host.EnqueueAsync(new TelemetryJob(tag));
        await host.WaitForStateAsync(older.Id, JobState.Running);
        var newer = await host.EnqueueAsync(new TelemetryJob(tag), new JobOptions { Delay = TimeSpan.FromHours(1) });

        Script.Release(tag);

        await host.WaitForStateAsync(older.Id, JobState.Superseded);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.ended").Count == 1);
        Of(meters, "elarion.jobs.ended").Single().HasTag(JobTelemetry.OutcomeTag, "superseded").Should().BeTrue();
        Of(meters, "elarion.jobs.retried").Should().BeEmpty();
        (await host.GetAsync(newer.Id)).State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task Spec0068_FR048_TheEndASweepWrites_IsCountedOnce_ThoughTwoNodesSweep() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var shape = Job(shape: static d => d with { OnInterrupted = OnInterrupted.Fail });
        var host = await HostAsync(configure: shape);
        var job = await host.EnqueueAsync(new TelemetryJob(Tag()));
        await ClaimAsAsync(host, job.Id, await DeadWorkerAsync(host));

        await host.StartWorkerAsync();
        await RunningPeerAsync(host, shape);

        await host.WaitForStateAsync(job.Id, JobState.Interrupted);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.ended").Count == 1);
        await Task.Delay(300, Ct);
        Of(meters, "elarion.jobs.ended").Should().ContainSingle().Which.HasTag(JobTelemetry.OutcomeTag, "interrupted")
            .Should().BeTrue();
    }

    [Fact]
    public async Task Spec0068_FR048_AnAttemptThatWasTakenOver_CountsNoEnd() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var host = await RunningHostAsync(configure: Job(isolation: System.Data.IsolationLevel.ReadUncommitted));
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new TelemetryJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        // Another live worker's claim, as a takeover leaves the row: the fence of this attempt no longer matches.
        await MoveToAsync(host, job.Id, await LiveWorkerAsync(host));

        Script.Release(tag);

        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);
        Of(meters, "elarion.jobs.attempt.duration").Should().BeEmpty();
        Of(meters, "elarion.jobs.ended").Should().BeEmpty();
        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Running, "the attempt changed nothing");
    }

    // The test's job, under the test's own name.
    private Action<IServiceCollection> Job(Func<JobDescriptor, JobDescriptor>? shape = null, bool transactional = true,
        System.Data.IsolationLevel? isolation = null) {
        var name = _name;
        return services => TestJobs.Add<TelemetryJob>(services, name, shape, transactional, isolation);
    }

    private List<MeterCollector.Measurement> Of(MeterCollector meters, string? instrument) {
        return meters.Measurements.Where(m => (instrument is null || m.InstrumentName == instrument)
                                              && m.HasTag(JobTelemetry.NameTag, _name)).ToList();
    }

    private long Sum(MeterCollector meters, string instrument) {
        return Of(meters, instrument).Sum(static m => Convert.ToInt64(m.Value, System.Globalization.CultureInfo.InvariantCulture));
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlJobTelemetryTests(PostgreSqlJobStoreFixture fixture)
    : JobTelemetryTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

public sealed class SqliteJobTelemetryTests(SqliteJobStoreFixture fixture)
    : JobTelemetryTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// The tests that need no listener of the meter in the process: they run alone, after the tests that run in parallel,
/// whose collectors would switch the instruments on.
/// </summary>
[CollectionDefinition(nameof(JobTelemetryWithoutListeners), DisableParallelization = true)]
public sealed class JobTelemetryWithoutListeners;

/// <summary>Without a listener (FR-048) nothing of the metrics is made.</summary>
[Collection(nameof(JobTelemetryWithoutListeners))]
public sealed class JobTelemetryListenerTests {
    [Fact]
    public void Spec0068_FR048_WithoutAListener_NothingIsObserved_AndRecordingAllocatesNothing() {
        JobTelemetry.IsObserved.Should().BeFalse("no test of the process listens now");
        var measure = new JobMeasure(Guid.CreateVersion7(), "test.plain", "default", JobTelemetry.Retry, TimeSpan.FromSeconds(1));
        const int operations = 10_000;
        Run(measure, 100);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(measure, operations);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        ((double)allocated / operations).Should().BeLessThan(1);

        static void Run(JobMeasure measure, int times) {
            for (var i = 0; i < times; i++) JobTelemetry.Record(measure);
        }
    }
}
