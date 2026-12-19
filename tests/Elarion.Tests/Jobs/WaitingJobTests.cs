using AwesomeAssertions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Tests.Infrastructure;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The waiting job of a key (spec 0073, FR-006 to FR-009, FR-014): found without a lock and cancelled without its id, in
/// the caller's tenant and under a former name, and never a job that runs.
/// </summary>
public abstract class WaitingJobTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0073_FR007_ADeadlineCancelledByItsKey_NeverRuns_AndNobodyStoredItsId(StoreHost kind) {
        var host = await HostAsync(kind);
        var orderId = Guid.CreateVersion7();
        var other = await host.EnqueueAsync(new DeadlineJob(Tag(), Guid.CreateVersion7()));
        var deadline = await host.EnqueueAsync(new DeadlineJob(Tag(), orderId));

        CancelWaitingOutcome outcome;
        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            outcome = await scope.Get<IJobs>().CancelWaitingAsync<DeadlineJob>(orderId, Ct);
            await unit.CommitAsync(Ct);
        }

        outcome.Should().Be(CancelWaitingOutcome.Cancelled);
        (await host.GetAsync(deadline.Id)).State.Should().Be(JobState.Cancelled);
        (await host.GetAsync(other.Id)).State.Should().Be(JobState.Waiting);
        var claimed = await ClaimOnceAsync(host);
        claimed.Claimed.Select(static job => job.Id).Should().Equal(other.Id);
        (await FindAsync<DeadlineJob>(host, orderId)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0073_FR006_TheWaitingJobOfAKey_IsFound_ByAGuidAStringOrANumber() {
        var host = await HostAsync();
        var orderId = Guid.CreateVersion7();
        var key = Tag();
        var due = DateTimeOffset.UtcNow.AddHours(1);
        var deadline = await host.EnqueueAsync(new DeadlineJob(Tag(), orderId), new JobOptions { DueAt = due });
        var replaced = await host.EnqueueAsync(new ReplaceJob(Tag(), key));
        var numbered = await host.EnqueueAsync(new NumberedJob(Tag(), 42));

        (await FindAsync<DeadlineJob>(host, orderId)).Should().Be(await host.GetAsync(deadline.Id));
        (await FindAsync<ReplaceJob>(host, key)).Should().Be(await host.GetAsync(replaced.Id));
        (await FindAsync<NumberedJob>(host, 42)).Should().Be(await host.GetAsync(numbered.Id));
        (await FindAsync<NumberedJob>(host, 43)).Should().BeNull();
        (await FindAsync<ReplaceJob>(host, Tag())).Should().BeNull();
        (await CancelAsync<NumberedJob>(host, 42)).Should().Be(CancelWaitingOutcome.Cancelled);
        (await CancelAsync<ReplaceJob>(host, key)).Should().Be(CancelWaitingOutcome.Cancelled);
        (await CancelAsync<ReplaceJob>(host, key)).Should().Be(CancelWaitingOutcome.NotFound);
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0073_FR007_ACancelThatRollsBack_LeavesTheJobWaiting(StoreHost kind) {
        var host = await HostAsync(kind);
        var orderId = Guid.CreateVersion7();
        var deadline = await host.EnqueueAsync(new DeadlineJob(Tag(), orderId));

        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            var jobs = scope.Get<IJobs>();
            (await jobs.CancelWaitingAsync<DeadlineJob>(orderId, Ct)).Should().Be(CancelWaitingOutcome.Cancelled);
            (await jobs.FindWaitingAsync<DeadlineJob>(orderId, Ct)).Should().BeNull();
            await unit.RollbackAsync(Ct);
        }

        (await host.GetAsync(deadline.Id)).State.Should().Be(JobState.Waiting);
        (await FindAsync<DeadlineJob>(host, orderId))!.Id.Should().Be(deadline.Id);
    }

    // The page that shows the deadline does not wait for the command that is moving it, and shows the time before.
    [Fact]
    public async Task Spec0073_FR006_FindingBesideACommandThatHoldsTheRow_DoesNotWait_AndShowsTheTimeBefore() {
        var host = await HostAsync();
        var orderId = Guid.CreateVersion7();
        var before = DateTimeOffset.UtcNow.AddHours(1);
        var deadline = await host.EnqueueAsync(new DeadlineJob("before", orderId), new JobOptions { DueAt = before });

        await using (var mover = host.CreateScope()) {
            await using var unit = await mover.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            (await mover.Get<IJobs>().EnqueueAsync(new DeadlineJob("moved", orderId),
                new JobOptions { DueAt = before.AddDays(1) }, Ct)).Outcome.Should().Be(EnqueueOutcome.Replaced);

            var seen = await FindAsync<DeadlineJob>(Peer(host), orderId).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            seen!.Id.Should().Be(deadline.Id);
            seen.DueAt.Should().BeCloseTo(before, TimeSpan.FromMilliseconds(1));
            await unit.CommitAsync(Ct);
        }

        (await FindAsync<DeadlineJob>(host, orderId))!.DueAt.Should().BeCloseTo(before.AddDays(1), TimeSpan.FromMilliseconds(1));
    }

    // The cancel by key waits for the command that holds the row, and then cancels the moved job.
    [Fact]
    public async Task Spec0073_FR007_CancellingBesideACommandThatHoldsTheRow_CancelsTheJobWhenThatCommits() {
        Assert.SkipUnless(IsPostgreSql,
            "SQLite has one writer at a time: the cancel could not run beside the command that holds the row.");
        var host = await HostAsync();
        var orderId = Guid.CreateVersion7();
        var before = DateTimeOffset.UtcNow.AddHours(1);
        var deadline = await host.EnqueueAsync(new DeadlineJob("before", orderId), new JobOptions { DueAt = before });

        Task<CancelWaitingOutcome> cancel;
        await using (var mover = host.CreateScope()) {
            await using var unit = await mover.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            (await mover.Get<IJobs>().EnqueueAsync(new DeadlineJob("moved", orderId),
                new JobOptions { DueAt = before.AddDays(1) }, Ct)).Outcome.Should().Be(EnqueueOutcome.Replaced);

            cancel = CancelAsync<DeadlineJob>(Peer(host), orderId);
            await Task.Delay(300, Ct);
            cancel.IsCompleted.Should().BeFalse("the cancel waits for the command that holds the row");
            await unit.CommitAsync(Ct);
        }

        (await cancel.WaitAsync(Wait.Default, Ct)).Should().Be(CancelWaitingOutcome.Cancelled);
        (await host.GetAsync(deadline.Id)).State.Should().Be(JobState.Cancelled);
    }

    [Fact]
    public async Task Spec0073_FR007_AJobThatRuns_IsNotStopped_AndTheAnswerSaysItRuns() {
        var host = await HostAsync();
        var orderId = Guid.CreateVersion7();
        var deadline = await host.EnqueueAsync(new DeadlineJob(Tag(), orderId));
        await ClaimAsAsync(host, deadline.Id, Guid.CreateVersion7());
        var before = await RowOfAsync(host, deadline.Id);

        var outcome = await CancelAsync<DeadlineJob>(host, orderId);

        outcome.Should().Be(CancelWaitingOutcome.Running);
        (await RowOfAsync(host, deadline.Id)).Should().Be(before);
        before.Info.State.Should().Be(JobState.Running);
        before.CancelRequested.Should().BeFalse();
        (await FindAsync<DeadlineJob>(host, orderId)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0073_FR007_AJobThatRuns_AndANewerOneThatWaits_TheWaitingOneIsCancelled() {
        var host = await HostAsync();
        var key = Tag();
        var running = await host.EnqueueAsync(new ReplaceJob(Tag(), key));
        await ClaimAsAsync(host, running.Id, Guid.CreateVersion7());
        var waiting = await host.EnqueueAsync(new ReplaceJob(Tag(), key));

        (await CancelAsync<ReplaceJob>(host, key)).Should().Be(CancelWaitingOutcome.Cancelled);

        (await host.GetAsync(waiting.Id)).State.Should().Be(JobState.Cancelled);
        (await host.GetAsync(running.Id)).State.Should().Be(JobState.Running);
    }

    // FR-009 on one database that several tenants share: the waiting job of a key is the one of the caller's label, the
    // job an enqueue in the same scope would keep or replace. In no tenant and in the system scope that is a job of no
    // tenant.
    [Theory]
    [InlineData("acme", "acme", true)]
    [InlineData("acme", "globex", false)]
    [InlineData("acme", "", false)]
    [InlineData("acme", SystemCaller, false)]
    [InlineData(null, "acme", false)]
    [InlineData(null, "", true)]
    [InlineData(null, SystemCaller, true)]
    public async Task Spec0073_FR009_FindAndCancel_SeeOnlyTheWaitingJobOfTheCallersTenant(string? owner, string caller,
        bool sees) {
        var host = await TenantHostAsync();
        var orderId = Guid.CreateVersion7();
        var deadline = owner is null
            ? await host.EnqueueAsync(new DeadlineJob(Tag(), orderId))
            : await EnqueueInAsync(host, owner, new DeadlineJob(Tag(), orderId));
        var before = await RowOfAsync(host, deadline.Id);

        var found = await CallAsAsync(host, caller, async jobs => await jobs.FindWaitingAsync<DeadlineJob>(orderId, Ct));
        var outcome = await CallAsAsync(host, caller, async jobs => await jobs.CancelWaitingAsync<DeadlineJob>(orderId, Ct));

        if (sees) {
            found!.Id.Should().Be(deadline.Id);
            outcome.Should().Be(CancelWaitingOutcome.Cancelled);
            (await host.GetAsync(deadline.Id)).State.Should().Be(JobState.Cancelled);
            return;
        }

        found.Should().BeNull();
        outcome.Should().Be(CancelWaitingOutcome.NotFound);
        (await RowOfAsync(host, deadline.Id)).Should().Be(before);
    }

    [Fact]
    public async Task Spec0073_FR009_AJobThatRunsInAnotherTenant_IsNotAnsweredAsRunning() {
        var host = await TenantHostAsync();
        var orderId = Guid.CreateVersion7();
        var deadline = await EnqueueInAsync(host, "acme", new DeadlineJob(Tag(), orderId));
        await ClaimAsAsync(host, deadline.Id, Guid.CreateVersion7());

        (await CallAsAsync(host, "globex", async jobs => await jobs.CancelWaitingAsync<DeadlineJob>(orderId, Ct)))
            .Should().Be(CancelWaitingOutcome.NotFound);
        (await CallAsAsync(host, "acme", async jobs => await jobs.CancelWaitingAsync<DeadlineJob>(orderId, Ct)))
            .Should().Be(CancelWaitingOutcome.Running);
    }

    // A deadline enqueued before the job was renamed waits under the former name, and is still found by its key.
    [Theory]
    [InlineData("keep")]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0073_FR009_AJobStoredUnderAFormerName_IsFoundAndCancelledByItsKey(string rule) {
        var host = await HostAsync();
        var key = Tag();
        var former = await StoreUnderAsync(host, $"test.renamed-{rule}-former", "renamed:" + key,
            RenamedCommand(rule, "old", key), DateTimeOffset.UtcNow.AddHours(1));

        var found = rule switch {
            "keep" => await FindAsync<RenamedKeepJob>(host, key),
            "replace" => await FindAsync<RenamedReplaceJob>(host, key),
            _ => await FindAsync<RenamedMergeJob>(host, key)
        };
        var outcome = rule switch {
            "keep" => await CancelAsync<RenamedKeepJob>(host, key),
            "replace" => await CancelAsync<RenamedReplaceJob>(host, key),
            _ => await CancelAsync<RenamedMergeJob>(host, key)
        };

        found!.Id.Should().Be(former);
        found.Name.Should().Be($"test.renamed-{rule}-former");
        outcome.Should().Be(CancelWaitingOutcome.Cancelled);
        (await host.GetAsync(former)).State.Should().Be(JobState.Cancelled);
    }

    // FR-008 where the build cannot judge (here: the test's handlers are generic, so the analyzer leaves them alone): the
    // call throws, names the command and changes nothing.
    [Fact]
    public async Task Spec0073_FR008_ACallTheBuildCouldNotJudge_Throws_ForAJobThatMayWaitManyTimes_OrAKeyOfAnotherType() {
        var host = await HostAsync();
        var keyed = await host.EnqueueAsync(new KeyedJob(Tag(), "k"));
        await using var scope = host.CreateScope();
        var jobs = scope.Get<IJobs>();

        // WhenWaiting.Add: many jobs may wait under one key.
        (await FluentThrows(() => jobs.FindWaitingAsync<KeyedJob>("k", Ct).AsTask())).Should().Contain("WhenWaiting.Add");
        (await FluentThrows(() => jobs.CancelWaitingAsync<KeyedJob>("k", Ct).AsTask())).Should().Contain("WhenWaiting.Add");
        // Keep without a key member: no value names the job.
        (await FluentThrows(() => jobs.FindWaitingAsync<SingleJob>("k", Ct).AsTask())).Should().Contain("[JobKey]");
        // A key of another type than the job's key member.
        (await FluentThrows(() => jobs.CancelWaitingAsync<KeepJob>(Guid.CreateVersion7(), Ct).AsTask()))
            .Should().Contain("'Guid'").And.Contain("'String'");
        (await FluentThrows(() => jobs.FindWaitingAsync<DeadlineJob>(42, Ct).AsTask()))
            .Should().Contain("'Int64'").And.Contain("'Guid'");
        // A command no job takes.
        (await FluentThrows(() => jobs.FindWaitingAsync<UnknownJob>("k", Ct).AsTask())).Should().Contain(nameof(UnknownJob));

        (await host.GetAsync(keyed.Id)).State.Should().Be(JobState.Waiting);
    }

    private static async Task<string> FluentThrows<T>(Func<Task<T>> call) {
        return (await call.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
    }

    private static async Task<JobInfo?> FindAsync<TCommand>(JobTestHost host, string key) where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        return await scope.Get<IJobs>().FindWaitingAsync<TCommand>(key, Ct);
    }

    private static async Task<JobInfo?> FindAsync<TCommand>(JobTestHost host, Guid key) where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        return await scope.Get<IJobs>().FindWaitingAsync<TCommand>(key, Ct);
    }

    private static async Task<JobInfo?> FindAsync<TCommand>(JobTestHost host, long key) where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        return await scope.Get<IJobs>().FindWaitingAsync<TCommand>(key, Ct);
    }

    private static async Task<CancelWaitingOutcome> CancelAsync<TCommand>(JobTestHost host, string key)
        where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        return await scope.Get<IJobs>().CancelWaitingAsync<TCommand>(key, Ct);
    }

    private static async Task<CancelWaitingOutcome> CancelAsync<TCommand>(JobTestHost host, Guid key)
        where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        return await scope.Get<IJobs>().CancelWaitingAsync<TCommand>(key, Ct);
    }

    private static async Task<CancelWaitingOutcome> CancelAsync<TCommand>(JobTestHost host, long key)
        where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        return await scope.Get<IJobs>().CancelWaitingAsync<TCommand>(key, Ct);
    }
}

/// <summary>The waiting job of a key on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWaitingJobTests(PostgreSqlJobStoreFixture fixture)
    : WaitingJobTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The waiting job of a key on SQLite.</summary>
public sealed class SqliteWaitingJobTests(SqliteJobStoreFixture fixture)
    : WaitingJobTests(fixture), IClassFixture<SqliteJobStoreFixture>;
