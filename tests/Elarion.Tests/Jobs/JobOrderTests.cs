using System.Collections.Concurrent;
using System.Data;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The jobs of a key in order (spec 0104, FR-020 to FR-028): each runs only after the one before it ended, a failure holds
/// the key up until someone decides, and the end of a job and the start of the next are one commit.
/// </summary>
public abstract class JobOrderTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Fact]
    public async Task Spec0104_FR020_OnTwoNodes_TheJobsOfAKeyRunOneByOne_InTheOrderOfTheirEnqueues() {
        var one = await RunningHostAsync(configure: TestJobs.AddOrdered);
        await RunningPeerAsync(one, TestJobs.AddOrdered);
        var ran = new ConcurrentDictionary<string, ConcurrentQueue<int>>();
        var running = new ConcurrentDictionary<string, int>();
        var overlaps = 0;
        var ids = new List<Guid>();
        string[] keys = [Tag(), Tag(), Tag()];
        for (var number = 0; number < 12; number++)
            foreach (var key in keys) {
                var (tag, place) = ($"{key}/{number}", number);
                Script.On(tag, async call => {
                    if (running.AddOrUpdate(key, 1, static (_, n) => n + 1) != 1) Interlocked.Increment(ref overlaps);
                    await Task.Delay(2, call.Token);
                    running.AddOrUpdate(key, 0, static (_, n) => n - 1);
                    // Every third job fails once: its retry keeps the place, so nothing of the key overtakes it (FR-021).
                    if (place % 3 == 0 && call.Context.Attempt == 1) return AppError.Internal("Not yet.");

                    ran.GetOrAdd(key, static _ => new ConcurrentQueue<int>()).Enqueue(place);
                    return Result.Success();
                });
                ids.Add((await one.EnqueueAsync(new OrderedJob(tag, key))).Id);
            }

        foreach (var id in ids) await one.WaitForStateAsync(id, JobState.Succeeded);

        overlaps.Should().Be(0);
        foreach (var key in keys) ran[key].Should().Equal(Enumerable.Range(0, 12));
    }

    [Fact]
    public async Task Spec0104_FR020_AnEnqueueWaitsForTheOneBeforeItToCommit_SoTheCommitsAreTheOrder() {
        var node = await HostAsync(configure: TestJobs.AddOrdered);
        var key = Tag();
        Guid first;
        Task<EnqueuedJob> second;
        await using (var scope = node.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            first = (await scope.Get<IJobs>().EnqueueAsync(new OrderedJob(Tag(), key), Ct)).Id;
            second = Task.Run(() => node.EnqueueAsync(new OrderedJob(Tag(), key)), Ct);
            await Task.Delay(200, Ct);
            second.IsCompleted.Should().BeFalse();
            await unit.CommitAsync(Ct);
        }

        var behind = await node.GetAsync((await second).Id);

        behind.Blocked.Should().BeTrue();
        (await node.GetAsync(first)).Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0104_FR020_AnEnqueueThatRollsBack_LeavesNoGap() {
        var node = await RunningHostAsync(configure: TestJobs.AddOrdered);
        var key = Tag();
        await using (var scope = node.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.Get<IJobs>().EnqueueAsync(new OrderedJob(Tag(), key), Ct);
            await unit.RollbackAsync(Ct);
        }

        var job = await node.EnqueueAsync(new OrderedJob(Tag(), key));

        await node.WaitForStateAsync(job.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0104_FR021_AFinalFailure_BlocksItsKeyOnly_AndARetryRunsItInItsPlace() {
        var node = await RunningHostAsync(configure: TestJobs.AddOrdered);
        var (key, tag) = (Tag(), Tag());
        var broken = true;
        var order = new ConcurrentQueue<string>();
        Script.On(tag, _ => {
            if (Volatile.Read(ref broken)) return Task.FromResult<Result>(AppError.Validation("Wrong."));

            order.Enqueue("first");
            return Task.FromResult(Result.Success());
        });
        var next = Tag();
        Script.On(next, _ => {
            order.Enqueue("second");
            return Task.FromResult(Result.Success());
        });
        var failed = await node.EnqueueAsync(new OrderedJob(tag, key));
        var due = DateTimeOffset.UtcNow;
        var blocked = await node.EnqueueAsync(new OrderedJob(next, key), new JobOptions { DueAt = due });
        await node.WaitForStateAsync(failed.Id, JobState.Failed);
        // A job of another key that was enqueued later runs, so the worker looked past the blocked one.
        var other = await node.EnqueueAsync(new OrderedJob(Tag(), Tag()));
        await node.WaitForStateAsync(other.Id, JobState.Succeeded);

        // FR-025: blocked, and due when it was, not at the time the store keeps claims away with.
        var waiting = await node.GetAsync(blocked.Id);
        waiting.State.Should().Be(JobState.Waiting);
        waiting.Blocked.Should().BeTrue();
        waiting.HoldsKey.Should().BeFalse();
        (await node.GetAsync(failed.Id)).HoldsKey.Should().BeTrue();
        waiting.DueAt.Should().BeCloseTo(due, TimeSpan.FromMilliseconds(1));

        Volatile.Write(ref broken, false);
        await using (var scope = node.CreateScope())
            (await scope.Get<IJobs>().RetryAsync(failed.Id, Ct)).Should().Be(JobRetryOutcome.Waiting);

        var done = await node.WaitForStateAsync(blocked.Id, JobState.Succeeded);
        done.Blocked.Should().BeFalse();
        order.Should().Equal("first", "second");
    }

    [Fact]
    public async Task Spec0104_FR022_CancellingAFailedJobThatHoldsItsPlace_SkipsIt_AndOnlyThatOne() {
        var node = await RunningHostAsync(configure: TestJobs.AddOrdered);
        var (key, tag) = (Tag(), Tag());
        Script.On(tag, static _ => Task.FromResult<Result>(AppError.Validation("Wrong.")));
        var failed = await node.EnqueueAsync(new OrderedJob(tag, key));
        var next = await node.EnqueueAsync(new OrderedJob(Tag(), key));
        var unordered = await node.EnqueueAsync(new PlainJob(tag));
        await node.WaitForStateAsync(failed.Id, JobState.Failed);
        await node.WaitForStateAsync(unordered.Id, JobState.Failed);

        await using (var scope = node.CreateScope()) {
            // The change by a filter takes the same jobs: the failed one that blocks, not the one that blocks nobody.
            var (ids, _) = await scope.Get<JobBrowser>().MatchingAsync(new JobFilter { State = JobState.Failed },
                JobBrowser.Cancellable, null, 10, Ct, JobBrowser.CancellableOnly);
            ids.Should().Equal(failed.Id);
            (await scope.Get<IJobs>().CancelAsync(unordered.Id, Ct)).Should().Be(JobCancelOutcome.AlreadyEnded);
            (await scope.Get<IJobs>().CancelAsync(failed.Id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
        }

        await node.WaitForStateAsync(next.Id, JobState.Succeeded);
        (await node.GetAsync(failed.Id)).State.Should().Be(JobState.Cancelled);
    }

    [Fact]
    public async Task Spec0104_FR021_AKeyThatContinues_GoesOnAfterAFinalFailure() {
        var node = await RunningHostAsync(configure: TestJobs.AddOrdered);
        var (key, tag) = (Tag(), Tag());
        Script.On(tag, static _ => Task.FromResult<Result>(AppError.Validation("Wrong.")));
        var failed = await node.EnqueueAsync(new OrderedPastFailuresJob(tag, key));
        var next = await node.EnqueueAsync(new OrderedPastFailuresJob(Tag(), key));

        await node.WaitForStateAsync(next.Id, JobState.Succeeded);

        var first = await node.GetAsync(failed.Id);
        first.State.Should().Be(JobState.Failed);
        first.HoldsKey.Should().BeFalse();
        first.EndedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0104_FR023_AJobRunAgainAfterItGaveItsPlaceUp_GoesBehindTheJobsThatWait() {
        var node = await HostAsync(configure: TestJobs.AddOrdered);
        var key = Tag();
        var order = new ConcurrentQueue<string>();
        string[] tags = [Tag(), Tag(), Tag()];
        foreach (var tag in tags)
            Script.On(tag, call => {
                order.Enqueue(call.Command.Tag);
                return Task.FromResult(Result.Success());
            });
        var ids = new List<Guid>();
        foreach (var tag in tags) ids.Add((await node.EnqueueAsync(new OrderedJob(tag, key))).Id);

        await using (var scope = node.CreateScope()) {
            var jobs = scope.Get<IJobs>();
            (await jobs.CancelAsync(ids[0], Ct)).Should().Be(JobCancelOutcome.Cancelled);
            (await jobs.GetAsync(ids[1], Ct))!.Blocked.Should().BeFalse();
            (await jobs.RetryAsync(ids[0], Ct)).Should().Be(JobRetryOutcome.Waiting);
            (await jobs.GetAsync(ids[0], Ct))!.Blocked.Should().BeTrue();
        }

        await node.StartWorkerAsync();
        foreach (var id in ids) await node.WaitForStateAsync(id, JobState.Succeeded);
        order.Should().Equal(tags[1], tags[2], tags[0]);
    }

    [Fact]
    public async Task Spec0104_FR024_JobsCancelledInOneStatement_FreeTheFirstThatIsLeft() {
        var node = await HostAsync(configure: TestJobs.AddOrdered);
        var key = Tag();
        var ids = new List<Guid>();
        for (var number = 0; number < 5; number++) ids.Add((await node.EnqueueAsync(new OrderedJob(Tag(), key))).Id);

        await node.ExecuteAsync(
            $"UPDATE elarion_jobs SET state = 'cancelled', ended_on_utc = {DateTimeOffset.UtcNow} WHERE id IN ({ids[0]}, {ids[1]}, {ids[3]})");

        (await node.GetAsync(ids[2])).Blocked.Should().BeFalse();
        (await node.GetAsync(ids[4])).Blocked.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0104_FR024_AJobThatALostNodeRan_KeepsItsPlace_UntilItRanAgain() {
        var lost = await RunningHostAsync(configure: TestJobs.AddOrdered);
        var (key, tag) = (Tag(), Tag());
        var order = new ConcurrentQueue<string>();
        Script.On(tag, async call => {
            if (call.Context.Attempt == 1) await Script.GateAsync(tag, call.Token);
            order.Enqueue($"first/{call.Context.Attempt}");
            return Result.Success();
        });
        var next = Tag();
        Script.On(next, _ => {
            order.Enqueue("second");
            return Task.FromResult(Result.Success());
        });
        var held = await lost.EnqueueAsync(new OrderedJob(tag, key));
        var behind = await lost.EnqueueAsync(new OrderedJob(next, key));
        await lost.WaitForStateAsync(held.Id, JobState.Running);

        lost.Crash();
        var other = await RunningPeerAsync(lost, TestJobs.AddOrdered);

        await other.WaitForStateAsync(behind.Id, JobState.Succeeded);
        order.Should().Equal("first/2", "second");
    }

    [Fact]
    public async Task Spec0104_FR025_ABlockedJob_KeepsItsLaterDueTime_AndIsNotOverdue() {
        var node = await HostAsync(configure: TestJobs.AddOrdered);
        var key = Tag();
        var first = await node.EnqueueAsync(new OrderedJob(Tag(), key));
        var later = DateTimeOffset.UtcNow.AddHours(1);
        var behind = await node.EnqueueAsync(new OrderedJob(Tag(), key), new JobOptions { DueAt = later });
        // The text SQLite's trigger writes sorts and reads as the one the driver writes.
        (await node.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE id = {behind.Id} AND due_on_utc = {JobStatements.NotDue}"))
            .Should().Be(1);

        await using (var scope = node.CreateScope())
            (await scope.Get<IJobs>().CancelAsync(first.Id, Ct)).Should().Be(JobCancelOutcome.Cancelled);

        var freed = await node.GetAsync(behind.Id);
        freed.Blocked.Should().BeFalse();
        freed.DueAt.Should().BeCloseTo(later, TimeSpan.FromMilliseconds(1));
        (await node.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE id = {behind.Id} AND due_on_utc > {later.AddMinutes(-1)} AND due_on_utc < {later.AddMinutes(1)}"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Spec0104_FR026_AFailedJobThatBlocksItsKey_IsNotPurged_OneThatBlocksNobodyIs() {
        var node = await RunningHostAsync(configure: TestJobs.AddOrdered);
        var (key, tag) = (Tag(), Tag());
        Script.On(tag, static _ => Task.FromResult<Result>(AppError.Validation("Wrong.")));
        var blocking = await node.EnqueueAsync(new OrderedJob(tag, key));
        var past = await node.EnqueueAsync(new OrderedPastFailuresJob(tag, key));
        await node.WaitForStateAsync(blocking.Id, JobState.Failed);
        await node.WaitForStateAsync(past.Id, JobState.Failed);
        await node.StopWorkerAsync();

        await using var scope = node.CreateScope();
        var store = new JobStoreWorker("", node.Services.GetRequiredService<IServiceScopeFactory>(),
            await JobStatements.ProviderOfAsync(scope.Session, Ct), JobTables.Default);
        await store.PurgeAsync(DateTimeOffset.UtcNow.AddDays(400), TimeSpan.Zero, TimeSpan.Zero, Ct);

        (await scope.Get<IJobs>().GetAsync(blocking.Id, Ct)).Should().NotBeNull();
        (await scope.Get<IJobs>().GetAsync(past.Id, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0104_FR028_AJobOfAKeyWithoutAnOrder_HasNoPlace() {
        var node = await HostAsync(configure: TestJobs.AddOrdered);
        var key = Tag();
        await node.EnqueueAsync(new KeyedJob(Tag(), key));
        var second = await node.EnqueueAsync(new KeyedJob(Tag(), key));

        (await node.GetAsync(second.Id)).Blocked.Should().BeFalse();
        (await node.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE order_no IS NOT NULL")).Should().Be(0);
    }

    // A transaction above read committed reads one snapshot, so the triggers cannot see what committed meanwhile. The
    // worker is told and frees the job; SQLite has one writer and no such snapshot, and passes the same test.
    [Fact]
    public async Task Spec0104_FR024_EnqueuesInASerializableTransaction_RunInOrder_WithoutWaitingForTheInterval() {
        var node = await RunningHostAsync(configure: static services => {
            TestJobs.AddOrdered(services);
            services.AddSingleton(TestTimings.Short with { OrderCheckInterval = TimeSpan.FromHours(1) });
        });
        // The first poll's own look is over.
        await node.WaitForStateAsync((await node.EnqueueAsync(new OrderedJob(Tag(), Tag()))).Id, JobState.Succeeded);
        var key = Tag();
        var ids = new List<Guid>();
        for (var number = 0; number < 3; number++) {
            await using var scope = node.CreateScope();
            await using var unit = await scope.UnitOfWork.BeginAsync(
                new UnitOfWorkOptions { IsolationLevel = IsolationLevel.Serializable }, Ct);
            ids.Add((await scope.Get<IJobs>().EnqueueAsync(new OrderedJob(Tag(), key), Ct)).Id);
            await unit.CommitAsync(Ct);
        }

        foreach (var id in ids) await node.WaitForStateAsync(id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0104_FR024_AJobThatEndsInASerializableTransaction_FreesTheJobEnqueuedMeanwhile() {
        var node = await RunningHostAsync(configure: static services => {
            TestJobs.AddOrdered(services);
            services.AddSingleton(TestTimings.Short with { OrderCheckInterval = TimeSpan.FromHours(1) });
        });
        var (key, tag) = (Tag(), Tag());
        Script.On(tag, async call => {
            if (IsPostgreSql) {
                // The snapshot is taken here, before the other enqueue commits.
                await call.WriteRowAsync();
                await Script.GateAsync(tag, call.Token);
            }

            return Result.Success();
        });
        var first = await node.EnqueueAsync(new OrderedSerializableJob(tag, key));
        if (IsPostgreSql) await node.WaitForStateAsync(first.Id, JobState.Running);
        if (IsPostgreSql) await Task.Delay(200, Ct);
        var second = await node.EnqueueAsync(new OrderedJob(Tag(), key));
        Script.Release(tag);

        await node.WaitForStateAsync(second.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0104_FR024_TheRepair_FreesOnlyTheFirstJobOfAKey() {
        var node = await HostAsync(configure: TestJobs.AddOrdered);
        string[] keys = [Tag(), Tag(), Tag()];
        var ids = new List<Guid>();
        foreach (var key in keys)
            for (var number = 0; number < 3; number++) ids.Add((await node.EnqueueAsync(new OrderedJob(Tag(), key))).Id);
        // As a transaction with an old snapshot leaves them: the first job of two keys blocked.
        await node.ExecuteAsync(
            $"UPDATE elarion_jobs SET blocked_due_on_utc = due_on_utc, due_on_utc = {JobStatements.NotDue} WHERE id IN ({ids[0]}, {ids[6]})");

        await using var scope = node.CreateScope();
        var provider = await JobStatements.ProviderOfAsync(scope.Session, Ct);
        (await JobOrder.FreeBlockedAsync(scope.Session, provider, JobTables.Default, Ct)).Should().Be(2);
        (await JobOrder.FreeBlockedAsync(scope.Session, provider, JobTables.Default, Ct)).Should().Be(0);

        for (var index = 0; index < ids.Count; index++)
            (await node.GetAsync(ids[index])).Blocked.Should().Be(index % 3 != 0);
    }
}

/// <summary>The order of a key on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobOrderTests(PostgreSqlJobStoreFixture fixture)
    : JobOrderTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The order of a key on SQLite.</summary>
public sealed class SqliteJobOrderTests(SqliteJobStoreFixture fixture)
    : JobOrderTests(fixture), IClassFixture<SqliteJobStoreFixture>;
