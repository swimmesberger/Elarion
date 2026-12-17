using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Resilience;
using Elarion.Jobs;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Failing (spec 0068, FR-028 to FR-032): what is retried and what fails, the policy without and with a name, a retry
/// the handler asks for, a job that waits for its retry without holding anything, and a retry that a newer job makes
/// pointless.
/// </summary>
public abstract class JobRetryTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Theory]
    [InlineData("exception")]
    [InlineData("internal")]
    [InlineData("concurrency.conflict")]
    [InlineData("concurrency.contended")]
    [InlineData("concurrency.locked")]
    public async Task Spec0068_FR028_AnExceptionAnInternalErrorAndAConcurrencyConflict_AreRetried(string failure) {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            if (call.Attempt < 3) {
                if (failure == "exception") throw new InvalidOperationException("Boom.");
                return Result.Failure(failure == "internal"
                    ? AppError.Internal("Down.", "test.down")
                    : AppError.Conflict("Raced.", failure));
            }

            await call.WriteRowAsync();
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new QuickRetryJob(tag));

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(3);
        (await FailuresAsync(host, job.Id)).Should().Be(2);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Theory]
    [InlineData("business")]
    [InlineData("validation")]
    [InlineData("conflict")]
    [InlineData("not-found")]
    public async Task Spec0068_FR028_EveryOtherFailedResult_EndsTheJobAsFailed_AfterOneAttempt(string failure) {
        var host = await RunningHostAsync();
        var tag = Tag();
        var error = failure switch {
            "business" => AppError.BusinessRule("Not allowed.", "test.rule"),
            "validation" => AppError.Validation("Bad input.", "test.invalid"),
            "conflict" => AppError.Conflict("Taken.", "test.taken"),
            _ => AppError.NotFound("Gone.", "test.gone")
        };
        Script.On(tag, _ => Task.FromResult(Result.Failure(error)));

        var job = await host.EnqueueAsync(new QuickRetryJob(tag));

        var failed = await host.WaitForStateAsync(job.Id, JobState.Failed);
        failed.Attempts.Should().Be(1);
        failed.LastError!.Code.Should().Be(error.Code);
        failed.LastError.Kind.Should().Be(error.Kind);
        failed.LastError.Message.Should().Be(error.Message);
    }

    [Fact]
    public async Task Spec0068_FR029_ANamedPolicy_GivesItsAttempts_ThenTheJobFailsWithTheLastError() {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, call => throw new InvalidOperationException($"Attempt {call.Attempt} failed."));

        var job = await host.EnqueueAsync(new QuickRetryJob(tag));

        var failed = await host.WaitForStateAsync(job.Id, JobState.Failed);
        failed.Attempts.Should().Be(3);
        failed.LastError!.Message.Should().Contain("Attempt 3 failed.");
        failed.LastError.Kind.Should().Be(ErrorKind.Internal);
        failed.EndedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0068_FR029_ANamedPolicysTimeout_CancelsTheAttempt() {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new TimeoutJob(tag));

        var failed = await host.WaitForStateAsync(job.Id, JobState.Failed);
        failed.LastError!.Code.Should().Be("job.timeout");
        failed.Attempts.Should().Be(1);
    }

    [Fact]
    public void Spec0068_FR029_WithoutAPolicy_TenAttempts_FromTenSeconds_DoublingUpToAnHour_Randomized() {
        var policy = JobRetryPolicy.Default;

        policy.Attempts.Should().Be(10);
        policy.DelayAfter(1, static () => 0.5).Should().Be(TimeSpan.FromSeconds(10));
        policy.DelayAfter(2, static () => 0.5).Should().Be(TimeSpan.FromSeconds(20));
        policy.DelayAfter(3, static () => 0.5).Should().Be(TimeSpan.FromSeconds(40));
        policy.DelayAfter(9, static () => 0.5).Should().Be(TimeSpan.FromSeconds(2560));
        policy.DelayAfter(10, static () => 0.5).Should().Be(TimeSpan.FromHours(1));
        policy.DelayAfter(1, static () => 0).Should().BeLessThan(TimeSpan.FromSeconds(10));
        policy.DelayAfter(1, static () => 0.999).Should().BeGreaterThan(TimeSpan.FromSeconds(10));
        policy.DelayAfter(30, static () => 0.999).Should().BeLessThanOrEqualTo(TimeSpan.FromHours(1));
    }

    [Fact]
    public void Spec0068_FR029_ANamedPolicy_MapsItsRetriesToAttempts_AndKeepsItsTimeout() {
        var policy = JobRetryPolicy.Of(new ResiliencePolicyMetadata {
            Name = "p",
            Retry = new ResilienceRetryOptions {
                MaxRetryAttempts = 4, Delay = TimeSpan.FromSeconds(2), Backoff = ResilienceBackoffType.Linear
            },
            Timeout = TimeSpan.FromSeconds(5)
        });
        var withoutRetry = JobRetryPolicy.Of(new ResiliencePolicyMetadata { Name = "t", Timeout = TimeSpan.FromSeconds(1) });

        policy.Attempts.Should().Be(5);
        policy.DelayAfter(3, static () => 0.5).Should().Be(TimeSpan.FromSeconds(6));
        policy.Timeout.Should().Be(TimeSpan.FromSeconds(5));
        withoutRetry.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR029_AJobWhosePolicyNoModuleDeclares_RefusesTheWorkersStart() {
        var host = await HostAsync(configure: services =>
            TestJobs.Add<UnknownJob>(services, "test.unknown-policy", d => d with { RetryPolicy = "nobody-declares-this" }));

        var act = async () => await host.Worker.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("nobody-declares-this").And.Contain("test.unknown-policy");
    }

    [Fact]
    public async Task Spec0068_FR030_RetryAfter_UsesUpAnAttempt_AndSetsTheNextDueTime() {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, _ => Task.FromResult(Result.Failure(JobError.RetryAfter(TimeSpan.FromMinutes(5)))));
        var before = DateTimeOffset.UtcNow;

        var job = await host.EnqueueAsync(new PlainJob(tag));

        var waiting = await host.WaitForAsync(job.Id, static info => info.State == JobState.Waiting && info.Attempts == 1);
        waiting.DueAt.Should().BeOnOrAfter(before.AddMinutes(5)).And.BeBefore(DateTimeOffset.UtcNow.AddMinutes(5).AddSeconds(5));
        (await FailuresAsync(host, job.Id)).Should().Be(1);
        waiting.LastError!.Code.Should().Be("job.retry_after");
    }

    [Fact]
    public async Task Spec0068_FR031_AJobThatWaitsForItsRetry_HoldsNeitherItsKeyNorItsQueuesPlace() {
        var host = await RunningHostAsync(configure: services =>
            services.Configure<JobsOptions>(o => o.Queues["reports"] = new JobQueueOptions { PerNode = 1 }));
        var retrying = Tag();
        Script.On(retrying, _ => Task.FromResult(Result.Failure(JobError.RetryAfter(TimeSpan.FromHours(1)))));
        var keyed = await host.EnqueueAsync(new KeyedJob(retrying, "k"));
        var report = await host.EnqueueAsync(new ReportJob(retrying));
        await host.WaitForAsync(keyed.Id, static info => info.State == JobState.Waiting && info.Attempts == 1);
        await host.WaitForAsync(report.Id, static info => info.State == JobState.Waiting && info.Attempts == 1);

        var sameKey = await host.EnqueueAsync(new KeyedJob(Tag(), "k"));
        var sameQueue = await host.EnqueueAsync(new ReportJob(Tag()));

        await host.WaitForStateAsync(sameKey.Id, JobState.Succeeded);
        await host.WaitForStateAsync(sameQueue.Id, JobState.Succeeded);
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0068_FR032_AJobThatWouldWaitForARetry_WhileANewerWaits_EndsAsSuperseded(string rule) {
        var host = await RunningHostAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            throw new InvalidOperationException("Retry me.");
        });
        EnqueuedJob running = rule switch {
            "keep" => await host.EnqueueAsync(new KeepJob(tag, key)),
            "replace" => await host.EnqueueAsync(new ReplaceJob(tag, key)),
            _ => await host.EnqueueAsync(new MergeJob(tag, key, ["old"]))
        };
        await host.WaitForStateAsync(running.Id, JobState.Running);
        // The newer job waits far in the future, so it does not run before the test looks at it.
        var later = new JobOptions { Delay = TimeSpan.FromHours(1) };
        var newer = rule switch {
            "keep" => await host.EnqueueAsync(new KeepJob(Tag(), key), later),
            "replace" => await host.EnqueueAsync(new ReplaceJob(Tag(), key), later),
            _ => await host.EnqueueAsync(new MergeJob(Tag(), key, ["new"]), later)
        };

        Script.Release(tag);

        var superseded = await host.WaitForStateAsync(running.Id, JobState.Superseded);
        superseded.EndedAt.Should().NotBeNull();
        (await host.GetAsync(newer.Id)).State.Should().Be(JobState.Waiting);
        if (rule == "merge") {
            var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {newer.Id}");
            var merged = System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.MergeJob)!;
            merged.Items.Should().Equal("old", "new");
        }
    }

    [Fact]
    public async Task Spec0068_FR032_AJobThatWouldWaitAgainAfterAnInterruption_WhileANewerWaits_EndsAsSuperseded() {
        var host = await HostAsync();
        var key = Tag();
        var lost = await host.EnqueueAsync(new MergeJob(Tag(), key, ["old"]));
        await ClaimAsAsync(host, lost.Id, await DeadWorkerAsync(host, suspected: true));
        var newer = await host.EnqueueAsync(new MergeJob(Tag(), key, ["new"]), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await host.StartWorkerAsync();

        await host.WaitForStateAsync(lost.Id, JobState.Superseded);
        var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {newer.Id}");
        System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.MergeJob)!.Items
            .Should().Equal("old", "new");
    }

    // FR-032 and FR-033: the worker's own end, when a merge throws, ends the job as failed instead of trying the same
    // write again for as long as it holds the lease.
    [Fact]
    public async Task Spec0068_FR032_AMergeThatThrows_WhenARetryIsOvertaken_EndsTheJobAsFailed_AndLeavesTheNewerOneAsItWas() {
        var host = await RunningHostAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            throw new InvalidOperationException("Retry me.");
        });
        var running = await host.EnqueueAsync(new MergeJob(tag, key, [MergeJob.Refused]));
        await host.WaitForStateAsync(running.Id, JobState.Running);
        var newer = await host.EnqueueAsync(new MergeJob(Tag(), key, ["new"]), new JobOptions { Delay = TimeSpan.FromHours(1) });
        var before = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {newer.Id}");

        Script.Release(tag);

        var failed = await host.WaitForStateAsync(running.Id, JobState.Failed);
        failed.LastError!.Code.Should().Be("job.merge_failed");
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);
        (await host.GetAsync(newer.Id)).State.Should().Be(JobState.Waiting);
        (await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {newer.Id}")).Should().Be(before);
    }

    // FR-014 and FR-032 per tenant: a newer job of another tenant does not overtake a job that waits for its retry.
    [Fact]
    public async Task Spec0068_FR032_AJobOfOneTenant_IsNotSupersededByANewerOneOfAnother_AndWaitsForItsRetry() {
        var host = await TenantHostAsync();
        await host.StartWorkerAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            throw new InvalidOperationException("Retry me.");
        });
        var acme = await EnqueueInAsync(host, "acme", new ReplaceJob(tag, key));
        await host.WaitForStateAsync(acme.Id, JobState.Running);
        var globexTag = Tag();
        var globex = await EnqueueInAsync(host, "globex", new ReplaceJob(globexTag, key),
            new JobOptions { Delay = TimeSpan.FromHours(1) });

        Script.Release(tag);

        var after = await host.WaitForAsync(acme.Id, static job => job.State != JobState.Running);
        after.State.Should().Be(JobState.Waiting);
        (await host.GetAsync(globex.Id)).State.Should().Be(JobState.Waiting);
        (await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {globex.Id}")).Should().Contain(globexTag);
    }

    [Fact]
    public async Task Spec0068_FR042_ARetry_IsNotRefused_BecauseANewerJobOfAnotherTenantWaits() {
        var host = await TenantHostAsync();
        await host.StartWorkerAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, _ => Task.FromResult(Result.Failure(AppError.BusinessRule("No.", "test.no"))));
        var acme = await EnqueueInAsync(host, "acme", new KeepJob(tag, key));
        await host.WaitForStateAsync(acme.Id, JobState.Failed);
        await EnqueueInAsync(host, "globex", new KeepJob(Tag(), key), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await EnqueueInAsync(host, "acme", new KeepJob(Tag(), key + "-other"), new JobOptions { Delay = TimeSpan.FromHours(1) });

        (await RetryInAsync(host, "acme", acme.Id)).Should().Be(JobRetryOutcome.Waiting);
    }

    // FR-051 on one database that several tenants share: called in a tenant, a failed job of another tenant or of none
    // does not exist and does not wait again; called in no tenant or in the system scope, every job of the store does.
    [Theory]
    [InlineData("globex", "acme")]
    [InlineData(null, "acme")]
    [InlineData("acme", "acme")]
    [InlineData("acme", "")]
    [InlineData("acme", SystemCaller)]
    public async Task Spec0068_FR051_RetryAsync_InATenant_ChangesNoJobOfAnotherTenantOrOfNone(string? owner, string caller) {
        var host = await TenantHostAsync();
        var job = await EnqueueOfAsync(host, owner, new PlainJob(Tag()));
        await host.ExecuteAsync(
            $"""
             UPDATE elarion_jobs SET state = {"failed"}, attempt = 1, failures = 1, ended_on_utc = {DateTimeOffset.UtcNow}
             WHERE id = {job.Id}
             """);
        var before = await RowOfAsync(host, job.Id);

        var outcome = await CallAsAsync(host, caller, async jobs => await jobs.RetryAsync(job.Id, Ct));

        if (Sees(owner, caller)) {
            outcome.Should().Be(JobRetryOutcome.Waiting);
            (await host.GetAsync(job.Id)).State.Should().Be(JobState.Waiting);
        }
        else {
            outcome.Should().Be(JobRetryOutcome.NotFound);
            (await RowOfAsync(host, job.Id)).Should().Be(before);
        }
    }

    // FR-032 across a rename, both ways: a job stored under one of its names is overtaken by a newer one waiting under
    // the other, and its command is merged into that one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0068_FR032_AJobThatWouldWaitAgain_WhileANewerWaitsUnderItsFormerOrNewName_EndsAsSuperseded(
        bool lostUnderFormerName) {
        var host = await HostAsync();
        var key = Tag();
        var (lostName, newerName) = lostUnderFormerName
            ? ("test.renamed-merge-former", "test.renamed-merge")
            : ("test.renamed-merge", "test.renamed-merge-former");
        var lost = await StoreUnderAsync(host, lostName, "renamed:" + key, RenamedCommand("merge", "old", key),
            DateTimeOffset.UtcNow);
        await ClaimAsAsync(host, lost, await DeadWorkerAsync(host, suspected: true));
        var newer = await StoreUnderAsync(host, newerName, "renamed:" + key, RenamedCommand("merge", "new", key),
            DateTimeOffset.UtcNow.AddHours(1));
        await host.StartWorkerAsync();

        await host.WaitForStateAsync(lost, JobState.Superseded, TimeSpan.FromSeconds(15));
        (await host.GetAsync(newer)).State.Should().Be(JobState.Waiting);
        var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {newer}");
        System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.RenamedMergeJob)!.Items
            .Should().Equal("old", "new");
    }

    // FR-042 across a rename, both ways.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0068_FR042_ARetry_IsRefused_WhenANewerWaitsUnderTheJobsFormerOrNewName(bool failedUnderFormerName) {
        var host = await HostAsync();
        var key = Tag();
        var (failedName, waitingName) = failedUnderFormerName
            ? ("test.renamed-keep-former", "test.renamed-keep")
            : ("test.renamed-keep", "test.renamed-keep-former");
        var failed = await StoreUnderAsync(host, failedName, "renamed:" + key, RenamedCommand("keep", Tag(), key),
            DateTimeOffset.UtcNow, state: "failed");
        await StoreUnderAsync(host, waitingName, "renamed:" + key, RenamedCommand("keep", Tag(), key),
            DateTimeOffset.UtcNow.AddHours(1));
        await using var scope = host.CreateScope();

        (await scope.Get<IJobs>().RetryAsync(failed, Ct)).Should().Be(JobRetryOutcome.NewerWaits);
        (await host.GetAsync(failed)).State.Should().Be(JobState.Failed);
    }

    // A job of a WhenWaiting rule that waits again takes its current name, so nodes that know the new name meet on the
    // unique index of waiting jobs, whichever name the job was stored under.
    [Fact]
    public async Task Spec0068_FR014_AJobStoredUnderItsFormerName_ThatWaitsAgain_WaitsUnderItsCurrentName() {
        var host = await HostAsync();
        var key = Tag();
        var lost = await StoreUnderAsync(host, "test.renamed-keep-former", "renamed:" + key,
            RenamedCommand("keep", Tag(), key), DateTimeOffset.UtcNow.AddHours(1));
        await ClaimAsAsync(host, lost, await DeadWorkerAsync(host, suspected: true));

        await ClaimOnceAsync(host);

        (await LossesAsync(host, lost)).Should().Be(1);
        (await host.ValueAsync<string>($"SELECT name FROM elarion_jobs WHERE id = {lost}")).Should().Be("test.renamed-keep");
    }

    // The race that takes the current name: a job stored under its former name would wait again while an enqueue of its
    // new name is open. They meet on the unique index, and the job ends as superseded by the enqueued one.
    [Fact]
    public async Task Spec0068_FR014_AJobUnderItsFormerName_ThatWouldWaitAgain_WhileAnEnqueueOfItsNewNameIsOpen_IsSuperseded() {
        Assert.SkipUnless(IsPostgreSql,
            "On SQLite the open enqueue holds the write lock, so no claim runs beside it and the claim sees it committed.");
        var host = await HostAsync();
        var key = Tag();
        var dead = await DeadWorkerAsync(host, suspected: true);
        var lost = await StoreUnderAsync(host, "test.renamed-keep-former", "renamed:" + key,
            RenamedCommand("keep", Tag(), key), DateTimeOffset.UtcNow);
        await ClaimAsAsync(host, lost, dead);
        await using var scope = host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(new Elarion.Abstractions.Pipeline.UnitOfWorkOptions(), Ct);
        var enqueued = await scope.Get<IJobs>().EnqueueAsync(new RenamedKeepJob(Tag(), key),
            new JobOptions { Delay = TimeSpan.FromHours(1) }, Ct);
        enqueued.Outcome.Should().Be(EnqueueOutcome.Created);

        await ClaimOnceAsync(host);

        (await LossesAsync(host, lost)).Should().Be(0);
        (await host.ValueAsync<Guid>($"SELECT worker_id FROM elarion_jobs WHERE id = {lost}")).Should().Be(dead);

        await unit.CommitAsync(Ct);
        await ClaimOnceAsync(host);

        (await host.GetAsync(lost)).State.Should().Be(JobState.Superseded);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"waiting"}")).Should().Be(1);
    }
}

/// <summary>Failing on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobRetryTests(PostgreSqlJobStoreFixture fixture)
    : JobRetryTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Failing on SQLite.</summary>
public sealed class SqliteJobRetryTests(SqliteJobStoreFixture fixture)
    : JobRetryTests(fixture), IClassFixture<SqliteJobStoreFixture>;
