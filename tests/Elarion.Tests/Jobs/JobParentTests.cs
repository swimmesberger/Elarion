using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>The jobs of a package built on the job store, on SQLite.</summary>
public sealed class SqliteJobParentTests(SqliteJobStoreFixture fixture)
    : JobParentTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>The jobs of a package built on the job store, on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobParentTests(PostgreSqlJobStoreFixture fixture)
    : JobParentTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>
/// What a package built on jobs gets from the job store (ADR-0275): it enqueues a job with an id and a parent of its own
/// (<see cref="IJobStore"/>), is told of the end once, in the transaction that ends the job, whichever way it ended, and says
/// whether the job may still be run again (<see cref="IJobParentObserver"/>).
/// </summary>
public abstract class JobParentTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private readonly Observer _observer = new();

    [Fact]
    public async Task Adr0275_AnEnqueueWithAnId_StoresTheJobUnderIt_WithItsParent() {
        var host = await ObservedHostAsync();
        var (id, parent) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        var enqueued = await EnqueueAsync(host, new PlainJob(Tag()), id, parent);

        enqueued.Should().Be(new EnqueuedJob { Id = id, Outcome = EnqueueOutcome.Created });
        var job = await host.GetAsync(id);
        job.Parent.Should().Be(new JobParent(Observer.Orders, parent));
        job.State.Should().Be(JobState.Waiting);
        await using var scope = host.CreateScope();
        scope.Get<IJobStore>().Find(typeof(PlainJob))!.Name.Should().Be(job.Name);
        scope.Get<IJobStore>().Find(typeof(string)).Should().BeNull("a string is no job's command");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Adr0275_AJobThatSucceeds_IsToldOnce_WithItsAnswer(bool transactional) {
        var host = await ObservedHostAsync();
        var parent = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();

        if (transactional) await EnqueueAsync(host, new PlainJob(Tag()), id, parent);
        else await EnqueueAsync(host, new NoTransactionJob(Tag()), id, parent);
        await host.StartWorkerAsync();
        await host.WaitForStateAsync(id, JobState.Succeeded);

        var end = _observer.Of(parent).Should().ContainSingle().Subject;
        end.Id.Should().Be(id);
        end.State.Should().Be(JobState.Succeeded);
        end.Error.Should().BeNull();
    }

    [Fact]
    public async Task Adr0275_AJobThatIsTriedAgain_IsToldOnlyWhenItFailedForGood() {
        var host = await ObservedHostAsync();
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult<Result>(AppError.Internal("The index is busy.")));
        var (id, parent) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        await EnqueueAsync(host, new QuickRetryJob(tag), id, parent);
        await host.StartWorkerAsync();
        var job = await host.WaitForStateAsync(id, JobState.Failed);

        job.Attempts.Should().Be(3);
        var end = _observer.Of(parent).Should().ContainSingle().Subject;
        end.State.Should().Be(JobState.Failed);
        end.Error!.Message.Should().Be("The index is busy.");
    }

    [Fact]
    public async Task Adr0275_ALostJobThatIsNotRunAgain_IsToldAsInterrupted() {
        var host = await ObservedHostAsync();
        var (id, parent) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await EnqueueAsync(host, new FailOnInterruptJob(Tag()), id, parent);
        await ClaimAsAsync(host, id, await DeadWorkerAsync(host));

        await host.StartWorkerAsync();
        await host.WaitForStateAsync(id, JobState.Interrupted);

        var end = _observer.Of(parent).Should().ContainSingle().Subject;
        end.State.Should().Be(JobState.Interrupted);
        end.Error!.Code.Should().Be("job.interrupted");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Adr0275_ACancelledJob_IsTold_ByItsIdAndByItsKey(bool byKey) {
        var host = await ObservedHostAsync();
        var (id, parent) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var tag = Tag();
        await EnqueueAsync(host, new KeepJob(tag, tag), id, parent);

        await using (var scope = host.CreateScope()) {
            if (byKey)
                (await scope.Get<IJobs>().CancelWaitingAsync<KeepJob>(tag, Ct)).Should().Be(CancelWaitingOutcome.Cancelled);
            else
                (await scope.Get<IJobs>().CancelAsync(id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
        }

        _observer.Of(parent).Should().ContainSingle().Which.State.Should().Be(JobState.Cancelled);
        (await host.GetAsync(id)).State.Should().Be(JobState.Cancelled);
    }

    [Fact]
    public async Task Adr0275_WhenTheObserverThrows_TheJobsEndRollsBackWithItsWrites_AndIsTriedAgain() {
        var host = await ObservedHostAsync();
        var tag = Tag();
        Script.On(tag, static async call => {
            await call.WriteRowAsync();
            return Result.Success();
        });
        _observer.Failures = 1;
        var (id, parent) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        await EnqueueAsync(host, new QuickRetryJob(tag), id, parent);
        await host.StartWorkerAsync();
        var job = await host.WaitForStateAsync(id, JobState.Succeeded);

        job.Attempts.Should().Be(2);
        _observer.Of(parent).Should().HaveCount(2, "it threw at the first end, and heard of the second");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1, "the first attempt's row rolled back with its end");
        (await host.ValueAsync<long>($"SELECT count(*) FROM store_demo_rows WHERE tag = {"end:" + parent.ToString("D")}"))
            .Should().Be(1, "what the observer writes commits with the end");
    }

    [Fact]
    public async Task Adr0275_AJobWithoutAParent_IsNotTold() {
        var host = await ObservedHostAsync();
        var job = await host.EnqueueAsync(new PlainJob(Tag()));

        await host.StartWorkerAsync();
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);

        _observer.All.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0165_FR021_AJobWhoseEndItsParentRecorded_IsNotRunAgain_AndChangesNothing() {
        var host = await ObservedHostAsync();
        var (recorded, other, parent) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await EnqueueAsync(host, new PlainJob(Tag()), recorded, parent);
        await EnqueueAsync(host, new PlainJob(Tag()), other, parent);
        await using var scope = host.CreateScope();
        var jobs = scope.Get<IJobs>();
        await jobs.CancelAsync(recorded, Ct);
        await jobs.CancelAsync(other, Ct);
        _observer.Recorded[recorded] = parent;
        var before = await host.GetAsync(recorded);

        (await jobs.RetryAsync(recorded, Ct)).Should().Be(JobRetryOutcome.RecordedByParent);
        (await jobs.RetryAsync(other, Ct)).Should().Be(JobRetryOutcome.Waiting, "its parent has not recorded its end");

        (await host.GetAsync(recorded)).Should().Be(before);
    }

    [Fact]
    public async Task Spec0165_AJobOfAResourceNobodyAnswersFor_EndsAndIsRetriedAsOneWithoutAParent() {
        var host = await ObservedHostAsync();
        var (id, parent) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await EnqueueAsync(host, new PlainJob(Tag()), id, parent, "shipments");
        await using var scope = host.CreateScope();

        (await scope.Get<IJobs>().CancelAsync(id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
        _observer.Recorded[id] = parent;

        (await scope.Get<IJobs>().RetryAsync(id, Ct)).Should().Be(JobRetryOutcome.Waiting);
        _observer.All.Should().BeEmpty();
        (await host.GetAsync(id)).Parent.Should().Be(new JobParent("shipments", parent));
    }

    [Fact]
    public async Task Adr0275_DeleteEnded_LeavesTheOpenJobs() {
        var host = await ObservedHostAsync();
        var (ended, open, parent) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await EnqueueAsync(host, new PlainJob(Tag()), ended, parent);
        await EnqueueAsync(host, new PlainJob(Tag()), open, parent);
        await using var scope = host.CreateScope();
        (await scope.Get<IJobs>().CancelAsync(ended, Ct)).Should().Be(JobCancelOutcome.Cancelled);

        (await scope.Get<IJobStore>().DeleteEndedAsync([ended, open], Ct)).Should().Be(1);

        (await scope.Get<IJobs>().GetAsync(ended, Ct)).Should().BeNull();
        (await scope.Get<IJobs>().GetAsync(open, Ct))!.State.Should().Be(JobState.Waiting);
    }

    private Task<JobTestHost> ObservedHostAsync() {
        return HostAsync(configure: services => services.AddSingleton<IJobParentObserver>(_observer));
    }

    private static async Task<EnqueuedJob> EnqueueAsync(JobTestHost host, ITestJob command, Guid id, Guid parent,
        string resource = Observer.Orders) {
        await using var scope = host.CreateScope();
        return await scope.Get<IJobStore>().EnqueueAsync(command, id, new JobParent(resource, parent), Ct);
    }

    private sealed class Observer : IJobParentObserver {
        public const string Orders = "orders";
        private int _failures;

        public string Resource => Orders;

        /// <summary>The jobs whose end the parent has recorded.</summary>
        public ConcurrentDictionary<Guid, Guid> Recorded { get; } = new();

        public ConcurrentQueue<JobEnd> All { get; } = new();

        /// <summary>How many calls throw after they wrote.</summary>
        public int Failures { set => _failures = value; }

        public List<JobEnd> Of(Guid parent) => [.. All.Where(end => end.ParentId == parent)];

        public ValueTask<bool> HasRecordedAsync(IServiceProvider services, Guid parentId, Guid jobId, CancellationToken ct) {
            return ValueTask.FromResult(Recorded.TryGetValue(jobId, out var parent) && parent == parentId);
        }

        public async ValueTask EndedAsync(IServiceProvider services, JobEnd end, CancellationToken ct) {
            All.Enqueue(end);
            await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"INSERT INTO store_demo_rows (id, tag) VALUES ({Guid.CreateVersion7()}, {"end:" + end.ParentId.ToString("D")})", ct);
            if (Interlocked.Decrement(ref _failures) >= 0) throw new InvalidOperationException("The observer failed.");
        }
    }
}
