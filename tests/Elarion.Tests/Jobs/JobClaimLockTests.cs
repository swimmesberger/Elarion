using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using AwesomeAssertions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Serialization;
using Elarion.Jobs;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// How a claim takes the store's lock on PostgreSQL (ADR-0260): shared when it only starts jobs that need no check across
/// nodes, exclusively otherwise, and what each may start beside the other. The jobs wait in queues no job of the tests
/// declares, so that no key belongs to them but the ones a test sets. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class JobClaimLockTests(PostgreSqlJobStoreFixture fixture)
    : JobStoreTestBase(fixture), IClassFixture<PostgreSqlJobStoreFixture> {
    private const string Plain = "plain";
    private const string Other = "other";
    private const string FromTheLast = "j.due_on_utc >=";

    private static readonly JobTimings Timings = TestTimings.Short with {
        RenewInterval = TimeSpan.FromHours(1), LeaseDuration = TimeSpan.FromHours(2)
    };

    [Theory]
    // Beside another shared claim: only what needs a check across nodes, or does more than start jobs, waits.
    [InlineData(true, "plain", false)]
    [InlineData(true, "two queues", false)]
    [InlineData(true, "keyed", true)]
    [InlineData(true, "across nodes", true)]
    [InlineData(true, "sweep", true)]
    // Beside one that is alone, or a pause: everything waits.
    [InlineData(false, "plain", true)]
    [InlineData(false, "two queues", true)]
    [InlineData(false, "keyed", true)]
    public async Task AClaim_WaitsForAnother_OnlyWhereOneOfThemMustBeAlone(bool otherIsShared, string claim, bool waits) {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        await WaitingAsync(host, Plain, 1, claim == "keyed" ? "key" : null);
        if (claim == "two queues") await WaitingAsync(host, Other, 1);
        if (claim == "sweep") await DeadWorkerAsync(host);

        await using var scope = Peer(host).CreateScope();
        await using var other = await scope.Get<ISqlDatabase>().BeginTransactionAsync(Ct);
        await TakeAsync(other, otherIsShared);

        var claiming = node.PollAsync(acrossNodes: claim == "across nodes" ? 100 : null);
        if (waits) {
            await Wait.UntilAsync(async () => await WaitingForTheLockAsync(host) == 1);
            claiming.IsCompleted.Should().BeFalse();
            await other.CommitAsync(Ct);
        }

        (await claiming.WaitAsync(TimeSpan.FromSeconds(20), Ct)).Claimed.Should().HaveCount(claim == "two queues" ? 2 : 1);
    }

    [Fact]
    public async Task AClaimForOneQueue_IsOneBatch_AndTheReadBeforeItNamesTheQueue() {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        var ids = await WaitingAsync(host, Plain, 3);

        var read = await node.ReadAsync();
        read.Reasons.Should().Be(ClaimReasons.Due);
        read.Due.Should().Equal(new DueQueue(Plain, Keyed: false));
        var sent = await StatementsAsync(host, () => node.ClaimAsync(read));

        sent.Select(static statement => statement.Text.TrimStart().Split(' ', 2)[0]).Should().Equal("BEGIN", "WITH", "UPDATE", "COMMIT");
        sent[0].Text.Should().Be("BEGIN ISOLATION LEVEL READ COMMITTED", "each statement needs a snapshot of its own");
        (await host.ValueAsync<long>(
                $"SELECT count(*) FROM elarion_jobs WHERE state = {"running"} AND worker_id = {node.WorkerId} AND attempt = 1 AND id IN {ids}"))
            .Should().Be(3);
        (await AdvisoryLocksAsync(host)).Should().Be(0, "the batch committed");
    }

    [Fact]
    public async Task ASharedClaim_StartsItsJobsInTheirOrder_AndNoMoreThanItHasRoomFor() {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        var ids = await WaitingAsync(host, Plain, 6);

        var first = await node.PollAsync(room: 4);
        var second = await node.PollAsync(room: 4);

        first.Claimed.Select(static job => job.Id).Should().Equal(ids.Take(4));
        second.Claimed.Select(static job => job.Id).Should().Equal(ids.Skip(4));
        first.Claimed.Should().OnlyContain(static job => job.Attempt == 1 && job.StartedOnUtc != null);
    }

    [Fact]
    public async Task ASharedClaim_PassesOverAJobWithAKey_AndTheNextClaimStartsIt() {
        // A key in a queue whose jobs have none, as a version of the application that declared one left it.
        var host = await HostAsync();
        var node = await NodeAsync(host);
        var before = await WaitingAsync(host, Plain, 1);
        var keyed = await WaitingAsync(host, Plain, 1, "key");
        var after = await WaitingAsync(host, Plain, 20);

        var first = await node.PollAsync(room: 2);
        var read = await node.ReadAsync();
        var second = await node.ClaimAsync(read, room: 2);

        first.Claimed.Select(static job => job.Id).Should().Equal([.. before, after[0]]);
        read.Due.Should().Equal(new DueQueue(Plain, Keyed: true));
        second.Claimed.Select(static job => job.Id).Should().Equal([.. keyed, after[1]]);
    }

    [Fact]
    public async Task APauseThatCommitsWhileAClaimWaits_KeepsItsJobsWaiting() {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        await WaitingAsync(host, Plain, 3);
        await using var scope = Peer(host).CreateScope();
        await using var pause = await scope.Get<ISqlDatabase>().BeginTransactionAsync(Ct);
        await TakeAsync(pause, shared: false);
        await pause.ExecuteAsync(
            $"INSERT INTO elarion_job_queue_pauses (queue, paused_on_utc) VALUES ({Plain}, {DateTimeOffset.UtcNow})", Ct);

        // The read before saw no pause, and the claim began before it committed.
        var claiming = node.PollAsync();
        await Wait.UntilAsync(async () => await WaitingForTheLockAsync(host) == 1);
        await pause.CommitAsync(Ct);

        var claim = await claiming;
        claim.Registered.Should().BeTrue();
        claim.Claimed.Should().BeEmpty();
    }

    [Fact]
    public async Task ASharedClaimOfAWorkerWhoseRowIsGone_StartsNothing() {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        var ids = await WaitingAsync(host, Plain, 1);
        await host.ExecuteAsync($"DELETE FROM elarion_job_workers WHERE id = {node.WorkerId}");

        var claim = await node.PollAsync();

        claim.Registered.Should().BeFalse();
        (await host.GetAsync(ids[0])).State.Should().Be(JobState.Waiting);
        (await AdvisoryLocksAsync(host)).Should().Be(0);
    }

    [Fact]
    public async Task ASharedClaimThatFails_StartsNothing_AndLeavesNoOpenTransactionBehind() {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        var ids = await WaitingAsync(host, Plain, 1);
        var read = await node.ReadAsync();
        await host.ExecuteAsync($"ALTER TABLE elarion_job_queue_holds RENAME TO elsewhere");

        var claim = async () => await node.ClaimAsync(read);
        // After the lock and the renewal, in the statement that looks for jobs.
        await claim.Should().ThrowAsync<DbException>();

        (await AdvisoryLocksAsync(host)).Should().Be(0);
        (await host.ValueAsync<long>(
                $"SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE {"idle in transaction%"}"))
            .Should().Be(0);
        await host.ExecuteAsync($"ALTER TABLE elsewhere RENAME TO elarion_job_queue_holds");
        (await node.PollAsync()).Claimed.Select(static job => job.Id).Should().Equal(ids);
    }

    [Fact]
    public async Task ManyNodes_WithSharedAndExclusiveClaimsBesideEachOther_StartEachJobOnce_AndOneJobPerKey() {
        var host = await HostAsync();
        var nodes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => NodeAsync(host)));
        // Jobs with a key among jobs without one, and a queue with a limit across nodes beside them.
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_jobs (id, name, queue, job_key, command, state, single_waiting, due_on_utc, attempt,
                                       failures, losses, cancel_requested, enqueued_on_utc)
             SELECT gen_random_uuid(), 'test.plain', CASE WHEN i % 4 = 0 THEN {Other} ELSE {Plain} END,
                    CASE WHEN i % 7 = 0 THEN 'key' || i % 3 END, {"{}"}, 'waiting', false,
                    now() - make_interval(secs => 1000 - i), 0, 0, 0, false, now()
             FROM generate_series(1, 400) i
             """);
        var started = new ConcurrentBag<Guid>();
        var problems = new ConcurrentQueue<string>();
        var otherRuns = 0;

        await Task.WhenAll(nodes.Select(async node => {
            while (started.Count < 400) {
                var claim = await node.PollAsync(room: 5, acrossNodes: null, acrossOther: 6);
                foreach (var job in claim.Claimed) {
                    started.Add(job.Id);
                    if (job.Attempt != 1) problems.Enqueue($"{job.Id} started twice");
                }

                var others = claim.Claimed.Count(static job => job.Queue == Other);
                if (Interlocked.Add(ref otherRuns, others) > 6) problems.Enqueue("more than the limit across nodes");
                if (claim.Claimed.Count == 0) {
                    await Task.Delay(1, Ct);
                    continue;
                }

                // Counted down first: until the ends are written the store still counts them.
                Interlocked.Add(ref otherRuns, -others);
                await host.ExecuteAsync(
                    $"UPDATE elarion_jobs SET state = {"succeeded"}, ended_on_utc = {DateTimeOffset.UtcNow} WHERE id IN {claim.Claimed.Select(static job => job.Id).ToList()}");
            }
        })).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        // Two running jobs of one key would have failed on the unique index over the keys that run.
        problems.Should().BeEmpty();
        started.Should().HaveCount(400).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ALookAfterASharedClaim_StartsWhereThatFoundWork_AndFindsAnEarlierJobWithinASecond() {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        await WaitingAsync(host, Plain, 40);
        (await node.PollAsync(room: 2)).Claimed.Should().HaveCount(2);

        var sent = await StatementsAsync(host, () => node.PollAsync(room: 2));
        // The read of the poll, and the claim.
        sent.Count(static statement => statement.Text.Contains(FromTheLast)).Should().Be(2);

        // An enqueue that committed late, with a due time before all others.
        var late = await WaitingAsync(host, Plain, 1);
        await host.ExecuteAsync($"UPDATE elarion_jobs SET due_on_utc = {DateTimeOffset.UtcNow.AddDays(-1)} WHERE id = {late[0]}");
        var polls = 0;
        await Wait.UntilAsync(async () => {
            polls++;
            await Task.Delay(100, Ct);
            return (await node.PollAsync(room: 1)).Claimed.Any(job => job.Id == late[0]);
        });
        polls.Should().BeLessThan(30, "a look from the beginning comes once a second");
    }

    [Fact]
    public async Task ALook_StartsFromTheBeginningAtOnce_WhenTheClaimRanOutOfJobs_OrNothingIsDueAfterIt() {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        await WaitingAsync(host, Plain, 1);
        (await node.PollAsync(room: 2)).Claimed.Should().ContainSingle();
        await AssertAnEarlierJobStartsAsync("the claim found fewer jobs than it had room for");

        await WaitingAsync(host, Plain, 2);
        (await node.PollAsync(room: 2)).Claimed.Should().HaveCount(2);
        await AssertAnEarlierJobStartsAsync("no job is due after the last claim's");

        async Task AssertAnEarlierJobStartsAsync(string because) {
            var early = await WaitingAsync(host, Plain, 1);
            await host.ExecuteAsync($"UPDATE elarion_jobs SET due_on_utc = {DateTimeOffset.UtcNow.AddDays(-1)} WHERE id = {early[0]}");
            (await node.PollAsync(room: 2)).Claimed.Select(static job => job.Id).Should().Equal(early, because);
        }
    }

    [Fact]
    public async Task AQueueWithKeys_IsAlwaysReadFromTheBeginning() {
        // A job passed over because its key ran is due earlier than the ones started after it.
        var host = await HostAsync();
        var node = await NodeAsync(host);
        await WaitingAsync(host, Plain, 1, "key");
        (await node.PollAsync(room: 1)).Claimed.Should().ContainSingle();
        await WaitingAsync(host, Plain, 1, "key");
        await WaitingAsync(host, Plain, 20);

        var sent = await StatementsAsync(host, async () => {
            await node.PollAsync(room: 1);
            await node.PollAsync(room: 1);
        });

        sent.Should().NotContain(static statement => statement.Text.Contains(FromTheLast));
        await host.ExecuteAsync($"UPDATE elarion_jobs SET state = {"succeeded"} WHERE state = {"running"}");
        (await node.PollAsync(room: 1)).Claimed.Should().ContainSingle().Which.JobKey.Should().Be("key");
    }

    [Fact]
    public async Task TheClaimForOneQueue_CostsTheSame_HoweverManyJobsWait() {
        var host = await HostAsync();
        var node = await NodeAsync(host);
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_jobs (id, name, queue, command, state, single_waiting, due_on_utc, attempt, failures, losses,
                                       cancel_requested, enqueued_on_utc)
             SELECT gen_random_uuid(), 'test.plain', {Plain}, {"{}"}, 'waiting', false, now() - make_interval(secs => i), 0, 0,
                    0, false, now()
             FROM generate_series(1, 20000) i
             """);
        await host.ExecuteAsync($"ANALYZE elarion_jobs");

        var claim = (await StatementsAsync(host, () => node.PollAsync())).Single(static statement => statement.Text.StartsWith("UPDATE elarion_jobs", StringComparison.Ordinal));

        await using var scope = host.CreateScope();
        await using var explain = (await scope.Session.GetConnectionAsync(Ct)).CreateCommand();
        explain.CommandText = "EXPLAIN " + claim.Text;
        foreach (var parameter in claim.Parameters) explain.Parameters.Add(parameter);
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct))
                plan.Add(reader.GetString(0));
        var text = string.Join(Environment.NewLine, plan);
        double.Parse(plan[0].Split("..")[1].Split(' ')[0], CultureInfo.InvariantCulture).Should().BeLessThan(1_000, text);
        text.Should().NotContain("Seq Scan on elarion_jobs").And.NotContain("JIT:");
    }

    // Jobs without a key, or with `key`, that wait in `queue`: due one after the other, and before now.
    private int _enqueued;

    private async Task<List<Guid>> WaitingAsync(JobTestHost host, string queue, int count, string? key = null) {
        var ids = new List<Guid>();
        for (var index = 0; index < count; index++) {
            var job = await host.EnqueueAsync(new PlainJob(Tag()));
            var due = DateTimeOffset.UtcNow.AddHours(-1).AddSeconds(_enqueued++);
            await host.ExecuteAsync($"UPDATE elarion_jobs SET queue = {queue}, job_key = {key}, due_on_utc = {due} WHERE id = {job.Id}");
            ids.Add(job.Id);
        }

        return ids;
    }

    private static Task TakeAsync(ISqlTransaction tx, bool shared) {
        var function = shared
            ? SqlStatement.Verbatim("pg_advisory_xact_lock_shared")
            : SqlStatement.Verbatim("pg_advisory_xact_lock");
        return tx.ExecuteAsync($"SELECT {function}(hashtextextended({JobTables.Default.ClaimLock}, 0))", Ct);
    }

    private static Task<long> WaitingForTheLockAsync(JobTestHost host) {
        return host.ValueAsync<long>(
            $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
    }

    private static Task<long> AdvisoryLocksAsync(JobTestHost host) {
        return host.ValueAsync<long>(
            $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
    }

    private static async Task<List<(string Text, object[] Parameters)>> StatementsAsync(JobTestHost host, Func<Task> work) {
        string database;
        await using (var scope = host.CreateScope()) database = DatabaseOf(await scope.Session.GetConnectionAsync(Ct));
        var sent = new Statements(database);
        using (SqlCommandListeners.Add(sent)) await work();
        return [.. sent.Sent];
    }

    private sealed class Statements(string database) : ISqlCommandListener {
        public ConcurrentQueue<(string Text, object[] Parameters)> Sent { get; } = new();

        public void OnCommand(DbCommand command) {
            if (command.Connection is not { } connection || DatabaseOf(connection) != database) return;

            // Copies: a parameter belongs to one command.
            Sent.Enqueue((command.CommandText,
                [.. command.Parameters.OfType<ICloneable>().Select(static parameter => parameter.Clone())]));
        }
    }

    private static async Task<Node> NodeAsync(JobTestHost host) {
        await using var scope = host.CreateScope();
        var provider = await JobStatements.ProviderOfAsync(scope.Get<ISqlSession>(), Ct);
        var store = new JobStoreWorker("", scope.Get<IServiceScopeFactory>(), provider);
        await store.RegisterAsync(Timings, Ct);
        return new Node(host, store);
    }

    // A worker of its own, driven by the test: the read of a poll, and the claim it asks for.
    private sealed class Node(JobTestHost host, JobStoreWorker store) {
        private static readonly string[] Queues = [Plain, Other];
        private readonly HashSet<Guid> _owned = [];

        public Guid WorkerId => store.WorkerId;

        private JobCatalog Catalog => host.Services.GetRequiredService<JobCatalog>();

        private string[] Known => [.. Catalog.All.SelectMany(static job => job.Aliases.Prepend(job.Name))];

        public Task<PollRead> ReadAsync() {
            return store.HasWorkAsync(Known, Queues, _owned, DateTimeOffset.UtcNow, Ct);
        }

        public async Task<ClaimResult> ClaimAsync(PollRead read, int room = 10, int? acrossNodes = null, int? acrossOther = null) {
            var claim = await store.ClaimAsync(Known, _owned, Catalog,
                () => new NodeRoom([.. Queues.Select(queue => new QueueRoom(queue, room))], room),
                queue => queue == Other ? acrossOther ?? acrossNodes : acrossNodes, TimeProvider.System, Random.Shared.NextDouble,
                host.Services.GetRequiredService<IElarionJsonSerialization>().Options, Timings, null, Ct, read.Reasons, read.Due);
            foreach (var job in claim.Claimed) _owned.Add(job.Id);
            return claim;
        }

        public async Task<ClaimResult> PollAsync(int room = 10, int? acrossNodes = null, int? acrossOther = null) {
            return await ClaimAsync(await ReadAsync(), room, acrossNodes, acrossOther);
        }
    }
}
