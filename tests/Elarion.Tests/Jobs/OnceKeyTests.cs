using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Enqueue once (spec 0073, FR-001 to FR-004, FR-014): a once-key adds at most one job per job, tenant and key, also
/// under concurrent enqueues, across the waiting rules and a rename, for as long as the store keeps the job.
/// </summary>
public abstract class OnceKeyTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0073_FR002_ACommandThatRunsTwice_AddsOneJob_AndTheSecondEnqueueAnswersItsId(StoreHost kind) {
        var host = await HostAsync(kind);
        var key = Tag();

        var first = await EnqueueInUnitAsync(host, new PlainJob("first"), Once(key));
        var second = await EnqueueInUnitAsync(host, new PlainJob("second"), Once(key) with { DueAt = DateTimeOffset.UtcNow.AddDays(1) });

        first.Outcome.Should().Be(EnqueueOutcome.Created);
        second.Should().Be(new EnqueuedJob { Id = first.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        (await JobCountAsync(host)).Should().Be(1);
        (await CommandOfAsync(host, first.Id)).Should().Contain("\"first\"");
        (await host.GetAsync(first.Id)).DueAt.Should().BeBefore(DateTimeOffset.UtcNow.AddHours(1));
    }

    [Fact]
    public async Task Spec0073_FR001_AnEnqueueOutsideAUnitOfWork_IsOnceAsWell() {
        var host = await HostAsync();
        var key = Tag();

        var first = await host.EnqueueAsync(new PlainJob("first"), Once(key));
        var second = await host.EnqueueAsync(new PlainJob("second"), Once(key));

        second.Should().Be(new EnqueuedJob { Id = first.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        (await JobCountAsync(host)).Should().Be(1);
        // One row per name of the job: test.plain and its former name.
        (await OnceRowsAsync(host)).Should().Be(2);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("succeeded")]
    public async Task Spec0073_FR001_AKeyWhoseJobEnded_AddsNoJob(string ended) {
        var host = await HostAsync();
        var key = Tag();
        var first = await host.EnqueueAsync(new PlainJob(Tag()), Once(key));
        if (ended == "cancelled") {
            await using var scope = host.CreateScope();
            (await scope.Get<IJobs>().CancelAsync(first.Id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
        }
        else {
            await host.ExecuteAsync(
                $"UPDATE elarion_jobs SET state = {"succeeded"}, ended_on_utc = {DateTimeOffset.UtcNow} WHERE id = {first.Id}");
        }

        var again = await host.EnqueueAsync(new PlainJob(Tag()), Once(key));

        again.Should().Be(new EnqueuedJob { Id = first.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        (await JobCountAsync(host)).Should().Be(1);
    }

    // Twenty enqueues of one key at the same moment on three nodes, each in a transaction of its own: one job.
    [Theory]
    [InlineData("add")]
    [InlineData("keep")]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0073_FR001_TwentyEnqueuesOfOneKeyAtOnce_OnThreeNodes_AddOneJob(string rule) {
        const int count = 20;
        var host = await HostAsync();
        var key = Tag();
        var jobKey = Tag();
        var peers = new[] { host, Peer(host), Peer(host) };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var enqueues = Enumerable.Range(0, count).Select(index => Task.Run(async () => {
            await start.Task;
            return await EnqueueRuleAsync(peers[index % peers.Length], rule, $"e{index}", jobKey, Once(key));
        }, Ct)).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(enqueues);

        (await JobCountAsync(host)).Should().Be(1);
        results.Select(static r => r.Id).Distinct().Should().ContainSingle();
        results.Count(static r => r.Outcome == EnqueueOutcome.Created).Should().Be(1);
        results.Count(static r => r.Outcome == EnqueueOutcome.AlreadyEnqueued).Should().Be(count - 1);
        if (rule == "merge")
            (await CommandOfAsync(host, results[0].Id)).Should().Contain("item").And.NotContain("\",\"item");
    }

    // FR-002 and FR-003 for each rule: the first enqueue of the key creates or is kept for, replaces or merges into a job
    // that already waited; the repeated one changes nothing of that job.
    [Theory]
    [InlineData("keep", EnqueueOutcome.Kept)]
    [InlineData("replace", EnqueueOutcome.Replaced)]
    [InlineData("merge", EnqueueOutcome.Merged)]
    public async Task Spec0073_FR003_AKeyWhoseEnqueueWentIntoAJobThatWaited_NamesThatJob_AndARepeatChangesNothing(
        string rule, EnqueueOutcome outcome) {
        var host = await HostAsync();
        var key = Tag();
        var jobKey = Tag();
        var waiting = await EnqueueRuleAsync(host, rule, "waited", jobKey, new JobOptions { DueAt = DateTimeOffset.UtcNow.AddHours(1) });

        var first = await EnqueueRuleAsync(host, rule, "first", jobKey,
            Once(key) with { DueAt = DateTimeOffset.UtcNow.AddHours(2) });
        var before = (await host.GetAsync(waiting.Id), await CommandOfAsync(host, waiting.Id));
        var repeated = await EnqueueRuleAsync(host, rule, "repeated", jobKey,
            Once(key) with { DueAt = DateTimeOffset.UtcNow.AddHours(3) });

        first.Should().Be(new EnqueuedJob { Id = waiting.Id, Outcome = outcome });
        repeated.Should().Be(new EnqueuedJob { Id = waiting.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        (await host.GetAsync(waiting.Id), await CommandOfAsync(host, waiting.Id)).Should().Be(before);
        (await CommandOfAsync(host, waiting.Id)).Should().NotContain("repeated");
        (await JobCountAsync(host)).Should().Be(1);
        (await host.ValueAsync<Guid>($"SELECT job_id FROM elarion_job_once WHERE once_key = {key}")).Should().Be(waiting.Id);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("keep")]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0073_FR002_EachRule_AnswersAlreadyEnqueued_ForARepeatedKey(string rule) {
        var host = await HostAsync();
        var key = Tag();

        var first = await EnqueueRuleAsync(host, rule, "first", Tag(), Once(key));
        // Another key of the job: without the once-key the rule would keep, replace or merge into the first.
        var repeated = await EnqueueRuleAsync(host, rule, "repeated", Tag(), Once(key));

        first.Outcome.Should().Be(EnqueueOutcome.Created);
        repeated.Should().Be(new EnqueuedJob { Id = first.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        (await JobCountAsync(host)).Should().Be(1);
    }

    // The spec's scenario of a merge into a job that runs in 30 days: the key comes again after 31 days, when the
    // retention of other jobs has long deleted them and their keys, and still adds no job.
    [Fact]
    public async Task Spec0073_FR001_AKeyMergedIntoAJobThatRunsAfterTheRetention_OfOthers_StillAddsNoJob() {
        var host = await HostAsync();
        var key = Tag();
        var otherKey = Tag();
        var jobKey = Tag();
        var inThirtyDays = DateTimeOffset.UtcNow.AddDays(30);
        var waiting = await host.EnqueueAsync(new MergeJob("waited", jobKey, ["a"]), new JobOptions { DueAt = inThirtyDays });
        var merged = await host.EnqueueAsync(new MergeJob("merged", jobKey, ["b"]), Once(key) with { DueAt = inThirtyDays });
        var other = await host.EnqueueAsync(new PlainJob(Tag()), Once(otherKey));
        await using (var scope = host.CreateScope())
            await scope.Get<IJobs>().CancelAsync(other.Id, Ct);

        var purged = await PurgeAsync(host, DateTimeOffset.UtcNow.AddDays(31));
        var again = await host.EnqueueAsync(new MergeJob("again", jobKey, ["c"]), Once(key) with { DueAt = inThirtyDays });
        var otherAgain = await host.EnqueueAsync(new PlainJob(Tag()), Once(otherKey));

        merged.Should().Be(new EnqueuedJob { Id = waiting.Id, Outcome = EnqueueOutcome.Merged });
        purged.Should().Be(1);
        again.Should().Be(new EnqueuedJob { Id = waiting.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        System.Text.Json.JsonSerializer.Deserialize(await CommandOfAsync(host, waiting.Id), TestJobsJsonContext.Default.MergeJob)!
            .Items.Should().Equal("a", "b");
        // The ended job was purged with its key, so the key was free again.
        otherAgain.Outcome.Should().Be(EnqueueOutcome.Created);
        otherAgain.Id.Should().NotBe(other.Id);
    }

    [Fact]
    public async Task Spec0073_FR001_ThePurge_DeletesTheKeysWithTheirJobs() {
        var host = await HostAsync();
        var ended = await host.EnqueueAsync(new PlainJob(Tag()), Once(Tag()));
        var kept = await host.EnqueueAsync(new PlainJob(Tag()), Once(Tag()));
        await using (var scope = host.CreateScope())
            await scope.Get<IJobs>().CancelAsync(ended.Id, Ct);

        (await PurgeAsync(host, DateTimeOffset.UtcNow.AddDays(8))).Should().Be(1);

        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_once WHERE job_id = {ended.Id}")).Should().Be(0);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_once WHERE job_id = {kept.Id}")).Should().Be(2);
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0073_FR004_AnEnqueueThatRolledBack_LeavesTheKeyFree(StoreHost kind) {
        var host = await HostAsync(kind);
        var key = Tag();
        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            (await scope.Get<IJobs>().EnqueueAsync(new PlainJob("rolled-back"), Once(key), Ct)).Outcome
                .Should().Be(EnqueueOutcome.Created);
            await unit.RollbackAsync(Ct);
        }

        var again = await EnqueueInUnitAsync(host, new PlainJob("again"), Once(key));

        again.Outcome.Should().Be(EnqueueOutcome.Created);
        (await JobCountAsync(host)).Should().Be(1);
        (await host.ValueAsync<Guid>($"SELECT DISTINCT job_id FROM elarion_job_once WHERE once_key = {key}"))
            .Should().Be(again.Id);
    }

    [Fact]
    public async Task Spec0073_FR001_TwoJobsOfDifferentNames_WithTheSameKey_AreTwo() {
        var host = await HostAsync();
        var key = Tag();

        var plain = await host.EnqueueAsync(new PlainJob(Tag()), Once(key));
        var report = await host.EnqueueAsync(new ReportJob(Tag()), Once(key));

        plain.Outcome.Should().Be(EnqueueOutcome.Created);
        report.Outcome.Should().Be(EnqueueOutcome.Created);
        report.Id.Should().NotBe(plain.Id);
    }

    [Fact]
    public async Task Spec0073_FR001_TheSameKeyInTwoTenants_AddsAJobInEach() {
        var host = await TenantHostAsync();
        var key = Tag();

        var acme = await EnqueueInAsync(host, "acme", new PlainJob(Tag()), Once(key));
        var globex = await EnqueueInAsync(host, "globex", new PlainJob(Tag()), Once(key));
        var none = await host.EnqueueAsync(new PlainJob(Tag()), Once(key));
        var acmeAgain = await EnqueueInAsync(host, "acme", new PlainJob(Tag()), Once(key));

        new[] { acme, globex, none }.Should().AllSatisfy(static job => job.Outcome.Should().Be(EnqueueOutcome.Created));
        new[] { acme.Id, globex.Id, none.Id }.Distinct().Should().HaveCount(3);
        acmeAgain.Should().Be(new EnqueuedJob { Id = acme.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        (await JobCountAsync(host)).Should().Be(3);
    }

    // A deployment that renamed the job: an old node knows only the former name and writes the key for it, a new node
    // writes it for both names; whichever comes first, the other finds the key on the former name.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0073_FR003_AnOldAndANewNode_EnqueueOneKeyOnce_AcrossARename(bool oldFirst) {
        var host = await HostAsync();
        var old = OldNode(host);
        var key = Tag();

        var first = await (oldFirst ? old : host).EnqueueAsync(new PlainJob("first"), Once(key));
        var second = await (oldFirst ? host : old).EnqueueAsync(new PlainJob("second"), Once(key));

        second.Should().Be(new EnqueuedJob { Id = first.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        (await JobCountAsync(host)).Should().Be(1);
        (await host.GetAsync(first.Id)).Name.Should().Be(oldFirst ? "test.plain-former" : "test.plain");
        // Every key row the second enqueue added points to the first one's job.
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_once WHERE job_id <> {first.Id}")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0073_FR003_OldAndNewNodesAtOnce_AddOneJob() {
        const int count = 20;
        var host = await HostAsync();
        var nodes = new[] { host, OldNode(host), Peer(host), OldNode(host) };
        var key = Tag();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var enqueues = Enumerable.Range(0, count).Select(index => Task.Run(async () => {
            await start.Task;
            return await nodes[index % nodes.Length].EnqueueAsync(new PlainJob($"e{index}"), Once(key));
        }, Ct)).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(enqueues);

        (await JobCountAsync(host)).Should().Be(1);
        results.Select(static r => r.Id).Distinct().Should().ContainSingle();
        results.Count(static r => r.Outcome == EnqueueOutcome.Created).Should().Be(1);
    }

    [Fact]
    public async Task Spec0073_FR001_AnEmptyOnceKey_IsRefused() {
        var host = await HostAsync();

        var enqueue = () => host.EnqueueAsync(new PlainJob(Tag()), new JobOptions { OnceKey = "" });

        (await enqueue.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("options");
        (await JobCountAsync(host)).Should().Be(0);
    }

    // An enqueue without a once-key sends the statements it sent before the once-key existed: one for Add, Keep and
    // Replace, two for the first Merge. A new once-key adds one; a repeated one is a single statement on PostgreSQL,
    // which reads the key in the statement that tries to write it, and two on SQLite, and writes no job.
    [Fact]
    public async Task Spec0073_FR001_TheStatementsOfAnEnqueue_WithoutAndWithAOnceKey() {
        var host = await HostAsync();

        (await StatementsOfAsync(host, jobs => jobs.EnqueueAsync(new PlainJob(Tag()), Ct))).Should().Be(1);
        (await StatementsOfAsync(host, jobs => jobs.EnqueueAsync(new KeepJob(Tag(), Tag()), Ct))).Should().Be(1);
        (await StatementsOfAsync(host, jobs => jobs.EnqueueAsync(new ReplaceJob(Tag(), Tag()), Ct))).Should().Be(1);
        (await StatementsOfAsync(host, jobs => jobs.EnqueueAsync(new MergeJob(Tag(), Tag(), []), Ct))).Should().Be(2);

        var key = Tag();
        (await StatementsOfAsync(host, jobs => jobs.EnqueueAsync(new PlainJob(Tag()), Once(key), Ct))).Should().Be(2);
        (await StatementsOfAsync(host, jobs => jobs.EnqueueAsync(new PlainJob(Tag()), Once(key), Ct)))
            .Should().Be(IsPostgreSql ? 1 : 2);
    }

    private static JobOptions Once(string key) {
        return new JobOptions { OnceKey = key };
    }

    private static Task<EnqueuedJob> EnqueueRuleAsync(JobTestHost host, string rule, string tag, string jobKey,
        JobOptions options) {
        return rule switch {
            "add" => host.EnqueueAsync(new PlainJob(tag), options),
            "keep" => host.EnqueueAsync(new KeepJob(tag, jobKey), options),
            "replace" => host.EnqueueAsync(new ReplaceJob(tag, jobKey), options),
            _ => host.EnqueueAsync(new MergeJob(tag, jobKey, ["item" + tag]), options)
        };
    }

    private static async Task<EnqueuedJob> EnqueueInUnitAsync<TCommand>(JobTestHost host, TCommand command,
        JobOptions options) where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
        var enqueued = await scope.Get<IJobs>().EnqueueAsync(command, options, Ct);
        await unit.CommitAsync(Ct);
        return enqueued;
    }

    // A node of the version before the rename of test.plain: it knows the job only by its former name.
    private JobTestHost OldNode(JobTestHost host) {
        return Peer(host, static services => {
            var current = services.Single(static d => !d.IsKeyedService
                                                     && d.ImplementationInstance is JobDescriptor { CommandType: var type }
                                                     && type == typeof(PlainJob));
            services.Remove(current);
            services.AddSingleton(((JobDescriptor)current.ImplementationInstance!) with {
                Name = "test.plain-former", Aliases = []
            });
        });
    }

    private static Task<long> JobCountAsync(JobTestHost host) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs");
    }

    private static Task<long> OnceRowsAsync(JobTestHost host) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_once");
    }

    private static Task<string> CommandOfAsync(JobTestHost host, Guid id) {
        return host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {id}");
    }

    private static async Task<int> PurgeAsync(JobTestHost host, DateTimeOffset now) {
        await using var scope = host.CreateScope();
        var provider = await Elarion.Jobs.JobStatements.ProviderOfAsync(scope.Get<ISqlSession>(), Ct);
        var store = new Elarion.Jobs.JobStoreWorker("", scope.Get<IServiceScopeFactory>(), provider);
        return await store.PurgeAsync(now, TimeSpan.FromDays(7), TimeSpan.FromDays(90), Ct);
    }

    // The statements one enqueue sends, counted on the connection of the unit of work it runs in.
    private static async Task<int> StatementsOfAsync(JobTestHost host, Func<IJobs, ValueTask<EnqueuedJob>> enqueue) {
        await using var scope = host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
        var connection = await scope.Session.GetConnectionAsync(Ct);
        var counter = new StatementCounter(connection);
        using (SqlCommandListeners.Add(counter))
            await enqueue(scope.Get<IJobs>());
        await unit.CommitAsync(Ct);
        return counter.Count;
    }

    private sealed class StatementCounter(DbConnection connection) : ISqlCommandListener {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void OnCommand(DbCommand command) {
            if (ReferenceEquals(command.Connection, connection)) Interlocked.Increment(ref _count);
        }
    }
}

/// <summary>Enqueue once on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOnceKeyTests(PostgreSqlJobStoreFixture fixture)
    : OnceKeyTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Enqueue once on SQLite.</summary>
public sealed class SqliteOnceKeyTests(SqliteJobStoreFixture fixture)
    : OnceKeyTests(fixture), IClassFixture<SqliteJobStoreFixture>;
