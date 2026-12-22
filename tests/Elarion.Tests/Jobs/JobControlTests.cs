using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Following and stopping a job (spec 0068, FR-040 to FR-044): its state on every node, a cancel of a waiting and of a
/// running job, a retry of an ended one, both inside a unit of work, and the retention of ended jobs.
/// </summary>
public abstract class JobControlTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR040_AnyNode_AnswersTheJobsStateAttemptsTimesAndLastError(StoreHost kind) {
        var host = await RunningHostAsync(kind);
        var other = Peer(host);
        var tag = Tag();
        Script.On(tag, _ => Task.FromResult(Result.Failure(AppError.BusinessRule("No stock.", "test.stock"))));
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        var job = await host.EnqueueAsync(new KeyedJob(tag, "sku-1"));
        await host.WaitForStateAsync(job.Id, JobState.Failed);

        var info = await other.GetAsync(job.Id);
        info.Id.Should().Be(job.Id);
        info.Name.Should().Be("test.keyed");
        info.Key.Should().Be("item:sku-1");
        info.Queue.Should().Be(JobAttribute.DefaultQueue);
        info.State.Should().Be(JobState.Failed);
        info.Attempts.Should().Be(1);
        info.EnqueuedAt.Should().BeAfter(before);
        info.DueAt.Should().BeOnOrAfter(info.EnqueuedAt);
        info.StartedAt.Should().BeOnOrAfter(info.DueAt);
        info.EndedAt.Should().BeOnOrAfter(info.StartedAt!.Value);
        info.LastError.Should().Be(AppError.BusinessRule("No stock.", "test.stock"));
        await using var scope = other.CreateScope();
        (await scope.Get<IJobs>().GetAsync(Guid.CreateVersion7(), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0068_FR041_AWaitingJobThatIsCancelled_NeverRuns() {
        var host = await HostAsync();
        var tag = Tag();
        var job = await host.EnqueueAsync(new PlainJob(tag));

        await using (var scope = host.CreateScope())
            (await scope.Get<IJobs>().CancelAsync(job.Id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
        await host.StartWorkerAsync();
        var claims = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > claims + 3);

        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Cancelled);
        Script.CallsOf(tag).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0068_FR041_AJobRunningOnAnotherNode_IsAskedToStop_AndEndsAsCancelledWhenItsHandlerStops() {
        var host = await RunningHostAsync();
        var other = Peer(host);
        var tag = Tag();
        Script.On(tag, async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        await using (var scope = other.CreateScope())
            (await scope.Get<IJobs>().CancelAsync(job.Id, Ct)).Should().Be(JobCancelOutcome.StopRequested);

        var cancelled = await host.WaitForStateAsync(job.Id, JobState.Cancelled);
        cancelled.Attempts.Should().Be(1);
        Script.CallsOf(tag).Single().Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0068_FR041_ACancelOfAnEndedOrUnknownJob_SaysSo() {
        var host = await RunningHostAsync();
        var job = await host.EnqueueAsync(new PlainJob(Tag()));
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        await using var scope = host.CreateScope();
        var jobs = scope.Get<IJobs>();

        (await jobs.CancelAsync(job.Id, Ct)).Should().Be(JobCancelOutcome.AlreadyEnded);
        (await jobs.CancelAsync(Guid.CreateVersion7(), Ct)).Should().Be(JobCancelOutcome.NotFound);
    }

    [Theory]
    [InlineData(JobState.Failed)]
    [InlineData(JobState.Interrupted)]
    [InlineData(JobState.Cancelled)]
    public async Task Spec0068_FR042_AnEndedJob_WaitsAgainWithAFreshNumberOfAttempts_AndRunsLikeANewOne(JobState ended) {
        var host = await HostAsync();
        var tag = Tag();
        var job = await host.EnqueueAsync(new PlainJob(tag));
        await host.ExecuteAsync(
            $"""
             UPDATE elarion_jobs SET state = {Elarion.Jobs.JobStates.Of(ended)}, attempt = 3, failures = 3, losses = 1,
                    error = {"{\"kind\":\"Internal\",\"code\":\"x\",\"message\":\"m\"}"}, ended_on_utc = {DateTimeOffset.UtcNow}
             WHERE id = {job.Id}
             """);

        await using (var scope = host.CreateScope())
            (await scope.Get<IJobs>().RetryAsync(job.Id, Ct)).Should().Be(JobRetryOutcome.Waiting);

        var waiting = await host.GetAsync(job.Id);
        waiting.State.Should().Be(JobState.Waiting);
        waiting.LastError.Should().BeNull();
        waiting.EndedAt.Should().BeNull();
        (await FailuresAsync(host, job.Id)).Should().Be(0);
        (await LossesAsync(host, job.Id)).Should().Be(0);
        await host.StartWorkerAsync();
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR042_ARetry_IsRefused_ForASucceededJob_ForAnUnknownOne_AndWhenANewerWaits() {
        var host = await RunningHostAsync();
        var done = await host.EnqueueAsync(new PlainJob(Tag()));
        await host.WaitForStateAsync(done.Id, JobState.Succeeded);
        var key = Tag();
        var tag = Tag();
        Script.On(tag, _ => Task.FromResult(Result.Failure(AppError.BusinessRule("No.", "test.no"))));
        var failed = await host.EnqueueAsync(new KeepJob(tag, key));
        await host.WaitForStateAsync(failed.Id, JobState.Failed);
        await host.EnqueueAsync(new KeepJob(Tag(), key), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await using var scope = host.CreateScope();
        var jobs = scope.Get<IJobs>();

        (await jobs.RetryAsync(done.Id, Ct)).Should().Be(JobRetryOutcome.NotRetryable);
        (await jobs.RetryAsync(Guid.CreateVersion7(), Ct)).Should().Be(JobRetryOutcome.NotFound);
        (await jobs.RetryAsync(failed.Id, Ct)).Should().Be(JobRetryOutcome.NewerWaits);
        (await host.GetAsync(failed.Id)).State.Should().Be(JobState.Failed);
    }

    [Fact]
    public async Task Spec0068_FR042_ARetry_ThatAnEnqueueOfItsKeyOvertakes_IsRefusedAsNewerWaits() {
        // The race the unique index of waiting jobs decides: the enqueue commits after the retry looked for a newer job
        // and before its write, which then violates the index and must answer as the look would have.
        var host = await RunningHostAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, _ => Task.FromResult(Result.Failure(AppError.BusinessRule("No.", "test.no"))));
        var failed = await host.EnqueueAsync(new KeepJob(tag, key));
        await host.WaitForStateAsync(failed.Id, JobState.Failed);
        await using var scope = host.CreateScope();
        var connection = await scope.Session.GetConnectionAsync(Ct);
        var overtaking = new OvertakingEnqueue(connection,
            () => host.EnqueueAsync(new KeepJob(Tag(), key), new JobOptions { Delay = TimeSpan.FromHours(1) }));

        JobRetryOutcome outcome;
        using (SqlCommandListeners.Add(overtaking))
            outcome = await scope.Get<IJobs>().RetryAsync(failed.Id, Ct);

        overtaking.Enqueued.Should().NotBeNull("the enqueue ran between the retry's look and its write");
        outcome.Should().Be(JobRetryOutcome.NewerWaits);
        (await host.GetAsync(failed.Id)).State.Should().Be(JobState.Failed);
        (await host.GetAsync(overtaking.Enqueued!.Id)).State.Should().Be(JobState.Waiting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0068_FR043_CancelAndRetryInAUnitOfWork_TakeEffectWhenItCommits(bool commit) {
        var host = await HostAsync();
        var waiting = await host.EnqueueAsync(new PlainJob(Tag()));
        var failed = await host.EnqueueAsync(new PlainJob(Tag()));
        await host.ExecuteAsync(
            $"UPDATE elarion_jobs SET state = {"failed"}, attempt = 1, failures = 1, ended_on_utc = {DateTimeOffset.UtcNow} WHERE id = {failed.Id}");

        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            var jobs = scope.Get<IJobs>();
            (await jobs.CancelAsync(waiting.Id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
            (await jobs.RetryAsync(failed.Id, Ct)).Should().Be(JobRetryOutcome.Waiting);
            if (commit) await unit.CommitAsync(Ct);
            else await unit.RollbackAsync(Ct);
        }

        (await host.GetAsync(waiting.Id)).State.Should().Be(commit ? JobState.Cancelled : JobState.Waiting);
        (await host.GetAsync(failed.Id)).State.Should().Be(commit ? JobState.Waiting : JobState.Failed);
    }

    [Fact]
    public async Task Spec0068_FR044_EndedJobs_AreDeletedAfterTheirRetention() {
        var host = await HostAsync();
        var now = DateTimeOffset.UtcNow;
        var expected = new Dictionary<Guid, bool>();
        foreach (var (state, age, kept) in new[] {
                     ("succeeded", 8, false), ("succeeded", 6, true), ("cancelled", 8, false), ("superseded", 8, false),
                     ("cancelled", 6, true), ("failed", 91, false), ("failed", 89, true), ("interrupted", 91, false),
                     ("interrupted", 30, true)
                 }) {
            var job = await host.EnqueueAsync(new PlainJob(Tag()));
            await host.ExecuteAsync(
                $"UPDATE elarion_jobs SET state = {state}, ended_on_utc = {now.AddDays(-age)} WHERE id = {job.Id}");
            expected[job.Id] = kept;
        }

        var stillWaiting = await host.EnqueueAsync(new PlainJob(Tag()), new JobOptions { Delay = TimeSpan.FromDays(400) });
        expected[stillWaiting.Id] = true;

        await host.StartWorkerAsync();

        await Wait.UntilAsync(async () => await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs") == expected.Count(e => e.Value));
        foreach (var (id, kept) in expected)
            (await Peer(host).GetAsync(id) is not null).Should().Be(kept, $"job {id} {(kept ? "is kept" : "is deleted")}");
    }

    // FR-051 on one database that several tenants share: called in a tenant, a job of another tenant or of none does not
    // exist; called in no tenant or in the system scope, every job of the store does.
    [Theory]
    [InlineData("globex", "acme")]
    [InlineData(null, "acme")]
    [InlineData("acme", "acme")]
    [InlineData("acme", "")]
    [InlineData("acme", SystemCaller)]
    public async Task Spec0068_FR051_GetAsync_InATenant_AnswersOnlyItsJobs_AndOutsideOneEveryJob(string? owner, string caller) {
        var host = await TenantHostAsync();
        var job = await EnqueueOfAsync(host, owner, new PlainJob(Tag()));

        var info = await CallAsAsync(host, caller, async jobs => await jobs.GetAsync(job.Id, Ct));

        if (Sees(owner, caller)) info.Should().Be(await host.GetAsync(job.Id));
        else info.Should().BeNull();
    }

    // FR-051 for both writes of a cancel: a waiting job of another tenant or of none is not cancelled, and a running one
    // gets no cancel request.
    [Theory]
    [InlineData("globex", "acme", false)]
    [InlineData("globex", "acme", true)]
    [InlineData(null, "acme", false)]
    [InlineData(null, "acme", true)]
    [InlineData("acme", "acme", false)]
    [InlineData("acme", "acme", true)]
    [InlineData("acme", "", false)]
    [InlineData("acme", "", true)]
    [InlineData("acme", SystemCaller, false)]
    [InlineData("acme", SystemCaller, true)]
    public async Task Spec0068_FR051_CancelAsync_InATenant_ChangesNoJobOfAnotherTenantOrOfNone(string? owner, string caller,
        bool running) {
        var host = await TenantHostAsync();
        var job = await EnqueueOfAsync(host, owner, new PlainJob(Tag()));
        if (running) await ClaimAsAsync(host, job.Id, Guid.CreateVersion7());
        var before = await RowOfAsync(host, job.Id);

        var outcome = await CallAsAsync(host, caller, async jobs => await jobs.CancelAsync(job.Id, Ct));

        if (!Sees(owner, caller)) {
            outcome.Should().Be(JobCancelOutcome.NotFound);
            (await RowOfAsync(host, job.Id)).Should().Be(before);
            return;
        }

        outcome.Should().Be(running ? JobCancelOutcome.StopRequested : JobCancelOutcome.Cancelled);
        if (running)
            (await host.ValueAsync<bool>($"SELECT cancel_requested FROM elarion_jobs WHERE id = {job.Id}")).Should().BeTrue();
        else
            (await host.GetAsync(job.Id)).State.Should().Be(JobState.Cancelled);
    }

    [Fact]
    public void Spec0068_FR044_TheRetention_IsSevenDaysForSucceededAndNinetyForFailed_ByDefault() {
        var options = new Elarion.Jobs.JobsOptions();

        options.SucceededRetention.Should().Be(TimeSpan.FromDays(7));
        options.FailedRetention.Should().Be(TimeSpan.FromDays(90));
        options.ShutdownGrace.Should().Be(TimeSpan.FromSeconds(10));
    }

    // Enqueues once, on a connection of its own, just before the retry's write runs on the caller's connection: the
    // statement that sets a job waiting again with its counts cleared.
    private sealed class OvertakingEnqueue(DbConnection connection, Func<Task<EnqueuedJob>> enqueue) : ISqlCommandListener {
        private int _fired;

        public EnqueuedJob? Enqueued { get; private set; }

        public void OnCommand(DbCommand command) {
            if (!ReferenceEquals(command.Connection, connection)
                || !command.CommandText.Contains("failures = 0, losses = 0", StringComparison.Ordinal)
                || Interlocked.Exchange(ref _fired, 1) == 1)
                return;

            // Synchronously, as the listener is called: the retry's write must not start before the enqueue committed.
            Enqueued = Task.Run(enqueue).GetAwaiter().GetResult();
        }
    }
}

/// <summary>Following and stopping on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobControlTests(PostgreSqlJobStoreFixture fixture)
    : JobControlTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Following and stopping on SQLite.</summary>
public sealed class SqliteJobControlTests(SqliteJobStoreFixture fixture)
    : JobControlTests(fixture), IClassFixture<SqliteJobStoreFixture>;
