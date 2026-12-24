using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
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
    public async Task TheRead_FindsADueJob_InAnyQueueThatMayStartOne() {
        var host = await HostAsync();
        var store = await StoreAsync(host);
        string[] queues = ["default", "reports", "mail"];
        (await DueAsync()).Should().BeFalse();

        await WaitingAsync(host, "default", 3);
        (await DueAsync()).Should().BeTrue();
        (await DueAsync("reports", "mail")).Should().BeFalse("no job waits in the queues with room");

        await PauseAsync(host, "default");
        (await DueAsync()).Should().BeFalse("the queue is paused");

        await WaitingAsync(host, "reports", 3);
        (await DueAsync()).Should().BeTrue("a later queue has a due job");
        await HoldAsync(host, "reports");
        (await DueAsync()).Should().BeFalse("the queue is held");

        // Every job of the queue has the key of one that runs, but the last.
        await WaitingAsync(host, "mail", 3, key: "busy");
        var running = await host.EnqueueAsync(new PlainJob(Tag()));
        await ClaimAsAsync(host, running.Id, store.WorkerId);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET job_key = {"busy"} WHERE id = {running.Id}");
        (await DueAsync()).Should().BeFalse("a job of the key runs");
        await WaitingAsync(host, "mail", 1, key: "free");
        (await DueAsync()).Should().BeTrue("a later job of the queue has another key");

        await host.ExecuteAsync($"UPDATE elarion_jobs SET due_on_utc = {DateTimeOffset.UtcNow.AddHours(1)} WHERE state = {"waiting"}");
        (await DueAsync("mail")).Should().BeFalse("nothing is due yet");
        await host.ExecuteAsync($"UPDATE elarion_job_queue_holds SET held_until = {DateTimeOffset.UtcNow.AddHours(-1)}");
        await WaitingAsync(host, "reports", 1);
        (await DueAsync()).Should().BeTrue("the hold is over");

        async Task<bool> DueAsync(params string[] room) {
            var (reasons, _) = await store.HasWorkAsync(Known(host), room.Length > 0 ? room : queues, [], DateTimeOffset.UtcNow, Ct);
            return reasons.HasFlag(ClaimReasons.Due);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheRead_CostsTheSame_HoweverManyJobsWait(bool keyed, bool closed) {
        Assert.SkipUnless(IsPostgreSql, "The estimate and the JIT compilation are PostgreSQL's.");
        // An estimate that grew with the waiting jobs passed jit_above_cost (100,000) at some 12,000 of them, and
        // PostgreSQL compiled the statement at every poll (30 to 250 ms). It charged about 4 to 8 per waiting job.
        const int waiting = 20_000;
        const double limit = 1_000;
        string[] queues = ["default", "reports", "mail"];
        var host = await HostAsync();
        var store = await StoreAsync(host);
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_jobs (id, name, queue, job_key, command, state, single_waiting, due_on_utc, attempt,
                                       failures, losses, cancel_requested, enqueued_on_utc)
             SELECT gen_random_uuid(), 'test.plain', ({SqlArray.Of(queues)})[1 + i % 3],
                    CASE WHEN {keyed} THEN 'key' || i END, {"{}"}, 'waiting', false, now() - make_interval(secs => i), 0,
                    0, 0, false, now()
             FROM generate_series(1, {waiting}) i
             """);
        if (closed) {
            await PauseAsync(host, "default");
            await HoldAsync(host, "reports");
        }

        await host.ExecuteAsync($"ANALYZE elarion_jobs");

        var plan = await PlanAsync(host, () => store.HasWorkAsync(Known(host), queues, [], DateTimeOffset.UtcNow, Ct));

        plan.Cost.Should().BeLessThan(limit, plan.Text);
        plan.Text.Should().NotContain("Seq Scan on elarion_jobs j", "the due jobs are read in the order of their index")
            .And.NotContain("JIT:");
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
            services.Configure<JobsOptions>(static options => {
                options.MaxConcurrentJobs = places;
                // A limit across nodes: such a claim is alone (ADR-0260) and may wait for its lock for a while.
                options.Queues["default"] = new JobQueueOptions { AcrossNodes = 100 };
            });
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
        // The read, the renewal (which takes the lock on PostgreSQL), the due jobs of the queues, the starts. On PostgreSQL
        // the claim for one queue is a batch, which begins its own transaction and looks for the jobs as it starts them.
        var queues = sent.Count(static text => text.Contains("SELECT j.id, j.job_key"));
        if (IsPostgreSql) queues.Should().Be(0);
        sent.Where(static text => text is not "BEGIN ISOLATION LEVEL READ COMMITTED")
            .TakeWhile(static text => !text.Contains("attempt = attempt + 1")).Should().HaveCount(2 + queues);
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

    private static async Task<ClaimReasons> ReasonsAsync(JobTestHost host, JobStoreWorker store, bool room = true, Guid? owned = null) {
        return (await store.HasWorkAsync(Known(host), room ? ["default"] : [], owned is { } id ? [id] : [], DateTimeOffset.UtcNow, Ct))
            .Reasons;
    }

    private static Task<ClaimResult> ClaimAsync(JobTestHost host, JobStoreWorker store, ClaimReasons reasons, Guid? owned = null,
        int? acrossNodes = null) {
        return store.ClaimAsync(Known(host), owned is { } id ? [id] : [], host.Services.GetRequiredService<JobCatalog>(),
            static () => new NodeRoom([new QueueRoom("default", 10)], 10), _ => acrossNodes, TimeProvider.System, Random.Shared.NextDouble,
            host.Services.GetRequiredService<IElarionJsonSerialization>().Options, HintedOnly, null, Ct, reasons);
    }

    // Jobs that wait in `queue`, due now.
    private static async Task WaitingAsync(JobTestHost host, string queue, int count, string? key = null) {
        for (var index = 0; index < count; index++) {
            var job = await host.EnqueueAsync(new PlainJob(Tag()));
            await host.ExecuteAsync($"UPDATE elarion_jobs SET queue = {queue}, job_key = {key} WHERE id = {job.Id}");
        }
    }

    private static Task PauseAsync(JobTestHost host, string queue) {
        return host.ExecuteAsync(
            $"INSERT INTO elarion_job_queue_pauses (queue, paused_on_utc) VALUES ({queue}, {DateTimeOffset.UtcNow})");
    }

    private static Task HoldAsync(JobTestHost host, string queue) {
        return host.ExecuteAsync(
            $"INSERT INTO elarion_job_queue_holds (queue, held_until) VALUES ({queue}, {DateTimeOffset.UtcNow.AddHours(1)})");
    }

    // PostgreSQL's plan for the one statement `work` sends, with its parameters.
    private static async Task<(double Cost, string Text)> PlanAsync(JobTestHost host, Func<Task> work) {
        await using var scope = host.CreateScope();
        var connection = await scope.Session.GetConnectionAsync(Ct);
        var sent = new Statements(DatabaseOf(connection));
        using (SqlCommandListeners.Add(sent)) await work();
        await using var explain = connection.CreateCommand();
        explain.CommandText = "EXPLAIN " + sent.Texts.Should().ContainSingle().Which;
        foreach (var parameter in sent.Parameters.Single()) explain.Parameters.Add(parameter);
        var lines = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct))
                lines.Add(reader.GetString(0));
        // The first line is the whole statement: "Result  (cost=<startup>..<total> rows=...".
        var cost = lines[0].Split("..")[1].Split(' ')[0];
        return (double.Parse(cost, CultureInfo.InvariantCulture), string.Join(Environment.NewLine, lines));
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

        // Copies: a parameter belongs to one command.
        public ConcurrentQueue<object[]> Parameters { get; } = new();

        public void OnCommand(DbCommand command) {
            if (command.Connection is not { } connection || DatabaseOf(connection) != database) return;

            Texts.Enqueue(command.CommandText);
            Parameters.Enqueue([.. command.Parameters.OfType<ICloneable>().Select(static parameter => parameter.Clone())]);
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
