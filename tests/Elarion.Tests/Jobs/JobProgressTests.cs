using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A long job shows its progress and goes on after a crash (spec 0082, FR-022 to FR-027): the progress every node answers
/// and its throttle, the state that survives a failure, a takeover and an operator's retry, how the state and the progress
/// meet the command transaction and the row it holds, the calls outside a job, the limit of a state, and what a new
/// command under a <c>WhenWaiting</c> rule clears.
/// </summary>
public abstract class JobProgressTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    // A long job shows its progress and goes on after a crash (P2)

    [Fact]
    public async Task Spec0082_FR022_FR027_AReportedProgress_IsAnsweredOnAnotherNode_WhileTheJobRuns() {
        var host = await RunningHostAsync();
        var peer = Peer(host);
        var tag = Tag();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            await call.Context.ReportAsync(40, "page 4 of 10", call.Token);
            reported.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await reported.Task.WaitAsync(Wait.Default, Ct);

        var running = await peer.GetAsync(job.Id);
        running.State.Should().Be(JobState.Running);
        running.Progress.Should().NotBeNull();
        running.Progress!.Percent.Should().Be(40);
        running.Progress.Text.Should().Be("page 4 of 10");
        running.Progress.ReportedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        Script.Release(tag);
        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Progress.Should().BeEquivalentTo(running.Progress, "the last report stays after the job ended");
    }

    [Fact]
    public async Task Spec0082_FR022_ManyReports_WriteOnceAnInterval_AndTheLastReportIsWrittenWithTheEnd() {
        var start = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        var host = await RunningHostAsync(configure: services => services.AddSingleton<TimeProvider>(clock));
        var tag = Tag();
        var half = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            for (var row = 1; row <= 100; row++) await call.Context.ReportAsync(row / 2, $"row {row} of 200", call.Token);
            half.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            for (var row = 101; row <= 200; row++) await call.Context.ReportAsync(row / 2, $"row {row} of 200", call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await half.Task.WaitAsync(Wait.Default, Ct);

        var first = await host.GetAsync(job.Id);
        first.Progress!.Text.Should().Be("row 1 of 200", "the first report is written, the 99 after it are held back");
        first.Progress.ReportedAt.Should().Be(start);

        clock.Advance(IJobContext.ProgressInterval);
        var later = await host.WaitForAsync(job.Id, static info => info.Progress?.Text != "row 1 of 200");
        later.Progress!.Text.Should().Be("row 100 of 200", "once the interval passed the latest report is written");
        later.Progress.Percent.Should().Be(50);
        later.Progress.ReportedAt.Should().Be(start, "the time is the report's, not the write's");

        Script.Release(tag);
        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Progress!.Text.Should().Be("row 200 of 200", "the report held back when the handler returned goes with the end");
        done.Progress.Percent.Should().Be(100);
    }

    [Fact]
    public async Task Spec0082_FR022_AReportHeldBack_IsWrittenWithTheEnd_OfAFailedAttemptToo() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var host = await RunningHostAsync(configure: services => services.AddSingleton<TimeProvider>(clock));
        var tag = Tag();
        Script.On(tag, async call => {
            await call.Context.ReportAsync(10, "started", call.Token);
            await call.Context.ReportAsync(70, "failed at row 7", call.Token);
            return Result.Failure(AppError.BusinessRule("Row 7 is wrong.", "test.rule"));
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));

        var failed = await host.WaitForStateAsync(job.Id, JobState.Failed);
        failed.Progress!.Percent.Should().Be(70);
        failed.Progress.Text.Should().Be("failed at row 7");
    }

    [Fact]
    public async Task Spec0082_FR022_AReportOfARunThatLostItsMessage_IsNotWritten() {
        var host = await RunningHostAsync();
        var tag = Tag();
        long written = -1;
        Script.On(tag, async call => {
            (await host.ExecuteAsync(
                $"UPDATE elarion_queue_messages SET attempt = attempt + 1 WHERE state = {"running"}")).Should().Be(1);
            await call.Context.ReportAsync(40, "too late", call.Token);
            written = await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE progress_text IS NOT NULL");
            // The message is this run's again, so the job ends within the test.
            (await host.ExecuteAsync(
                $"UPDATE elarion_queue_messages SET attempt = attempt - 1 WHERE state = {"running"}")).Should().Be(1);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        written.Should().Be(0);
    }

    [Fact]
    public async Task Spec0082_FR023_AStateSaved_SurvivesARetryAfterAFailure() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var loaded = new ConcurrentQueue<JobCursor?>();
        Script.On(tag, async call => {
            loaded.Enqueue(await call.Context.LoadAsync<JobCursor>(call.Token));
            if (call.Attempt > 1) return Result.Success();

            await call.Context.SaveAsync(new JobCursor(4), call.Token);
            throw new InvalidOperationException("The process of page 5 failed.");
        });

        var job = await host.EnqueueAsync(new NoTransactionRetryJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        loaded.Should().Equal(null, new JobCursor(4));
    }

    [Fact]
    public async Task Spec0082_FR023_AStateSavedAfterPage4_IsLoaded_ByTheNodeThatTakesTheJobOverAfterACrash() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var loaded = new ConcurrentQueue<(int Attempt, JobCursor? Cursor)>();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            loaded.Enqueue((call.Attempt, await call.Context.LoadAsync<JobCursor>(call.Token)));
            if (call.Attempt > 1) return Result.Success();

            await call.Context.SaveAsync(new JobCursor(4), call.Token);
            saved.TrySetResult();
            // Page 5: the process dies here.
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await saved.Task.WaitAsync(Wait.Default, Ct);
        host.Crash();
        await RunningPeerAsync(host);

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        loaded.Should().Equal((1, null), (2, new JobCursor(4)));
    }

    [Fact]
    public async Task Spec0082_FR023_AStateSaved_SurvivesAnOperatorsRetry_AndSoDoesTheProgressUntilTheNextReport() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var loaded = new ConcurrentQueue<JobCursor?>();
        var seen = new ConcurrentQueue<JobProgress?>();
        Script.On(tag, async call => {
            loaded.Enqueue(await call.Context.LoadAsync<JobCursor>(call.Token));
            seen.Enqueue((await call.Services.GetRequiredService<IJobs>().GetAsync(call.JobId!.Value, call.Token))!.Progress);
            if (loaded.Count > 1) return Result.Success();

            await call.Context.SaveAsync(new JobCursor(7), call.Token);
            await call.Context.ReportAsync(70, "page 7 of 10", call.Token);
            return Result.Failure(AppError.BusinessRule("Page 8 is refused.", "test.rule"));
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Failed);

        await using (var scope = host.CreateScope())
            (await scope.Get<IJobs>().RetryAsync(job.Id, Ct)).Should().Be(JobRetryOutcome.Waiting);

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        loaded.Should().Equal(null, new JobCursor(7));
        seen.Last()!.Text.Should().Be("page 7 of 10", "a new attempt shows the last report until it reports");
    }

    [Fact]
    public async Task Spec0082_FR024_InTheCommandTransaction_AFailedAttemptRollsBackItsState_AndASuccessfulOneCommitsIt() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var loaded = new ConcurrentQueue<(string When, JobCursor? Cursor)>();
        Script.On(tag, async call => {
            loaded.Enqueue(("start", await call.Context.LoadAsync<JobCursor>(call.Token)));
            await call.Context.SaveAsync(new JobCursor(call.Attempt), call.Token);
            loaded.Enqueue(("saved", await call.Context.LoadAsync<JobCursor>(call.Token)));
            if (call.Attempt == 1) throw new InvalidOperationException("The attempt fails after its save.");

            return Result.Success();
        });

        var job = await host.EnqueueAsync(new QuickRetryJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        loaded.Should().Equal(
            ("start", null), ("saved", new JobCursor(1)),
            ("start", null), ("saved", new JobCursor(2)));
        (await StateAsync(host, job.Id)).Should().Be(new JobCursor(2));
    }

    [Fact]
    public async Task Spec0082_FR024_ANoTransactionJob_CommitsASave_WhenItReturns() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            await call.Context.SaveAsync(new JobCursor(3), call.Token);
            saved.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await saved.Task.WaitAsync(Wait.Default, Ct);

        (await StateAsync(host, job.Id)).Should().Be(new JobCursor(3), "another connection sees it while the job runs");
        Script.Release(tag);
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0082_FR024_AReportAfterASaveInTheCommandTransaction_DoesNotWaitForTheRowTheTransactionHolds() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            await call.Context.SaveAsync(new JobCursor(1), call.Token);
            await call.Context.ReportAsync(10, "after the save", call.Token);
            reported.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new DeferredJob(tag));
        // A report that waited for the row would never come back: the transaction that holds it waits for the report.
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var running = await host.GetAsync(job.Id);
        running.State.Should().Be(JobState.Running);
        running.Progress.Should().BeNull("the report is held back while the attempt's transaction holds the row");
        (await StateAsync(host, job.Id)).Should().BeNull("the save is not committed yet");
        Script.Release(tag);
        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Progress!.Text.Should().Be("after the save", "the report goes with the end, in the statement that ends it");
        (await StateAsync(host, job.Id)).Should().Be(new JobCursor(1));
    }

    [Fact]
    public async Task Spec0082_FR022_AReportInTheCommandTransactionBeforeASave_IsSeenWhileItRuns_OnPostgreSqlOnly() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            await call.Context.ReportAsync(20, "in the transaction", call.Token);
            reported.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new DeferredJob(tag));
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var running = await host.GetAsync(job.Id);
        running.State.Should().Be(JobState.Running);
        if (IsPostgreSql)
            running.Progress!.Text.Should().Be("in the transaction", "the report has a connection of its own");
        else
            running.Progress.Should().BeNull("SQLite's one writer is the open transaction: the report is held back");

        Script.Release(tag);
        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Progress!.Text.Should().Be("in the transaction");
    }

    [Fact]
    public async Task Spec0082_FR025_OutsideAJob_ReportAndSaveDoNothing_AndLoadAnswersNothing() {
        var host = await HostAsync();
        await using var scope = host.CreateScope();
        var context = scope.Get<IJobContext>();

        await context.ReportAsync(50, "half", Ct);
        await context.SaveAsync(new JobCursor(1), Ct);
        await context.SaveAsync(new UnlistedState(1), Ct);

        context.IsJob.Should().BeFalse();
        (await context.LoadAsync<JobCursor>(Ct)).Should().BeNull();
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs")).Should().Be(0);
        var tooMuch = async () => await context.ReportAsync(101, null, Ct);
        await tooMuch.Should().ThrowAsync<ArgumentOutOfRangeException>("a wrong report is found in a direct call too");
    }

    [Fact]
    public async Task Spec0082_FR022_AReport_RefusesAPercentOutsideZeroToAHundred_AndATextOverTheLimit() {
        var host = await HostAsync();
        await using var scope = host.CreateScope();
        var context = scope.Get<IJobContext>();

        var below = async () => await context.ReportAsync(-1, null, Ct);
        var tooLong = async () => await context.ReportAsync(null, new string('x', IJobContext.MaxProgressTextLength + 1), Ct);

        await below.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await tooLong.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.Message.Should().Contain("256");
        await context.ReportAsync(0, new string('x', IJobContext.MaxProgressTextLength), Ct);
        await context.ReportAsync(100, null, Ct);
        await context.ReportAsync(null, null, Ct);
    }

    [Fact]
    public async Task Spec0082_FR026_AStateOverTheLimit_IsRefused_WithItsSizeAndTheLimit_AndNothingIsStored() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var large = new LargeState(new string('x', 70_000));
        string? refusal = null;
        Script.On(tag, async call => {
            await call.Context.SaveAsync(new JobCursor(1), call.Token);
            try {
                await call.Context.SaveAsync(large, call.Token);
            }
            catch (ArgumentException ex) {
                refusal = ex.Message;
            }

            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        var size = JsonSerializer.SerializeToUtf8Bytes(large, Json(host).GetTypeInfo<LargeState>()).Length;
        refusal.Should().NotBeNull()
            .And.Contain(size.ToString("N0", CultureInfo.InvariantCulture)).And.Contain("65,536").And.Contain("test.no-transaction");
        (await StateAsync(host, job.Id)).Should().Be(new JobCursor(1));
    }

    [Fact]
    public async Task Spec0082_FR023_AStateWithoutJsonMetadata_IsRefused_NamingTheJobAndTheType() {
        var host = await RunningHostAsync();
        var tag = Tag();
        string? saving = null;
        string? loading = null;
        Script.On(tag, async call => {
            try {
                await call.Context.SaveAsync(new UnlistedState(1), call.Token);
            }
            catch (InvalidOperationException ex) {
                saving = ex.Message;
            }

            try {
                await call.Context.LoadAsync<UnlistedState>(call.Token);
            }
            catch (InvalidOperationException ex) {
                loading = ex.Message;
            }

            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        saving.Should().NotBeNull().And.Contain("'test.no-transaction'").And.Contain(nameof(UnlistedState))
            .And.Contain("No JSON metadata");
        loading.Should().NotBeNull().And.Contain("'test.no-transaction'").And.Contain(nameof(UnlistedState));
        (await StateAsync(host, job.Id)).Should().BeNull();
    }

    [Theory]
    [InlineData("replace", EnqueueOutcome.Replaced, true)]
    [InlineData("merge", EnqueueOutcome.Merged, true)]
    [InlineData("keep", EnqueueOutcome.Kept, false)]
    [InlineData("renamed-replace", EnqueueOutcome.Replaced, true)]
    [InlineData("renamed-merge", EnqueueOutcome.Merged, true)]
    public async Task Spec0082_FR023_ANewCommandUnderReplaceOrMerge_ClearsTheStateAndTheProgress_AndKeepKeepsThem(
        string rule, EnqueueOutcome outcome, bool clears) {
        var host = await HostAsync();
        var key = Tag();
        var later = new JobOptions { Delay = TimeSpan.FromHours(1) };
        var waiting = rule.StartsWith("renamed-", StringComparison.Ordinal)
            ? await StoreUnderAsync(host, $"test.{rule}-former", "renamed:" + key,
                RenamedCommand(rule["renamed-".Length..], Tag(), key), DateTimeOffset.UtcNow.AddHours(1))
            : (await EnqueueAsync(host, rule, key, later)).Id;
        var reportedAt = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var cursor = JsonSerializer.Serialize(new JobCursor(4), Json(host).GetTypeInfo<JobCursor>());
        // As an attempt that failed and waits for its retry leaves the job.
        await host.ExecuteAsync(
            $"""
             UPDATE elarion_jobs SET saved_state = {cursor}, progress_percent = 40, progress_text = {"page 4 of 10"},
                    progress_on_utc = {reportedAt}
             WHERE id = {waiting}
             """);

        var enqueued = rule.StartsWith("renamed-", StringComparison.Ordinal)
            ? await EnqueueRenamedAsync(host, rule["renamed-".Length..], Tag(), key, later)
            : await EnqueueAsync(host, rule, key, later);

        enqueued.Id.Should().Be(waiting);
        enqueued.Outcome.Should().Be(outcome);
        var job = await host.GetAsync(waiting);
        if (clears) {
            (await StateAsync(host, waiting)).Should().BeNull("the state belongs to the command that was replaced");
            job.Progress.Should().BeNull();
        }
        else {
            (await StateAsync(host, waiting)).Should().Be(new JobCursor(4));
            job.Progress!.Text.Should().Be("page 4 of 10");
        }
    }

    // A [NoTransaction] job that sends a command with a transaction of its own for each step (the pattern of the documentation)

    [Fact]
    public async Task Spec0082_FR024_AStepSentByANoTransactionJob_SavesInItsOwnTransaction_WithItsRows() {
        var host = await RunningHostAsync(configure: AddSteps);
        var tag = Tag();
        var loaded = new ConcurrentQueue<(int Attempt, JobCursor? Cursor, long ThirdRows)>();
        Script.On(tag, async call => {
            var cursor = await call.Context.LoadAsync<JobCursor>(call.Token);
            loaded.Enqueue((call.Attempt, cursor, await host.CountBusinessRowsAsync($"{tag}-3")));
            var sender = call.Services.GetRequiredService<IHandlerSender>();
            for (var page = (cursor?.Page ?? 0) + 1; page <= 3; page++) {
                // The first attempt's third step throws after its row and its save.
                var step = await sender.SendAsync<JobStep, int>(new JobStep(tag, page, call.Attempt == 1 && page == 3),
                    call.Token);
                if (!step.IsSuccess) return Result.Failure(step.Error);
            }

            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionRetryJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        loaded.Should().Equal((1, null, 0), (2, new JobCursor(2), 0));
        StepHandler.Seen(tag).Should().HaveCount(4)
            .And.OnlyContain(static step => step.IsJob && step.InTransaction,
                "the step runs on the job's scope, in a transaction of its own");
        foreach (var page in new[] { 1, 2, 3 })
            (await host.CountBusinessRowsAsync($"{tag}-{page}")).Should().Be(1, $"step {page} committed once");
        (await StateAsync(host, job.Id)).Should().Be(new JobCursor(3));
    }

    [Fact]
    public async Task Spec0082_FR024_BetweenTheStepsOfANoTransactionJob_ItsRowIsFree_AndACancelReturnsAtOnce() {
        var host = await RunningHostAsync(configure: AddSteps);
        var tag = Tag();
        var between = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            var step = await call.Services.GetRequiredService<IHandlerSender>()
                .SendAsync<JobStep, int>(new JobStep(tag, 1, false), call.Token);
            step.IsSuccess.Should().BeTrue();
            between.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await between.Task.WaitAsync(Wait.Default, Ct);

        JobCancelOutcome outcome;
        await using (var scope = host.CreateScope())
            // The step's transaction ended with its save: nothing holds the job's row, so the cancel waits for no lock.
            outcome = await scope.Get<IJobs>().CancelAsync(job.Id, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);

        outcome.Should().Be(JobCancelOutcome.StopRequested);
        await host.WaitForStateAsync(job.Id, JobState.Cancelled);
        (await StateAsync(host, job.Id)).Should().Be(new JobCursor(1));
        (await host.CountBusinessRowsAsync($"{tag}-1")).Should().Be(1);
    }

    private static void AddSteps(IServiceCollection services) {
        services.AddElarionHandlerSender();
        services.AddScoped<IHandler<JobStep, Result<int>>>(static sp => new TransactionDecorator<JobStep, Result<int>>(
            new StepHandler(sp), sp.GetRequiredService<IUnitOfWork>(), sp.GetServices<IUnitOfWorkFailureTranslator>(),
            sp.GetServices<IConcurrencyFailureClassifier>(), loggerFactory: sp.GetService<ILoggerFactory>(),
            declaration: new TransactionDeclaration(null, Retries: 0)));
    }

    /// <summary>One step of a long job: a command with a transaction of its own.</summary>
    public sealed record JobStep(string Tag, int Page, bool Fails);

    // Writes the step's row and saves the cursor past it, in the step's transaction; throws after both when told to.
    private sealed class StepHandler(IServiceProvider services) : IHandler<JobStep, Result<int>> {
        private static readonly ConcurrentDictionary<string, ConcurrentQueue<(bool IsJob, bool InTransaction)>> Steps =
            new(StringComparer.Ordinal);

        public static IReadOnlyCollection<(bool IsJob, bool InTransaction)> Seen(string tag) {
            return Steps.TryGetValue(tag, out var seen) ? [.. seen] : [];
        }

        public async ValueTask<Result<int>> HandleAsync(JobStep request, CancellationToken ct) {
            var context = services.GetRequiredService<IJobContext>();
            var session = services.GetRequiredService<ISqlSession>();
            Steps.GetOrAdd(request.Tag, static _ => new()).Enqueue((context.IsJob, session.CurrentTransaction is not null));
            var row = $"{request.Tag}-{request.Page}";
            await session.ExecuteAsync(
                $"INSERT INTO store_demo_rows (id, tag) VALUES ({Guid.NewGuid().ToString("N")}, {row})", ct);
            await context.SaveAsync(new JobCursor(request.Page), ct);
            if (request.Fails) throw new InvalidOperationException($"Step {request.Page} fails after its save.");

            return Result<int>.Success(request.Page);
        }
    }

    private static Task<EnqueuedJob> EnqueueAsync(JobTestHost host, string rule, string key, JobOptions options) {
        return rule switch {
            "replace" => host.EnqueueAsync(new ReplaceJob(Tag(), key), options),
            "merge" => host.EnqueueAsync(new MergeJob(Tag(), key, [key]), options),
            _ => host.EnqueueAsync(new KeepJob(Tag(), key), options)
        };
    }

    /// <summary>The state the job saved, as another connection sees it.</summary>
    internal static async Task<JobCursor?> StateAsync(JobTestHost host, Guid id) {
        await using var scope = host.CreateScope();
        var json = await scope.Session.QueryValueOrDefaultAsync<string?>(
            $"SELECT saved_state FROM elarion_jobs WHERE id = {id}", Ct);
        return json is null ? null : JsonSerializer.Deserialize(json, Json(host).GetTypeInfo<JobCursor>());
    }

    // The application's JSON, as the store writes a state with it.
    private static IElarionJsonSerialization Json(JobTestHost host) {
        return host.Services.GetRequiredService<IElarionJsonSerialization>();
    }
}

/// <summary>The progress and the state of long jobs on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobProgressTests(PostgreSqlJobStoreFixture fixture)
    : JobProgressTests(fixture), IClassFixture<PostgreSqlJobStoreFixture> {
    [Fact]
    public async Task ACancelOfAJobThatSavedInTheCommandTransaction_ReturnsAtOnce_AndTheJobStops() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            await call.Context.SaveAsync(new JobCursor(1), call.Token);
            saved.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new DeferredJob(tag));
        await saved.Task.WaitAsync(Wait.Default, Ct);

        JobCancelOutcome outcome;
        await using (var scope = host.CreateScope())
            outcome = await scope.Get<IJobs>().CancelAsync(job.Id, Ct).AsTask().WaitAsync(Wait.Default, Ct);

        outcome.Should().Be(JobCancelOutcome.StopRequested);
        await host.WaitForStateAsync(job.Id, JobState.Cancelled);
        (await StateAsync(host, job.Id)).Should().BeNull("the save went with the attempt's transaction");
    }

    [Fact]
    public async Task AReport_IsOneStatement() {
        var trips = new RoundTrips();
        var host = await RunningHostAsync(configure: trips.AddTo);
        var tag = Tag();
        var reported = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            trips.Clear();
            await call.Context.ReportAsync(40, "page 4 of 10", call.Token);
            reported.TrySetResult(trips.Sent);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));

        // What the worker asks for on its own falls into the same time, and names neither the job nor a message by its id.
        var ofReport = (await reported.Task.WaitAsync(Wait.Default, Ct)).Where(static text =>
            text.Contains("elarion_jobs", StringComparison.Ordinal)
            || text.Contains("FROM elarion_queue_messages WHERE id", StringComparison.Ordinal)).ToList();
        ofReport.Should().ContainSingle(string.Join("\n", ofReport)).Which.Should().Contain("progress_percent");
        (await host.WaitForStateAsync(job.Id, JobState.Succeeded)).Progress!.Percent.Should().Be(40);
    }
}

/// <summary>The progress and the state of long jobs on SQLite.</summary>
public sealed class SqliteJobProgressTests(SqliteJobStoreFixture fixture)
    : JobProgressTests(fixture), IClassFixture<SqliteJobStoreFixture>;
