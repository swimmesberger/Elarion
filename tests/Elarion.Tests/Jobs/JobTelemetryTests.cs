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
/// The telemetry of jobs (spec 0068, FR-048): a span per attempt with its outcome, and the metrics by job name of what
/// committed, each once, on the node that wrote it. Each test registers its job under a name of its own, so what it
/// asserts on is its own though the collectors listen process-wide.
/// </summary>
public abstract class JobTelemetryTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private readonly string _name = "tel." + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0068_FR048_ASucceededAttempt_IsAStartAnEndAndASpan_TaggedByNameQueueAndOutcomeOnly(bool transactional) {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        using var spans = new ActivityCollector(JobTelemetry.ActivitySourceName);
        var host = await RunningHostAsync(configure: Job(transactional: transactional));

        var job = await host.EnqueueAsync(new TelemetryJob(Tag()));
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.attempt.duration").Count == 1);

        Sum(meters, "elarion.jobs.started").Should().Be(1);
        Of(meters, "elarion.jobs.ended").Should().ContainSingle().Which.HasTag(JobTelemetry.OutcomeTag, "succeeded")
            .Should().BeTrue();
        Of(meters, "elarion.jobs.start_delay").Should().ContainSingle();
        Of(meters, "elarion.jobs.attempt.duration").Single().HasTag(JobTelemetry.OutcomeTag, "succeeded").Should().BeTrue();
        Of(meters, null).SelectMany(static m => m.Tags.Keys).Distinct().Should()
            .BeSubsetOf([JobTelemetry.NameTag, JobTelemetry.QueueTag, JobTelemetry.OutcomeTag],
                "a metric carries no key, command, tenant or id");
        var span = Spans(spans).Should().ContainSingle().Which;
        span.DisplayName.Should().Be($"job {_name}");
        span.GetTag(JobTelemetry.OutcomeTag).Should().Be("succeeded");
        span.GetTag("elarion.job.id").Should().Be(job.Id);
        span.Status.Should().Be(ActivityStatusCode.Unset);
    }

    [Fact]
    public async Task Spec0068_FR048_FailedAttempts_CountAsRetries_ThenTheJobEndsAsFailed_EachWithAnErrorSpan() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        using var spans = new ActivityCollector(JobTelemetry.ActivitySourceName);
        var host = await RunningHostAsync(configure: Job(shape: static d => d with { RetryPolicy = JobStoreRegistration.QuickRetry }));
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Failure(AppError.Internal("Down.", "test.down"))));

        var job = await host.EnqueueAsync(new TelemetryJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Failed);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.attempt.duration").Count == 3);

        Sum(meters, "elarion.jobs.started").Should().Be(3);
        Sum(meters, "elarion.jobs.retried").Should().Be(2);
        Of(meters, "elarion.jobs.ended").Should().ContainSingle().Which.HasTag(JobTelemetry.OutcomeTag, "failed")
            .Should().BeTrue();
        Of(meters, "elarion.jobs.attempt.duration").Select(static m => m.Tags[JobTelemetry.OutcomeTag])
            .Should().BeEquivalentTo(["retry", "retry", "failed"]);
        var attempts = Spans(spans);
        attempts.Should().HaveCount(3).And.OnlyContain(static span => span.Status == ActivityStatusCode.Error
                                                                      && span.StatusDescription == "Down.");
        attempts.Select(static span => span.GetTag(JobTelemetry.OutcomeTag)).Should().BeEquivalentTo(["retry", "retry", "failed"]);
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
        Sum(meters, "elarion.jobs.started").Should().Be(1, "the waiting job never started");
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
        await ClaimAsAsync(host, job.Id, await DeadWorkerAsync(host, suspected: true));

        await host.StartWorkerAsync();
        await RunningPeerAsync(host, shape);

        await host.WaitForStateAsync(job.Id, JobState.Interrupted);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.ended").Count == 1);
        await Task.Delay(300, Ct);
        Of(meters, "elarion.jobs.ended").Should().ContainSingle().Which.HasTag(JobTelemetry.OutcomeTag, "interrupted")
            .Should().BeTrue();
        Of(meters, "elarion.jobs.started").Should().BeEmpty("no worker of the test started it");
    }

    [Fact]
    public async Task Spec0068_FR048_TheEndAClaimWritesForARunningJobOfItsOwnWithoutARun_IsCounted() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var host = await RunningHostAsync(configure: Job(shape: static d => d with { OnInterrupted = OnInterrupted.Fail }));
        await Wait.UntilAsync(() => host.Worker.WorkerIds.Count == 1);
        var job = await host.EnqueueAsync(new TelemetryJob(Tag()), new JobOptions { Delay = TimeSpan.FromHours(1) });

        await ClaimAsAsync(host, job.Id, host.Worker.WorkerIds[""]);

        await host.WaitForStateAsync(job.Id, JobState.Interrupted);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.ended").Count == 1);
        Of(meters, "elarion.jobs.ended").Single().HasTag(JobTelemetry.OutcomeTag, "interrupted").Should().BeTrue();
    }

    [Fact]
    public async Task Spec0068_FR048_AnAttemptThatWasTakenOver_HasASpanThatSaysSo_AndCountsNoEnd() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        using var spans = new ActivityCollector(JobTelemetry.ActivitySourceName);
        var host = await RunningHostAsync(configure: Job(isolation: System.Data.IsolationLevel.ReadUncommitted));
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new TelemetryJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        // Another live worker's claim, as a takeover leaves the row: the fence of this attempt no longer matches.
        var other = Guid.CreateVersion7();
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_job_workers (id, node, started_on_utc, lease_until, suspected_on)
             VALUES ({other}, {"other"}, {DateTimeOffset.UtcNow}, {DateTimeOffset.UtcNow.AddHours(1)}, {(DateTimeOffset?)null})
             """);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET attempt = attempt + 1, worker_id = {other} WHERE id = {job.Id}");

        Script.Release(tag);

        await Wait.UntilAsync(() => Spans(spans).Count == 1, describe: () => Diagnostics() + " | all logs: "
            + string.Join(" | ", host.Logs.Entries.Select(static e => e.Message)));
        var span = Spans(spans).Single();
        span.GetTag(JobTelemetry.OutcomeTag).Should().Be("taken_over");
        span.Status.Should().Be(ActivityStatusCode.Error);
        await Wait.UntilAsync(() => Of(meters, "elarion.jobs.attempt.duration").Count == 1);
        Of(meters, "elarion.jobs.attempt.duration").Single().HasTag(JobTelemetry.OutcomeTag, "taken_over").Should().BeTrue();
        Of(meters, "elarion.jobs.ended").Should().BeEmpty();
        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Running, "the attempt changed nothing");
    }

    [Fact]
    public async Task Spec0068_FR048_AClaimThatRollsBack_CountsNothing() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var host = await HostAsync(configure: Job());
        var job = await host.EnqueueAsync(new TelemetryJob(Tag()));
        var catalog = host.Services.GetRequiredService<JobCatalog>();
        var queue = catalog.TryGetByName(_name, out var descriptor) ? descriptor.Queue : throw new InvalidOperationException();
        JobStoreWorker store;
        await using (var scope = host.CreateScope()) {
            var provider = await JobStatements.ProviderOfAsync(scope.Get<ISqlSession>(), Ct);
            store = new JobStoreWorker("", host.Services.GetRequiredService<IServiceScopeFactory>(), provider);
        }

        await store.RegisterAsync(TestTimings.Short, Ct);
        // The claim writes its starts in one statement; the one after it is cancelled, so the claim fails with a job taken.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        string database;
        await using (var scope = host.CreateScope()) database = DatabaseOf(await scope.Session.GetConnectionAsync(Ct));
        var failure = new CancelAfterTheStarts(database, stop);
        var claim = async () => await store.ClaimAsync([_name], [], catalog, () => new NodeRoom([new QueueRoom(queue, 1)], 1), static _ => null,
            TimeProvider.System, static () => 0.5, System.Text.Json.JsonSerializerOptions.Default, TestTimings.Short, null,
            stop.Token);

        using (SqlCommandListeners.Add(failure)) await claim.Should().ThrowAsync<OperationCanceledException>();
        failure.Started.Should().BeTrue();
        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Waiting, "the claim rolled back");
        Of(meters, "elarion.jobs.started").Should().BeEmpty();
        Of(meters, "elarion.jobs.start_delay").Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0068_FR048_TheWaitingJobs_AreCountedByCurrentName_WithAFormerName_AndWithoutAnUnknownOne() {
        using var meters = new MeterCollector(JobTelemetry.MeterName);
        var unknown = _name + "-unknown";
        var host = await RunningHostAsync(configure: services => {
            Job(shape: d => d with { Aliases = [_name + "-former"] })(services);
            services.AddSingleton(TestTimings.Short with { WaitingRefresh = TimeSpan.FromMilliseconds(50) });
        });
        var later = new JobOptions { Delay = TimeSpan.FromHours(1) };
        await host.EnqueueAsync(new TelemetryJob(Tag()), later);
        var former = await host.EnqueueAsync(new TelemetryJob(Tag()), later);
        var stranger = await host.EnqueueAsync(new TelemetryJob(Tag()), later);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET name = {_name + "-former"} WHERE id = {former.Id}");
        await host.ExecuteAsync($"UPDATE elarion_jobs SET name = {unknown} WHERE id = {stranger.Id}");
        var reads = host.Worker.WaitingReads;

        await Wait.UntilAsync(() => host.Worker.WaitingReads > reads + 1);
        meters.RecordObservableInstruments();

        var waiting = meters.Measurements.Where(static m => m.InstrumentName == "elarion.jobs.waiting").ToList();
        waiting.Where(m => m.HasTag(JobTelemetry.NameTag, _name)).Select(static m => m.Value).Should().Contain(2L);
        waiting.Should().NotContain(m => m.HasTag(JobTelemetry.NameTag, unknown))
            .And.NotContain(m => m.HasTag(JobTelemetry.NameTag, _name + "-former"));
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

    private List<Activity> Spans(ActivityCollector spans) {
        return spans.Activities.Where(a => Equals(a.GetTag(JobTelemetry.NameTag), _name)).ToList();
    }

    // Cancels the claim at the statement after the one that wrote its starts, on this test's database only.
    private sealed class CancelAfterTheStarts(string database, CancellationTokenSource stop) : ISqlCommandListener {
        public bool Started { get; private set; }

        public void OnCommand(DbCommand command) {
            if (command.Connection is not { } connection || DatabaseOf(connection) != database) return;

            if (Started) stop.Cancel();
            else Started = command.CommandText.Contains("attempt = attempt + 1", StringComparison.Ordinal);
        }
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

/// <summary>
/// Without a listener (FR-048): an idle worker reads nothing more for the waiting count, and the instrumentation of the
/// hot path allocates nothing; with one, the worker starts to count.
/// </summary>
public abstract class JobTelemetryListenerTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Fact]
    public async Task Spec0068_FR048_TheWaitingCount_IsReadOnlyWhileAListenerRecordsIt() {
        JobTelemetry.Waiting.Enabled.Should().BeFalse("no test of the process listens now");
        var host = await RunningHostAsync(configure: static services =>
            services.AddSingleton(TestTimings.Short with { WaitingRefresh = TimeSpan.FromMilliseconds(20) }));
        await Wait.UntilAsync(() => host.Worker.Polls > 20);

        host.Worker.WaitingReads.Should().Be(0);

        using var meters = new MeterCollector(JobTelemetry.MeterName);
        await Wait.UntilAsync(() => host.Worker.WaitingReads > 0);
    }

    [Fact]
    public void Spec0068_FR048_WithoutAListener_TheInstrumentationAllocatesNothing() {
        JobTelemetry.Started.Enabled.Should().BeFalse("no test of the process listens now");
        JobTelemetry.Source.HasListeners().Should().BeFalse();
        var job = new JobRow {
            Id = Guid.CreateVersion7(), Name = "test.plain", Queue = "default", Command = "{}", State = JobStates.Running,
            SingleWaiting = false, DueOnUtc = DateTimeOffset.UtcNow, Attempt = 1, Failures = 0, Losses = 0,
            CancelRequested = false, EnqueuedOnUtc = DateTimeOffset.UtcNow
        };
        const int operations = 10_000;
        Run(job, 100);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(job, operations);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        ((double)allocated / operations).Should().BeLessThan(1);

        static void Run(JobRow job, int times) {
            for (var i = 0; i < times; i++) {
                using var activity = JobTelemetry.StartAttempt(job, job.Name);
                JobTelemetry.RecordStarted(job.Name, job.Queue, TimeSpan.FromSeconds(1));
                JobTelemetry.RecordWritten(job.Name, job.Queue, JobStates.Waiting, failedAttempt: true);
                JobTelemetry.RecordWritten(job.Name, job.Queue, JobStates.Succeeded, failedAttempt: false);
                JobTelemetry.EndAttempt(activity, JobTelemetry.Succeeded, null);
                JobTelemetry.RecordAttempt(job.Name, job.Queue, JobTelemetry.Succeeded, TimeSpan.FromSeconds(1));
            }
        }
    }
}

[Trait("Category", "Integration")]
[Collection(nameof(JobTelemetryWithoutListeners))]
public sealed class PostgreSqlJobTelemetryListenerTests(PostgreSqlJobStoreFixture fixture)
    : JobTelemetryListenerTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

[Collection(nameof(JobTelemetryWithoutListeners))]
public sealed class SqliteJobTelemetryListenerTests(SqliteJobStoreFixture fixture)
    : JobTelemetryListenerTests(fixture), IClassFixture<SqliteJobStoreFixture>;
