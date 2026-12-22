using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The lease of a worker (spec 0068, FR-033 to FR-036; ADR-0221): it is on the worker's row, so a job's own transaction
/// at any isolation level finishes while it is renewed; a long transaction does not get a live worker's jobs taken over;
/// a dead worker's jobs are taken over in two steps; a worker that cannot renew lets go of its runs.
/// </summary>
public abstract class JobLeaseTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Theory]
    [InlineData(StoreHost.Sql, "repeatable-read")]
    [InlineData(StoreHost.Sql, "serializable")]
    [InlineData(StoreHost.EntityFrameworkCore, "repeatable-read")]
    [InlineData(StoreHost.EntityFrameworkCore, "serializable")]
    public async Task Spec0068_FR033_AJobInAStrictTransaction_FinishesWhileTheLeaseIsRenewed(StoreHost kind, string level) {
        // The first experiment of ADR-0221: the handler's snapshot is taken before the renewals, and its end updates the
        // job's row. A lease renewed on the job's row would make that update fail under repeatable read or serializable.
        var host = await RunningHostAsync(kind);
        var tag = Tag();
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            // On SQLite the transaction holds the write lock, so no renewal gets through until it ends: it outlasts two
            // leases instead, which the worker must survive as well (FR-036).
            if (IsPostgreSql) await WaitForRenewalsAsync(host, call, 3);
            else await Task.Delay(TestTimings.Short.LeaseDuration * 2, call.Token);
            return Result.Success();
        });

        var job = level == "serializable"
            ? await host.EnqueueAsync(new SerializableJob(tag))
            : await host.EnqueueAsync(new RepeatableReadJob(tag));

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(1, Diagnostics());
        Script.CallsOf(tag).Should().HaveCount(1);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR036_AJobsTransactionLongerThanTheLease_DoesNotGetItTakenOver(StoreHost kind) {
        // The second experiment: on SQLite the job's own transaction holds the write lock, so its worker cannot renew
        // for longer than the lease, and another node polls all the while.
        var host = await RunningHostAsync(kind);
        var tag = Tag();
        var lease = TestTimings.Short.LeaseDuration;
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            await Task.Delay(lease * 3, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new PlainJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        await RunningPeerAsync(host);

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);

        done.Attempts.Should().Be(1, Diagnostics());
        (await LossesAsync(host, job.Id)).Should().Be(0);
        Script.CallsOf(tag).Should().HaveCount(1);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR036_AnotherTransactionThatKeepsTheDatabaseBusy_DoesNotGetARunningJobTakenOver() {
        var host = await RunningHostAsync();
        var peer = await RunningPeerAsync(host);
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        // A transaction of the application that writes and then holds the database for three leases: on SQLite nobody
        // else writes meanwhile, no renewal and no sweep.
        await using (var scope = host.CreateScope()) {
            await using var tx = await scope.Get<ISqlDatabase>().BeginTransactionAsync(Ct);
            await tx.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({Guid.NewGuid().ToString("N")}, {tag + "-busy"})", Ct);
            await Task.Delay(TestTimings.Short.LeaseDuration * 3, Ct);
            await tx.CommitAsync(Ct);
        }

        // Both workers claim again, with their sweeps, for longer than the suspicion takes.
        var claims = peer.Worker.Polls;
        var since = DateTime.UtcNow;
        await Wait.UntilAsync(() => peer.Worker.Polls > claims + 5
                                    && DateTime.UtcNow - since > TestTimings.Short.SuspectWait * 2);
        Script.Release(tag);

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(1, Diagnostics());
        (await LossesAsync(host, job.Id)).Should().Be(0);
        Script.CallsOf(tag).Should().HaveCount(1);
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR033_AJobOfAWorkerThatDied_IsTakenOverByAnotherNode_AndKeepsItsId(StoreHost kind) {
        var host = await RunningHostAsync(kind);
        var tag = Tag();
        Script.On(tag, async call => {
            if (call.Attempt == 1) await Task.Delay(Timeout.Infinite, CancellationToken.None).WaitAsync(call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        host.Crash();
        await RunningPeerAsync(host);

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(2);
        (await LossesAsync(host, job.Id)).Should().Be(1);
        Script.CallsOf(tag).Select(static call => call.JobId).Should().AllBeEquivalentTo(job.Id);
    }

    [Fact]
    public async Task Spec0068_FR033_AJobOfAProcessThatDied_RunsWhenTheSameApplicationStartsAgain() {
        var host = await RunningHostAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            if (call.Attempt == 1) await Task.Delay(Timeout.Infinite, CancellationToken.None).WaitAsync(call.Token);
            await call.WriteRowAsync();
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new PlainJob(tag + "-other"));
        var held = await host.EnqueueAsync(new DeferredJob(tag));
        await host.WaitForStateAsync(held.Id, JobState.Running);

        host.Crash();
        // The restarted application: a new process, a new worker row, the same database.
        var restarted = await RunningPeerAsync(host);

        (await restarted.WaitForStateAsync(held.Id, JobState.Succeeded)).Attempts.Should().Be(2);
        (await restarted.GetAsync(job.Id)).State.Should().Be(JobState.Succeeded);
        (await restarted.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR033_ATakeover_FirstMarksTheWorkerSuspected_AndTakesItsJobsOnlyLater() {
        // A suspicion that lasts long enough for the test to see it, however busy the machine is.
        var host = await HostAsync(configure: static services =>
            services.AddSingleton(TestTimings.Short with { SuspectWait = TimeSpan.FromSeconds(5) }));
        var tag = Tag();
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        var dead = await DeadWorkerAsync(host);
        await ClaimAsAsync(host, job.Id, dead);
        await host.StartWorkerAsync();

        // The first sweep that sees the expired lease only marks the worker; its job still runs under it.
        await Wait.UntilAsync(async () => await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_job_workers WHERE id = {dead} AND suspected_on IS NOT NULL") == 1);
        var stillRunning = await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_jobs WHERE id = {job.Id} AND state = {"running"} AND worker_id = {dead}");
        stillRunning.Should().Be(1);

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(2);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_workers WHERE id = {dead}")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_FR036_ARenewalAfterTheMark_ClearsIt_AndTheJobIsNotTakenOver() {
        // A suspicion that lasts long enough for the test to see it, however busy the machine is.
        var host = await HostAsync(configure: static services =>
            services.AddSingleton(TestTimings.Short with { SuspectWait = TimeSpan.FromSeconds(5) }));
        var tag = Tag();
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        var slow = await DeadWorkerAsync(host);
        await ClaimAsAsync(host, job.Id, slow);
        await host.StartWorkerAsync();
        await Wait.UntilAsync(async () => await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_job_workers WHERE id = {slow} AND suspected_on IS NOT NULL") == 1);

        // The slow worker gets through with its renewal, as after a long transaction ended.
        await host.ExecuteAsync(
            $"""
             UPDATE elarion_job_workers
             SET lease_until = {DateTimeOffset.UtcNow.AddHours(1)}, suspected_on = NULL
             WHERE id = {slow}
             """);
        var claims = host.Worker.Polls;
        var since = DateTime.UtcNow;
        await Wait.UntilAsync(() => host.Worker.Polls > claims + 5 && DateTime.UtcNow - since > TimeSpan.FromSeconds(10));

        var info = await host.GetAsync(job.Id);
        info.State.Should().Be(JobState.Running);
        info.Attempts.Should().Be(1);
        (await host.ValueAsync<long>(
                $"SELECT count(*) FROM elarion_job_workers WHERE id = {slow} AND suspected_on IS NULL"))
            .Should().Be(1);
        Script.CallsOf(tag).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR034_ARunThatWasTakenOver_ChangesNothing_WhenItFinishesLate(StoreHost kind) {
        var host = await RunningHostAsync(kind);
        var tag = Tag();
        Script.On(tag, async call => {
            if (call.Attempt == 1) await Script.GateAsync(tag, CancellationToken.None);
            await call.WriteRowAsync();
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new DeferredJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        host.Crash();
        var peer = await RunningPeerAsync(host);
        var done = await peer.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(2);
        var endedOn = done.EndedAt;

        // The late run finishes: its work and its end roll back, since the job is no longer its attempt's.
        Script.Release(tag);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);

        var after = await peer.GetAsync(job.Id);
        after.State.Should().Be(JobState.Succeeded);
        after.Attempts.Should().Be(2);
        after.EndedAt.Should().Be(endedOn);
        (await peer.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Theory]
    [InlineData("transactional")]
    [InlineData("no-transaction")]
    [InlineData("failure")]
    public async Task Spec0068_FR034_AnAttemptThatIsNoLongerTheJobs_WritesNoEnd(string how) {
        // The fence on its own, without a crash: the test moves the job to another attempt and worker while the run
        // waits, as a takeover does.
        var host = await RunningHostAsync();
        var tag = Tag();
        // The worker that took over: alive, so no sweep moves its job.
        var other = Guid.CreateVersion7();
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_job_workers (id, node, started_on_utc, lease_until, suspected_on)
             VALUES ({other}, {"other"}, {DateTimeOffset.UtcNow}, {DateTimeOffset.UtcNow.AddHours(1)}, NULL)
             """);
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            if (how == "failure") throw new InvalidOperationException("Late.");
            if (how == "transactional") await call.WriteRowAsync();
            return Result.Success();
        });
        EnqueuedJob job = how == "transactional"
            ? await host.EnqueueAsync(new DeferredJob(tag))
            : await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET attempt = attempt + 1, worker_id = {other} WHERE id = {job.Id}");

        Script.Release(tag);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);

        var info = await host.GetAsync(job.Id);
        info.State.Should().Be(JobState.Running);
        info.Attempts.Should().Be(2);
        info.LastError.Should().BeNull();
        (await host.ValueAsync<Guid>($"SELECT worker_id FROM elarion_jobs WHERE id = {job.Id}")).Should().Be(other);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_FR034_ARunThatWasTakenOver_DoesNotMergeItsCommandIntoTheNewerJob() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var key = Tag();
        var other = Guid.CreateVersion7();
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_job_workers (id, node, started_on_utc, lease_until, suspected_on)
             VALUES ({other}, {"other"}, {DateTimeOffset.UtcNow}, {DateTimeOffset.UtcNow.AddHours(1)}, NULL)
             """);
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            throw new InvalidOperationException("Late failure.");
        });
        var job = await host.EnqueueAsync(new MergeJob(tag, key, ["old"]));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        var newer = await host.EnqueueAsync(new MergeJob(Tag(), key, ["new"]), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await host.ExecuteAsync($"UPDATE elarion_jobs SET attempt = attempt + 1, worker_id = {other} WHERE id = {job.Id}");

        Script.Release(tag);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);

        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Running);
        var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {newer.Id}");
        System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.MergeJob)!.Items.Should().Equal("new");
    }

    [Fact]
    public async Task AnIdleWorker_ReadsOnly_AndWritesNothingBetweenTwoRenewals() {
        // Renewals an hour apart: between them an idle worker must neither claim nor renew.
        var host = await HostAsync(configure: static services => services.AddSingleton(TestTimings.Short with {
            RenewInterval = TimeSpan.FromHours(1), LeaseDuration = TimeSpan.FromHours(2)
        }));
        var ended = await host.EnqueueAsync(new PlainJob(Tag()));
        await host.ExecuteAsync($"UPDATE elarion_jobs SET state = {"succeeded"}, ended_on_utc = {DateTimeOffset.UtcNow} WHERE id = {ended.Id}");
        await host.StartWorkerAsync();
        await Wait.UntilAsync(() => host.Worker.WorkerIds.Count == 1 && host.Worker.Polls > 2);
        var worker = host.Worker.WorkerIds[""];
        var lease = await host.ValueAsync<DateTimeOffset>($"SELECT lease_until FROM elarion_job_workers WHERE id = {worker}");
        var claims = host.Worker.Claims;
        var polls = host.Worker.Polls;

        await Wait.UntilAsync(() => host.Worker.Polls > polls + 20);

        host.Worker.Claims.Should().Be(claims);
        (await host.ValueAsync<DateTimeOffset>($"SELECT lease_until FROM elarion_job_workers WHERE id = {worker}"))
            .Should().Be(lease);
        (await host.GetAsync(ended.Id)).State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    public async Task AnIdleWorker_StillSeesACancelRequest_WithoutAClaim() {
        var host = await RunningHostAsync(configure: static services => services.AddSingleton(TestTimings.Short with {
            RenewInterval = TimeSpan.FromHours(1), LeaseDuration = TimeSpan.FromHours(2)
        }));
        var tag = Tag();
        Script.On(tag, async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        var claims = host.Worker.Claims;

        await using (var scope = Peer(host).CreateScope())
            (await scope.Get<IJobs>().CancelAsync(job.Id, Ct)).Should().Be(JobCancelOutcome.StopRequested);

        await host.WaitForStateAsync(job.Id, JobState.Cancelled);
        host.Worker.Claims.Should().Be(claims);
    }

    [Fact]
    public async Task AWorkerThatWasIdle_TakesOverADeadWorkersJob_InTwoSteps() {
        // The read finds the expired lease, then the suspicion, then the job without a worker: each opens a claim.
        var host = await HostAsync(configure: static services =>
            services.AddSingleton(TestTimings.Short with { SuspectWait = TimeSpan.FromSeconds(5) }));
        await host.StartWorkerAsync();
        await Wait.UntilAsync(() => host.Worker.Polls > 5);
        var job = await host.EnqueueAsync(new NoTransactionJob(Tag()), new JobOptions { Delay = TimeSpan.FromHours(1) });
        var dead = await DeadWorkerAsync(host);
        await ClaimAsAsync(host, job.Id, dead);

        await Wait.UntilAsync(async () => await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_job_workers WHERE id = {dead} AND suspected_on IS NOT NULL") == 1);
        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Running);
        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task Spec0068_FR035_AWorkerThatCannotRenew_CancelsItsRunsBeforeAnotherMayTakeThemOver() {
        Assert.SkipUnless(IsPostgreSql,
            "On SQLite a renewal that waits is a busy database, which is no failure (FR-036); PostgreSQL shows the hang.");
        var host = await RunningHostAsync();
        var tag = Tag();
        var cancelled = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            try {
                await Task.Delay(Timeout.Infinite, call.Token);
            }
            catch (OperationCanceledException) {
                cancelled.TrySetResult(DateTimeOffset.UtcNow);
                throw;
            }

            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        var worker = host.Worker.WorkerIds[""];

        // Another transaction locks the worker's row: every renewal and claim of the worker hangs.
        await using var scope = host.CreateScope();
        await using var tx = await scope.Get<ISqlDatabase>().BeginTransactionAsync(Ct);
        await tx.ExecuteAsync($"SELECT id FROM elarion_job_workers WHERE id = {worker} FOR UPDATE", Ct);
        var locked = DateTimeOffset.UtcNow;

        var at = await cancelled.Task.WaitAsync(Wait.Default, Ct);
        // Before the lease plus the suspicion run out, which is the earliest another worker may take the job.
        (at - locked).Should().BeLessThan(TestTimings.Short.LeaseDuration + TestTimings.Short.SuspectWait);
        await tx.CommitAsync(Ct);

        // The run that let go writes the job back as lost; it runs again.
        var again = await host.WaitForAsync(job.Id, info => info.Attempts >= 2);
        again.Attempts.Should().BeGreaterThanOrEqualTo(2);
    }

    // Waits until the handler's worker renewed its lease <paramref name="count"/> times, seen on a connection of its own.
    private static async Task WaitForRenewalsAsync(JobTestHost host, JobCall call, int count) {
        var worker = host.Worker.WorkerIds[""];
        var seen = new HashSet<DateTimeOffset>();
        await Wait.UntilAsync(async () => {
            seen.Add(await host.ValueAsync<DateTimeOffset>(
                $"SELECT lease_until FROM elarion_job_workers WHERE id = {worker}"));
            return seen.Count > count;
        });
        call.Token.ThrowIfCancellationRequested();
    }

    // A renewal's answer is about the worker it renewed: one that comes back after the worker was given up and registered
    // anew does not give up the new registration.
    [Fact]
    public async Task Spec0068_FR035_ALateAnswerAboutAFormerWorker_DoesNotGiveUpTheCurrentOne() {
        var host = await HostAsync();
        Elarion.Jobs.JobStoreWorker store;
        await using (var scope = host.CreateScope()) {
            var provider = await Elarion.Jobs.JobStatements.ProviderOfAsync(scope.Get<ISqlSession>(), Ct);
            store = new Elarion.Jobs.JobStoreWorker("", scope.Get<IServiceScopeFactory>(), provider);
        }

        await store.RegisterAsync(TestTimings.Short, Ct);
        var former = store.WorkerId;
        // A sweep gave the worker up; a renewal that was under way answers late.
        await host.ExecuteAsync($"DELETE FROM elarion_job_workers WHERE id = {former}");
        var late = await store.RenewAsync(TestTimings.Short, Ct);
        store.GivenUp(former).Should().BeTrue();
        await store.RegisterAsync(TestTimings.Short, Ct);
        var current = store.WorkerId;

        late.WorkerId.Should().Be(former);
        late.Renewed.Should().BeFalse();
        store.GivenUp(late.WorkerId).Should().BeFalse();

        store.IsRegistered.Should().BeTrue();
        store.WorkerId.Should().Be(current);
        (await store.RenewAsync(TestTimings.Short, Ct)).Renewed.Should().BeTrue();
    }
}

/// <summary>The lease on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobLeaseTests(PostgreSqlJobStoreFixture fixture)
    : JobLeaseTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The lease on SQLite.</summary>
public sealed class SqliteJobLeaseTests(SqliteJobStoreFixture fixture)
    : JobLeaseTests(fixture), IClassFixture<SqliteJobStoreFixture>;
