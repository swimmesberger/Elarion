using System.Collections.Concurrent;
using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Serialization;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// What a claim leaves out when the read of its poll found nothing of it (ADR-0232, open question 2): the sweep and the
/// look for running jobs without a run. The read is made outside the claim's lock, so these tests hold that what it
/// missed is found by the next poll, under constant load too, and that a claim made without it does everything.
/// </summary>
public abstract class JobClaimReasonsTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    // No renewal comes due in a test, so every claim of a node with these timings is one its poll's read asked for.
    private static readonly JobTimings HintedOnly = TestTimings.Short with {
        RenewInterval = TimeSpan.FromHours(1), LeaseDuration = TimeSpan.FromHours(2)
    };

    private const string Sweep = "DELETE FROM elarion_job_workers";
    private const string Lost = "SELECT 1 FROM elarion_job_workers w WHERE w.id = j.worker_id";

    [Fact]
    public async Task TheRead_AnswersEachReasonOnItsOwn() {
        var host = await HostAsync();
        var store = await StoreAsync(host);
        (await ReasonsAsync(host, store)).Should().Be(ClaimReasons.None);

        var due = await host.EnqueueAsync(new PlainJob(Tag()));
        (await ReasonsAsync(host, store)).Should().Be(ClaimReasons.Due);
        (await ReasonsAsync(host, store, room: false)).Should().Be(ClaimReasons.None);

        // Under this worker, and among its runs or not.
        await ClaimAsAsync(host, due.Id, store.WorkerId);
        (await ReasonsAsync(host, store, owned: due.Id)).Should().Be(ClaimReasons.None);
        (await ReasonsAsync(host, store)).Should().Be(ClaimReasons.Unowned);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET cancel_requested = {true} WHERE id = {due.Id}");
        (await ReasonsAsync(host, store, owned: due.Id)).Should().Be(ClaimReasons.Cancels);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET cancel_requested = {false} WHERE id = {due.Id}");

        var dead = await DeadWorkerAsync(host);
        (await ReasonsAsync(host, store, owned: due.Id)).Should().Be(ClaimReasons.Sweep, "a lease expired");
        await host.ExecuteAsync(
            $"UPDATE elarion_job_workers SET lease_until = {DateTimeOffset.UtcNow.AddHours(1)}, suspected_on = {DateTimeOffset.UtcNow} WHERE id = {dead}");
        (await ReasonsAsync(host, store, owned: due.Id)).Should().Be(ClaimReasons.Sweep, "a worker is suspected");

        await ClaimAsAsync(host, due.Id, dead);
        await host.ExecuteAsync($"DELETE FROM elarion_job_workers WHERE id = {dead}");
        (await ReasonsAsync(host, store)).Should().Be(ClaimReasons.Sweep, "a running job has no worker");

        await host.EnqueueAsync(new PlainJob(Tag()));
        await ClaimAsAsync(host, (await host.EnqueueAsync(new PlainJob(Tag()))).Id, store.WorkerId);
        (await ReasonsAsync(host, store)).Should().Be(ClaimReasons.Due | ClaimReasons.Sweep | ClaimReasons.Unowned);
    }

    [Fact]
    public async Task AClaimForDueJobsOnly_LeavesTheLostJobs_AndTheNextReadFindsThem() {
        // What became true between the read and the claim's lock: the claim was asked for due jobs alone.
        var host = await HostAsync();
        var store = await StoreAsync(host);
        var due = await host.EnqueueAsync(new PlainJob(Tag()));
        var lost = await host.EnqueueAsync(new PlainJob(Tag()), Later);
        await ClaimAsAsync(host, lost.Id, await DeadWorkerAsync(host, suspected: true));
        var unowned = await host.EnqueueAsync(new PlainJob(Tag()), Later);
        await ClaimAsAsync(host, unowned.Id, store.WorkerId);

        var first = await ClaimAsync(host, store, ClaimReasons.Due);

        first.Claimed.Select(static job => job.Id).Should().Equal(due.Id);
        (first.Moved, first.Unowned).Should().Be((0, 0));
        var next = await ReasonsAsync(host, store, owned: due.Id);
        next.Should().Be(ClaimReasons.Sweep | ClaimReasons.Unowned);

        var second = await ClaimAsync(host, store, next, owned: due.Id);

        (second.Moved, second.Unowned).Should().Be((1, 1));
        second.Claimed.Should().BeEquivalentTo([new { lost.Id }, new { unowned.Id }], "a lost run waits again and is due at once");
    }

    [Fact]
    public async Task AClaim_RenewsTheLease_AndAnswersTheCancelRequestsTheReadFound() {
        var host = await HostAsync();
        var store = await StoreAsync(host);
        var running = await host.EnqueueAsync(new PlainJob(Tag()));
        await ClaimAsAsync(host, running.Id, store.WorkerId);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET cancel_requested = {true} WHERE id = {running.Id}");
        await host.ExecuteAsync(
            $"UPDATE elarion_job_workers SET lease_until = {DateTimeOffset.UtcNow.AddHours(-1)}, suspected_on = {DateTimeOffset.UtcNow}");

        (await ClaimAsync(host, store, ClaimReasons.Due, owned: running.Id)).CancelRequests.Should().BeEmpty();
        (await host.ValueAsync<long>(
                $"SELECT count(*) FROM elarion_job_workers WHERE suspected_on IS NULL AND lease_until > {DateTimeOffset.UtcNow}"))
            .Should().Be(1);

        var next = await ReasonsAsync(host, store, owned: running.Id);
        next.Should().Be(ClaimReasons.Cancels, "the next poll finds what the claim left out");
        (await ClaimAsync(host, store, next, owned: running.Id)).CancelRequests.Should().Equal(running.Id);
    }

    [Fact]
    public async Task AClaimOfAWorkerWhoseRowIsGone_StartsNothing() {
        var host = await HostAsync();
        var store = await StoreAsync(host);
        var due = await host.EnqueueAsync(new PlainJob(Tag()));
        await host.ExecuteAsync($"DELETE FROM elarion_job_workers WHERE id = {store.WorkerId}");

        var claim = await ClaimAsync(host, store, ClaimReasons.Due);

        claim.Registered.Should().BeFalse();
        (await host.GetAsync(due.Id)).State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task ClaimsOfSeveralNodes_AtTheSameTime_StartNoJobTwice_AndKeepTheLimitAcrossNodes() {
        // The claim's lock is what holds the limit across nodes: each claim counts what the ones before it started.
        var host = await HostAsync();
        for (var index = 0; index < 30; index++) await host.EnqueueAsync(new PlainJob(Tag()));
        var stores = new List<JobStoreWorker>();
        for (var node = 0; node < 8; node++) stores.Add(await StoreAsync(host));

        var claims = await Task.WhenAll(stores.Select(store => ClaimAsync(host, store, ClaimReasons.Due, acrossNodes: 13)));

        claims.SelectMany(static claim => claim.Claimed).Select(static job => job.Id).Should().OnlyHaveUniqueItems()
            .And.HaveCount(13);
    }

    [Fact]
    public async Task AClaimThatWaitedForItsLock_FillsThePlacesThatRunsLeftMeanwhile() {
        Assert.SkipUnless(IsPostgreSql, "On SQLite a run cannot write its end while another transaction holds the write lock.");
        const int places = 4;
        var host = await RunningHostAsync(configure: static services => {
            services.AddSingleton(HintedOnly);
            services.Configure<JobsOptions>(static options => options.MaxConcurrentJobs = places);
        });
        var first = Enumerable.Range(0, places).Select(_ => Gated()).ToList();
        foreach (var tag in first) await host.EnqueueAsync(new NoTransactionJob(tag));
        await Wait.UntilAsync(() => first.All(tag => Script.CallsOf(tag).Count == 1));
        var next = Enumerable.Range(0, places).Select(_ => Gated()).ToList();
        var ids = new List<Guid>();
        foreach (var tag in next) ids.Add((await host.EnqueueAsync(new NoTransactionJob(tag))).Id);

        await using (var other = Peer(host).CreateScope()) {
            // Another node's claim, as this node sees it: the lock is taken.
            await using var claim = await other.Get<ISqlDatabase>().BeginTransactionAsync(Ct);
            await JobStatements.TakeClaimLockAsync(claim, await JobStatements.ProviderOfAsync(claim, Ct), JobTables.Default, Ct);
            Script.Release(first[0]);
            await Wait.UntilAsync(async () => await host.ValueAsync<long>(
                $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())") == 1);
            foreach (var tag in first.Skip(1)) Script.Release(tag);
            await Wait.UntilAsync(() => host.Worker.RunningCount == 0);
            await claim.CommitAsync(Ct);
        }

        await Wait.UntilAsync(() => next.All(tag => Script.CallsOf(tag).Count == 1));
        // The jobs of one claim share their start time.
        (await host.ValueAsync<long>($"SELECT count(DISTINCT started_on_utc) FROM elarion_jobs WHERE id IN {ids}")).Should().Be(1);

        string Gated() {
            var tag = Tag();
            Script.On(tag, async call => {
                await Script.GateAsync(tag, call.Token);
                return Result.Success();
            });
            return tag;
        }
    }

    [Fact]
    public async Task APollWithDueJobsOnly_SendsNoSweep() {
        var host = await HostAsync(configure: static services => services.AddSingleton(HintedOnly));
        await host.Worker.PollOnceAsync(Ct);
        await host.EnqueueAsync(new PlainJob(Tag()));

        var sent = await StatementsAsync(host, () => host.Worker.PollOnceAsync(Ct));

        host.Worker.Claims.Should().Be(1);
        sent.Should().NotContain(text => text.Contains(Sweep) || text.Contains(Lost));
        // The read, the renewal (which takes the lock on PostgreSQL), the due jobs of the queues, the starts.
        var queues = sent.Count(static text => text.Contains("SELECT j.id, j.job_key"));
        sent.TakeWhile(static text => !text.Contains("attempt = attempt + 1")).Should().HaveCount(2 + queues);
    }

    [Fact]
    public async Task APollThatClaimsBecauseTheRenewalIsDue_SweepsWithoutTheRead() {
        var host = await HostAsync(configure: static services =>
            services.AddSingleton(TestTimings.Short with { RenewInterval = TimeSpan.Zero }));
        await host.Worker.PollOnceAsync(Ct);
        // Suspected long ago, so one sweep takes the job.
        var lost = await host.EnqueueAsync(new PlainJob(Tag()), Later);
        await ClaimAsAsync(host, lost.Id, await DeadWorkerAsync(host, suspected: true));

        var sent = await StatementsAsync(host, () => host.Worker.PollOnceAsync(Ct));

        sent.Should().Contain(text => text.Contains(Sweep));
        await host.WaitForStateAsync(lost.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task UnderConstantLoad_ADeadWorkersJob_IsTakenOver_InTwoSteps_AsSoonAsTheTimingsAllow() {
        await using var load = await LoadedHostAsync();
        var host = load.Host;
        var lost = await host.EnqueueAsync(new NoTransactionJob(Tag()), Later);
        var expired = DateTimeOffset.UtcNow;
        await ClaimAsAsync(host, lost.Id, await DeadWorkerAsync(host));

        await host.WaitForStateAsync(lost.Id, JobState.Succeeded, TimeSpan.FromSeconds(20));

        var info = await host.GetAsync(lost.Id);
        info.Attempts.Should().Be(2);
        var started = await host.ValueAsync<DateTimeOffset>($"SELECT started_on_utc FROM elarion_jobs WHERE id = {lost.Id}");
        (started - expired).Should().BeGreaterThanOrEqualTo(HintedOnly.SuspectWait, "a suspicion stands before the jobs go")
            // The margin is the machine's: the load polls every few milliseconds.
            .And.BeLessThan(HintedOnly.SuspectWait + TimeSpan.FromSeconds(8));
        await load.AssertStillLoadedAsync();
    }

    [Fact]
    public async Task UnderConstantLoad_ARunningJobWithoutARun_RunsAgain() {
        await using var load = await LoadedHostAsync();
        var host = load.Host;
        var job = await host.EnqueueAsync(new NoTransactionJob(Tag()), Later);
        await ClaimAsAsync(host, job.Id, host.Worker.WorkerIds.Values.Single());

        await host.WaitForStateAsync(job.Id, JobState.Succeeded, TimeSpan.FromSeconds(20));

        await load.AssertStillLoadedAsync();
    }

    [Fact]
    public async Task UnderConstantLoad_ACancelRequest_StopsTheRun() {
        await using var load = await LoadedHostAsync();
        var host = load.Host;
        var tag = Tag();
        Script.On(tag, async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        await using (var scope = Peer(host).CreateScope())
            (await scope.Get<IJobs>().CancelAsync(job.Id, Ct)).Should().Be(JobCancelOutcome.StopRequested);

        await host.WaitForStateAsync(job.Id, JobState.Cancelled, TimeSpan.FromSeconds(20));
        await load.AssertStillLoadedAsync();
    }

    private static readonly JobOptions Later = new() { Delay = TimeSpan.FromHours(1) };

    // A running node on which jobs never run out: each of four enqueues the next one, due at once, until the test ends.
    private async Task<Load> LoadedHostAsync() {
        var host = await RunningHostAsync(configure: static services => services.AddSingleton(HintedOnly));
        var tag = Tag();
        var load = new Load(host, () => Script.CallsOf(tag).Count());
        Script.On(tag, async call => {
            await Task.Delay(5, CancellationToken.None);
            if (!load.Ended) await host.EnqueueAsync(new NoTransactionJob(tag));
            return Result.Success();
        });
        for (var chain = 0; chain < 4; chain++) await host.EnqueueAsync(new NoTransactionJob(tag));
        await Wait.UntilAsync(() => load.Runs > 20, describe: Diagnostics);
        load.Begin();
        return load;
    }

    private sealed class Load(JobTestHost host, Func<int> runs) : IAsyncDisposable {
        private volatile bool _ended;
        private int _runsBefore;
        private int _claimsBefore;

        public JobTestHost Host => host;

        public int Runs => runs();

        public bool Ended => _ended;

        public void Begin() {
            (_runsBefore, _claimsBefore) = (Runs, host.Worker.Claims);
        }

        // Waits rather than looks: on SQLite the enqueues and the claim wait for one write lock, and the driver sleeps
        // between its attempts, so nothing may start for most of a second. A load that goes on afterwards never ran out.
        public Task AssertStillLoadedAsync() {
            return Wait.UntilAsync(() => Runs > _runsBefore && host.Worker.Claims > _claimsBefore,
                describe: () => $"The load stopped at {Runs} runs and {host.Worker.Claims} claims.");
        }

        public ValueTask DisposeAsync() {
            _ended = true;
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<JobStoreWorker> StoreAsync(JobTestHost host) {
        await using var scope = host.CreateScope();
        var provider = await JobStatements.ProviderOfAsync(scope.Get<ISqlSession>(), Ct);
        var store = new JobStoreWorker("", scope.Get<IServiceScopeFactory>(), provider);
        await store.RegisterAsync(HintedOnly, Ct);
        return store;
    }

    private static string[] Known(JobTestHost host) {
        return [.. host.Services.GetRequiredService<JobCatalog>().All.SelectMany(static job => job.Aliases.Prepend(job.Name))];
    }

    private static Task<ClaimReasons> ReasonsAsync(JobTestHost host, JobStoreWorker store, bool room = true, Guid? owned = null) {
        return store.HasWorkAsync(Known(host), room ? ["default"] : [], owned is { } id ? [id] : [], DateTimeOffset.UtcNow, Ct);
    }

    private static Task<ClaimResult> ClaimAsync(JobTestHost host, JobStoreWorker store, ClaimReasons reasons, Guid? owned = null,
        int? acrossNodes = null) {
        return store.ClaimAsync(Known(host), owned is { } id ? [id] : [], host.Services.GetRequiredService<JobCatalog>(),
            static () => new NodeRoom([new QueueRoom("default", 10)], 10), _ => acrossNodes, TimeProvider.System, Random.Shared.NextDouble,
            host.Services.GetRequiredService<IElarionJsonSerialization>().Options, HintedOnly, null, Ct, reasons);
    }

    // The statements `work` sends to the host's database.
    private static async Task<IReadOnlyCollection<string>> StatementsAsync(JobTestHost host, Func<Task> work) {
        string database;
        await using (var scope = host.CreateScope()) database = DatabaseOf(await scope.Session.GetConnectionAsync(Ct));
        var sent = new Statements(database);
        using (SqlCommandListeners.Add(sent)) await work();
        return sent.Texts;
    }

    private sealed class Statements(string database) : ISqlCommandListener {
        public ConcurrentQueue<string> Texts { get; } = new();

        public void OnCommand(DbCommand command) {
            if (command.Connection is { } connection && DatabaseOf(connection) == database) Texts.Enqueue(command.CommandText);
        }
    }
}

/// <summary>What a claim leaves out on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobClaimReasonsTests(PostgreSqlJobStoreFixture fixture)
    : JobClaimReasonsTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>What a claim leaves out on SQLite.</summary>
public sealed class SqliteJobClaimReasonsTests(SqliteJobStoreFixture fixture)
    : JobClaimReasonsTests(fixture), IClassFixture<SqliteJobStoreFixture>;
