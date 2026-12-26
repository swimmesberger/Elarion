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
/// a dead worker's jobs are taken over; a worker that cannot renew lets go of its runs.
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
            else await Task.Delay(Lease * 2, call.Token);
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
        var lease = Lease;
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
            await Task.Delay(Lease * 3, Ct);
            await tx.CommitAsync(Ct);
        }

        // Both workers claim again, for longer than a lease, in which each looks for dead workers.
        var claims = peer.Worker.Polls;
        var since = DateTime.UtcNow;
        await Wait.UntilAsync(() => peer.Worker.Polls > claims + 5
                                    && DateTime.UtcNow - since > Lease);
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
        var other = await LiveWorkerAsync(host);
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
        await MoveToAsync(host, job.Id, other);

        Script.Release(tag);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);

        var info = await host.GetAsync(job.Id);
        info.State.Should().Be(JobState.Running);
        info.Attempts.Should().Be(2);
        info.LastError.Should().BeNull();
        (await host.ValueAsync<Guid>($"SELECT worker_id FROM elarion_queue_messages WHERE id = {job.Id}")).Should().Be(other);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_FR034_ARunThatWasTakenOver_DoesNotMergeItsCommandIntoTheNewerJob() {
        var host = await RunningHostAsync();
        var tag = Tag();
        var key = Tag();
        var other = await LiveWorkerAsync(host);
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            throw new InvalidOperationException("Late failure.");
        });
        var job = await host.EnqueueAsync(new MergeJob(tag, key, ["old"]));
        await host.WaitForStateAsync(job.Id, JobState.Running);
        var newer = await host.EnqueueAsync(new MergeJob(Tag(), key, ["new"]), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await MoveToAsync(host, job.Id, other);

        Script.Release(tag);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);

        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Running);
        var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {newer.Id}");
        System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.MergeJob)!.Items.Should().Equal("new");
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
        await tx.ExecuteAsync($"SELECT id FROM elarion_queue_workers WHERE id = {worker} FOR UPDATE", Ct);
        var locked = DateTimeOffset.UtcNow;

        var at = await cancelled.Task.WaitAsync(Wait.Default, Ct);
        // Before the lease runs out, which is the earliest another worker may take the job.
        (at - locked).Should().BeLessThan(Lease);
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
                $"SELECT lease_until FROM elarion_queue_workers WHERE id = {worker}"));
            return seen.Count > count;
        });
        call.Token.ThrowIfCancellationRequested();
    }
}

/// <summary>The lease on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobLeaseTests(PostgreSqlJobStoreFixture fixture)
    : JobLeaseTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The lease on SQLite.</summary>
public sealed class SqliteJobLeaseTests(SqliteJobStoreFixture fixture)
    : JobLeaseTests(fixture), IClassFixture<SqliteJobStoreFixture>;
