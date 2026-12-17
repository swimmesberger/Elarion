using AwesomeAssertions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Enqueueing (spec 0068, FR-001, FR-006, FR-010 to FR-016, FR-018): in and outside a unit of work, with a due time or
/// a delay, and the rules for a waiting job of the same name and key, also under concurrent enqueues.
/// </summary>
public abstract class JobEnqueueTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR010_AJobEnqueuedInAUnitOfWork_IsVisibleWhenItCommits_AndRunsAndFindsTheCommandsData(StoreHost kind) {
        var host = await RunningHostAsync(kind);
        var tag = Tag();
        var seen = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            seen.TrySetResult(await host.CountBusinessRowsAsync(tag + "-invoice"));
            return Elarion.Abstractions.Result.Success();
        });

        EnqueuedJob job;
        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.WriteBusinessRowAsync(tag + "-invoice", Ct);
            job = await scope.Get<IJobs>().EnqueueAsync(new PlainJob(tag), Ct);
            job.Outcome.Should().Be(EnqueueOutcome.Created);

            // Not committed: another node does not see it, and no worker starts it. (On SQLite the open transaction
            // holds the write lock, so the worker's claims wait for it.)
            (await Peer(host).GetAsync(job.Id)).Should().BeNull();
            if (IsPostgreSql) {
                var claims = host.Worker.Polls;
                await Wait.UntilAsync(() => host.Worker.Polls > claims + 3);
            }

            Script.CallsOf(tag).Should().BeEmpty();

            await unit.CommitAsync(Ct);
        }

        (await seen.Task.WaitAsync(Wait.Default, Ct)).Should().Be(1);
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR010_AJobEnqueuedInAUnitOfWorkThatRollsBack_DoesNotExist(StoreHost kind) {
        var host = await HostAsync(kind);
        var tag = Tag();
        Guid id;
        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            id = (await scope.Get<IJobs>().EnqueueAsync(new PlainJob(tag), Ct)).Id;
            await unit.RollbackAsync(Ct);
        }

        (await host.GetAsync(id)).Should().BeNull();
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_FR011_AJobEnqueuedOutsideAUnitOfWork_IsStoredWhenTheCallReturns() {
        var host = await HostAsync();
        var job = await host.EnqueueAsync(new PlainJob(Tag()));

        var stored = await Peer(host).GetAsync(job.Id);

        stored.State.Should().Be(JobState.Waiting);
        stored.Name.Should().Be("test.plain");
        stored.Attempts.Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_FR012_AnEnqueue_TakesADueTimeOrADelay_ButNotBoth() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var host = await HostAsync(configure: services => services.AddSingleton<TimeProvider>(clock));
        var friday = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);

        var due = await host.EnqueueAsync(new PlainJob(Tag()), new JobOptions { DueAt = friday });
        var delayed = await host.EnqueueAsync(new PlainJob(Tag()), new JobOptions { Delay = TimeSpan.FromMinutes(5) });
        var both = async () => await host.EnqueueAsync(new PlainJob(Tag()),
            new JobOptions { DueAt = friday, Delay = TimeSpan.FromMinutes(5) });

        (await host.GetAsync(due.Id)).DueAt.Should().Be(friday);
        (await host.GetAsync(delayed.Id)).DueAt.Should().Be(clock.GetUtcNow().AddMinutes(5));
        await both.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Spec0068_FR018_AJobEnqueuedForFriday_RunsWhenFridayComes_AndNotBefore() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var host = await RunningHostAsync(configure: services => services.AddSingleton<TimeProvider>(clock));
        var tag = Tag();
        var friday = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        var job = await host.EnqueueAsync(new PlainJob(tag), new JobOptions { DueAt = friday });

        clock.SetUtcNow(friday.AddSeconds(-1));
        var claims = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > claims + 3);
        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Waiting);

        clock.SetUtcNow(friday);
        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.StartedAt.Should().Be(friday);
    }

    [Fact]
    public async Task Spec0068_FR006_AnEnqueueOfACommandNoJobTakes_ThrowsNamingTheCommand() {
        var host = await HostAsync();

        var act = async () => await host.EnqueueAsync(new UnknownJob(Tag()));

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(nameof(UnknownJob));
    }

    [Fact]
    public async Task Spec0068_FR013_AnEnqueue_AnswersTheIdAndWhetherItCreatedKeptReplacedOrMerged() {
        var host = await HostAsync();
        var key = Tag();

        var created = await host.EnqueueAsync(new KeepJob(Tag(), key));
        var kept = await host.EnqueueAsync(new KeepJob(Tag(), key));
        var replaceFirst = await host.EnqueueAsync(new ReplaceJob(Tag(), key));
        var replaced = await host.EnqueueAsync(new ReplaceJob(Tag(), key));
        var mergeFirst = await host.EnqueueAsync(new MergeJob(Tag(), key, ["a"]));
        var merged = await host.EnqueueAsync(new MergeJob(Tag(), key, ["b"]));
        var added = await host.EnqueueAsync(new PlainJob(Tag()));

        created.Outcome.Should().Be(EnqueueOutcome.Created);
        kept.Should().Be(new EnqueuedJob { Id = created.Id, Outcome = EnqueueOutcome.Kept });
        replaceFirst.Outcome.Should().Be(EnqueueOutcome.Created);
        replaced.Should().Be(new EnqueuedJob { Id = replaceFirst.Id, Outcome = EnqueueOutcome.Replaced });
        mergeFirst.Outcome.Should().Be(EnqueueOutcome.Created);
        merged.Should().Be(new EnqueuedJob { Id = mergeFirst.Id, Outcome = EnqueueOutcome.Merged });
        added.Outcome.Should().Be(EnqueueOutcome.Created);
        (await host.GetAsync(created.Id)).Key.Should().Be("keep:" + key);
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("single")]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0068_FR014_ConcurrentEnqueues_LeaveOneWaitingJobPerNameAndKey(string rule) {
        const int count = 24;
        var host = await HostAsync();
        var key = Tag();
        var peers = new[] { host, Peer(host), Peer(host) };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var enqueues = Enumerable.Range(0, count).Select(index => Task.Run(async () => {
            await start.Task;
            var node = peers[index % peers.Length];
            return rule switch {
                "keep" => await node.EnqueueAsync(new KeepJob($"k{index}", key)),
                "single" => await node.EnqueueAsync(new SingleJob($"s{index}")),
                "replace" => await node.EnqueueAsync(new ReplaceJob($"r{index}", key)),
                _ => await node.EnqueueAsync(new MergeJob($"m{index}", key, [$"item{index}"]))
            };
        }, Ct)).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(enqueues);

        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"waiting"}")).Should().Be(1);
        results.Select(static r => r.Id).Distinct().Should().ContainSingle();
        results.Count(static r => r.Outcome == EnqueueOutcome.Created).Should().Be(1);
        var expected = rule switch {
            "keep" or "single" => EnqueueOutcome.Kept,
            "replace" => EnqueueOutcome.Replaced,
            _ => EnqueueOutcome.Merged
        };
        results.Count(r => r.Outcome == expected).Should().Be(count - 1);
        if (rule == "merge") {
            var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE state = {"waiting"}");
            var stored = System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.MergeJob)!;
            stored.Items.Should().BeEquivalentTo(Enumerable.Range(0, count).Select(static i => $"item{i}"));
        }
    }

    [Fact]
    public async Task Spec0068_FR014_TheRuleHoldsPerKey_AndAJobOfAnotherKeyWaitsBesideIt() {
        var host = await HostAsync();

        var first = await host.EnqueueAsync(new KeepJob(Tag(), "42"));
        var other = await host.EnqueueAsync(new KeepJob(Tag(), "43"));

        other.Outcome.Should().Be(EnqueueOutcome.Created);
        other.Id.Should().NotBe(first.Id);
    }

    [Fact]
    public async Task Spec0068_FR015_Keep_KeepsTheWaitingCommand_AndTheEarlierDueTime() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var host = await HostAsync(configure: services => services.AddSingleton<TimeProvider>(clock));
        var key = Tag();
        var first = await host.EnqueueAsync(new KeepJob("first", key), new JobOptions { Delay = TimeSpan.FromHours(1) });

        await host.EnqueueAsync(new KeepJob("earlier", key), new JobOptions { Delay = TimeSpan.FromMinutes(10) });
        await host.EnqueueAsync(new KeepJob("later", key), new JobOptions { Delay = TimeSpan.FromHours(2) });

        (await host.GetAsync(first.Id)).DueAt.Should().Be(clock.GetUtcNow().AddMinutes(10));
        var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {first.Id}");
        command.Should().Contain("\"first\"");
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0068_FR016_ReplaceAndMerge_GiveTheNewerDueTime_AndAFreshNumberOfAttempts(string rule) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var host = await HostAsync(configure: services => services.AddSingleton<TimeProvider>(clock));
        var key = Tag();
        var first = rule == "replace"
            ? await host.EnqueueAsync(new ReplaceJob("first", key), new JobOptions { Delay = TimeSpan.FromMinutes(10) })
            : await host.EnqueueAsync(new MergeJob("first", key, ["a"]), new JobOptions { Delay = TimeSpan.FromMinutes(10) });
        // The waiting job had failed twice already.
        await host.ExecuteAsync($"UPDATE elarion_jobs SET failures = 2, losses = 1 WHERE id = {first.Id}");

        var later = new JobOptions { Delay = TimeSpan.FromHours(2) };
        var second = rule == "replace"
            ? await host.EnqueueAsync(new ReplaceJob("second", key), later)
            : await host.EnqueueAsync(new MergeJob("second", key, ["b"]), later);

        second.Id.Should().Be(first.Id);
        (await host.GetAsync(first.Id)).DueAt.Should().Be(clock.GetUtcNow().AddHours(2));
        (await FailuresAsync(host, first.Id)).Should().Be(0);
        (await LossesAsync(host, first.Id)).Should().Be(0);
        var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {first.Id}");
        command.Should().Contain("\"second\"");
        if (rule == "merge") command.Should().Contain("\"a\"").And.Contain("\"b\"");
    }

    [Fact]
    public async Task Spec0068_FR014_AJobThatRuns_DoesNotCountAsWaiting_SoANewOneWaitsBesideIt() {
        var host = await RunningHostAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Elarion.Abstractions.Result.Success();
        });
        var running = await host.EnqueueAsync(new KeepJob(tag, key));
        await host.WaitForStateAsync(running.Id, JobState.Running);

        var next = await host.EnqueueAsync(new KeepJob(Tag(), key));

        next.Outcome.Should().Be(EnqueueOutcome.Created);
        next.Id.Should().NotBe(running.Id);
    }

    // FR-014 per tenant: tenants that share one database never meet under a WhenWaiting rule.
    [Fact]
    public async Task Spec0068_FR017_TwoTenantsOfOneDatabase_DoNotReplaceEachOthersWaitingJob() {
        var host = await TenantHostAsync();
        var acmeTag = Tag();
        var globexTag = Tag();

        var acme = await EnqueueInAsync(host, "acme", new ReplaceJob(acmeTag, "1"));
        var globex = await EnqueueInAsync(host, "globex", new ReplaceJob(globexTag, "1"));

        globex.Outcome.Should().Be(EnqueueOutcome.Created);
        globex.Id.Should().NotBe(acme.Id);
        (await host.ValueAsync<string>($"SELECT tenant_id FROM elarion_jobs WHERE command LIKE {"%" + globexTag + "%"}"))
            .Should().Be("globex");
    }

    [Fact]
    public async Task Spec0068_FR014_TwoTenantsOfOneDatabase_DoNotKeepEachOthersWaitingJob_AndEachKeepsItsOwn() {
        var host = await TenantHostAsync();
        var key = Tag();

        var acme = await EnqueueInAsync(host, "acme", new KeepJob(Tag(), key));
        var globex = await EnqueueInAsync(host, "globex", new KeepJob(Tag(), key));
        var acmeAgain = await EnqueueInAsync(host, "acme", new KeepJob(Tag(), key));

        globex.Outcome.Should().Be(EnqueueOutcome.Created);
        globex.Id.Should().NotBe(acme.Id);
        acmeAgain.Outcome.Should().Be(EnqueueOutcome.Kept);
        acmeAgain.Id.Should().Be(acme.Id);
    }

    [Fact]
    public async Task Spec0068_FR014_TwoTenantsOfOneDatabase_DoNotMergeIntoEachOthersWaitingJob_AndEachMergesIntoItsOwn() {
        var host = await TenantHostAsync();
        var key = Tag();

        var acme = await EnqueueInAsync(host, "acme", new MergeJob(Tag(), key, ["a"]));
        var globex = await EnqueueInAsync(host, "globex", new MergeJob(Tag(), key, ["g"]));
        var acmeAgain = await EnqueueInAsync(host, "acme", new MergeJob(Tag(), key, ["b"]));

        globex.Outcome.Should().Be(EnqueueOutcome.Created);
        globex.Id.Should().NotBe(acme.Id);
        acmeAgain.Outcome.Should().Be(EnqueueOutcome.Merged);
        acmeAgain.Id.Should().Be(acme.Id);
        (await ItemsAsync(host, acme.Id)).Should().Equal("a", "b");
        (await ItemsAsync(host, globex.Id)).Should().Equal("g");
    }

    // FR-014 across a rename: a job that waits under its former name is the one waiting job of its new name. It keeps the
    // name it is stored under, so a node of the former version still runs it.
    [Theory]
    [InlineData("keep")]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0068_FR014_AnEnqueue_KeepsReplacesOrMergesIntoTheJobWaitingUnderItsFormerName(string rule) {
        var host = await HostAsync();
        var key = Tag();
        var formerName = $"test.renamed-{rule}-former";
        var former = await StoreUnderAsync(host, formerName, "renamed:" + key, RenamedCommand(rule, "old", key),
            DateTimeOffset.UtcNow.AddHours(1));

        var enqueued = await EnqueueRenamedAsync(host, rule, "new", key, new JobOptions { Delay = TimeSpan.FromHours(2) });

        enqueued.Should().Be(new EnqueuedJob {
            Id = former,
            Outcome = rule switch {
                "keep" => EnqueueOutcome.Kept,
                "replace" => EnqueueOutcome.Replaced,
                _ => EnqueueOutcome.Merged
            }
        });
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"waiting"}")).Should().Be(1);
        (await host.ValueAsync<string>($"SELECT name FROM elarion_jobs WHERE id = {former}")).Should().Be(formerName);
        var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {former}");
        if (rule == "merge")
            System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.RenamedMergeJob)!.Items
                .Should().Equal("old", "new");
        else
            command.Should().Contain(rule == "keep" ? "\"old\"" : "\"new\"");
    }

    // FR-014 across a rename, under concurrent enqueues of nodes that know the new name: one waiting job, whether one
    // already waits under the former name or none waits yet.
    [Theory]
    [InlineData("keep", true)]
    [InlineData("replace", true)]
    [InlineData("merge", true)]
    [InlineData("keep", false)]
    [InlineData("replace", false)]
    [InlineData("merge", false)]
    public async Task Spec0068_FR014_ConcurrentEnqueuesOfARenamedJob_LeaveOneWaitingJob(string rule, bool formerWaits) {
        const int count = 24;
        var host = await HostAsync();
        var key = Tag();
        Guid? former = formerWaits
            ? await StoreUnderAsync(host, $"test.renamed-{rule}-former", "renamed:" + key, RenamedCommand(rule, "old", key),
                DateTimeOffset.UtcNow.AddHours(1))
            : null;
        var peers = new[] { host, Peer(host), Peer(host) };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var enqueues = Enumerable.Range(0, count).Select(index => Task.Run(async () => {
            await start.Task;
            return await EnqueueRenamedAsync(peers[index % peers.Length], rule, $"item{index}", key);
        }, Ct)).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(enqueues);

        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"waiting"}")).Should().Be(1);
        var ids = results.Select(static r => r.Id).Distinct().ToList();
        ids.Should().ContainSingle();
        if (former is { } id) ids.Single().Should().Be(id);
        results.Count(static r => r.Outcome == EnqueueOutcome.Created).Should().Be(formerWaits ? 0 : 1);
        if (rule == "merge") {
            var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE state = {"waiting"}");
            var expected = Enumerable.Range(0, count).Select(static i => $"item{i}").ToList();
            if (formerWaits) expected.Add("old");
            System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.RenamedMergeJob)!.Items
                .Should().BeEquivalentTo(expected);
        }
    }

    private static async Task<string[]> ItemsAsync(JobTestHost host, Guid id) {
        var command = await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {id}");
        return System.Text.Json.JsonSerializer.Deserialize(command, TestJobsJsonContext.Default.MergeJob)!.Items;
    }
}

/// <summary>Enqueueing on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobEnqueueTests(PostgreSqlJobStoreFixture fixture)
    : JobEnqueueTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Enqueueing on SQLite.</summary>
public sealed class SqliteJobEnqueueTests(SqliteJobStoreFixture fixture)
    : JobEnqueueTests(fixture), IClassFixture<SqliteJobStoreFixture>;
