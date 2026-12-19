using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The queue chosen at enqueue, and an order among queues (spec 0084): an enqueue names one of the queues its job declares,
/// the job keeps it through retries and takeovers, and a node offers its places to the queues by their priorities.
/// </summary>
/// <remarks>
/// The tests of the order drive one poll at a time on a node whose loop does not run (<c>JobWorker.PollOnceAsync</c>),
/// with every job due before the poll and held at a gate once it starts, so what one claim starts is exact.
/// </remarks>
public abstract class QueueChoiceTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Premium = TierJob.Premium;
    private const string Free = TierJob.Queue;

    // --- The queue of an enqueue -------------------------------------------------------------------------------------

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0084_FR002_AJobEnqueuedIntoAQueueItDeclares_WaitsThere_AndTheSameHandlerRunsIt(StoreHost kind) {
        var host = await TierHostAsync(kind);
        var tag = Tag();

        var job = await host.EnqueueAsync(new TierJob(tag), new JobOptions { Queue = Premium });

        (await host.GetAsync(job.Id)).Queue.Should().Be(Premium);
        (await QueueOfAsync(host, job.Id)).Should().Be(Premium);
        await host.StartWorkerAsync();
        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Queue.Should().Be(Premium);
        Script.CallsOf(tag).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0084_FR002_AJobEnqueuedWithoutAQueue_WaitsInTheQueueOfItsJob() {
        var host = await TierHostAsync();

        var plain = await host.EnqueueAsync(new TierJob(Tag()));
        var withOptions = await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Delay = TimeSpan.FromHours(1) });
        var named = await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = Free });

        foreach (var id in new[] { plain.Id, withOptions.Id, named.Id }) (await host.GetAsync(id)).Queue.Should().Be(Free);
    }

    [Theory]
    [InlineData("ocr-premuim")]
    [InlineData("reports")]
    [InlineData("")]
    public async Task Spec0084_FR003_AnEnqueueIntoAQueueTheJobDoesNotDeclare_IsRefused_AndNothingIsStored(string queue) {
        var host = await TierHostAsync();

        var enqueue = () => host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = queue });
        var once = () => host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = queue, OnceKey = "event:1" });

        foreach (var act in new[] { enqueue, once })
            (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should()
                .Contain("'test.tier'").And.Contain($"'{queue}'").And.Contain($"'{Free}', '{Premium}'");
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs")).Should().Be(0);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_once")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0084_FR007_AnEnqueueThatAOnceKeyAnswers_WithAnotherQueue_ChangesNothing() {
        var host = await TierHostAsync();

        var first = await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { OnceKey = "event:7" });
        var again = await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { OnceKey = "event:7", Queue = Premium });

        again.Should().Be(new EnqueuedJob { Id = first.Id, Outcome = EnqueueOutcome.AlreadyEnqueued });
        (await host.GetAsync(first.Id)).Queue.Should().Be(Free);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs")).Should().Be(1);
    }

    [Fact]
    public async Task Spec0084_FR006_AJobThatFailedInItsQueue_WaitsThereAgain_ForTheStoresRetry() {
        var host = await TierHostAsync();
        var tag = Tag();
        var queues = new List<string>();
        Script.On(tag, async call => {
            var queue = await QueueOfAsync(host, call.JobId!.Value);
            lock (queues) queues.Add(queue);
            if (call.Attempt == 1) throw new InvalidOperationException("The first attempt fails.");
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new TierJob(tag), new JobOptions { Queue = Premium });
        await host.StartWorkerAsync();

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(2);
        done.Queue.Should().Be(Premium);
        queues.Should().Equal(Premium, Premium);
    }

    [Fact]
    public async Task Spec0084_FR006_AJobOfAWorkerThatDied_IsTakenOver_InItsQueue() {
        var host = await TierHostAsync();
        var job = await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = Premium });
        await ClaimAsAsync(host, job.Id, await DeadWorkerAsync(host));

        await host.StartWorkerAsync();

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(2);
        done.Queue.Should().Be(Premium);
    }

    [Fact]
    public async Task Spec0084_FR006_AFailedJobThatAnOperatorRetries_WaitsInItsQueueAgain() {
        var host = await TierHostAsync();
        var tag = Tag();
        var calls = 0;
        Script.On(tag, _ => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? Result.Failure(AppError.BusinessRule("Not now.", "test.rule"))
            : Result.Success()));
        var job = await host.EnqueueAsync(new TierJob(tag), new JobOptions { Queue = Premium });
        await host.StartWorkerAsync();
        await host.WaitForStateAsync(job.Id, JobState.Failed);
        await host.StopWorkerAsync();

        await using (var scope = host.CreateScope())
            (await scope.Get<IJobs>().RetryAsync(job.Id, Ct)).Should().Be(JobRetryOutcome.Waiting);

        var waiting = await host.GetAsync(job.Id);
        waiting.State.Should().Be(JobState.Waiting);
        waiting.Queue.Should().Be(Premium);
        var claimed = await ClaimAsync(host, Premium);
        claimed.Select(static row => row.Id).Should().Equal(job.Id);
    }

    [Theory]
    [InlineData("replace", Premium)]
    [InlineData("merge", Premium)]
    [InlineData("keep", Free)]
    public async Task Spec0084_FR007_ASecondEnqueueOfAKey_IntoAnotherQueue_MovesTheWaitingJob_UnderReplaceAndMerge_NotKeep(
        string rule, string expected) {
        var host = await HostAsync(configure: static services => {
            WithQueues<ReplaceJob>(services);
            WithQueues<MergeJob>(services);
            WithQueues<KeepJob>(services);
        });
        var key = Tag();

        var first = await EnqueueKeyedAsync(host, rule, key, Tag(), new JobOptions { Queue = Free });
        var second = await EnqueueKeyedAsync(host, rule, key, Tag(), new JobOptions { Queue = Premium });

        second.Id.Should().Be(first.Id);
        second.Outcome.Should().Be(rule switch {
            "replace" => EnqueueOutcome.Replaced, "merge" => EnqueueOutcome.Merged, _ => EnqueueOutcome.Kept
        });
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"waiting"}")).Should().Be(1);
        (await host.GetAsync(first.Id)).Queue.Should().Be(expected);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0084_FR007_AJobThatWaitsUnderAFormerName_TakesTheQueueOfTheNewEnqueue(string rule) {
        var host = await HostAsync(configure: static services => {
            WithQueues<RenamedReplaceJob>(services);
            WithQueues<RenamedMergeJob>(services);
        });
        var key = Tag();
        var tag = Tag();
        var stored = await StoreUnderAsync(host, $"test.renamed-{rule}-former", "renamed:" + key,
            RenamedCommand(rule, tag, key), DateTimeOffset.UtcNow);

        var enqueued = await EnqueueRenamedAsync(host, rule, Tag(), key, new JobOptions { Queue = Premium });

        enqueued.Id.Should().Be(stored);
        (await host.GetAsync(stored)).Queue.Should().Be(Premium);
    }

    // --- A queue only OtherQueues declares ---------------------------------------------------------------------------

    [Fact]
    public async Task Spec0084_FR008_AQueueOnlyOtherQueuesDeclares_HasItsLimit() {
        var host = await TierHostAsync(configure: static services => services.Configure<JobsOptions>(static options => {
            options.MaxConcurrentJobs = 5;
            options.Queues[Premium] = new JobQueueOptions { PerNode = 1 };
        }));
        var tags = await GatedAsync(host, Premium, 3);

        await host.Worker.PollOnceAsync(Ct);

        await Wait.UntilAsync(() => Started(tags) == 1);
        await host.Worker.PollOnceAsync(Ct);
        await host.Worker.PollOnceAsync(Ct);
        (await RunningInAsync(host, Premium)).Should().Be(1);
        Started(tags).Should().Be(1);
    }

    [Fact]
    public async Task Spec0084_FR008_ANodeWakesForAQueueOnlyOtherQueuesDeclares_AsForAnyQueue() {
        var host = await TierHostAsync();
        var limited = Peer(host, static services => {
            TestJobs.AddTiers(services);
            services.Configure<JobsOptions>(static options => options.Queues[Premium] = new JobQueueOptions { PerNode = 0 });
        });
        await host.StartWorkerAsync();
        await limited.StartWorkerAsync();

        host.Worker.CanStart(Premium).Should().BeTrue("the node serves the queue a job declares beside its own");
        host.Worker.CanStart(Free).Should().BeTrue();
        host.Worker.CanStart("ocr-premuim").Should().BeFalse("no job of the build declares it");
        limited.Worker.CanStart(Premium).Should().BeFalse("its limit gives the queue no place on that node");
    }

    // --- The order among queues --------------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0084_FR010_WithDueWorkInBothQueues_TheHigherQueueTakesEveryPlace_AndTheLowerNone() {
        var host = await TierHostAsync(configure: Tiers(places: 3));
        // The free tier's jobs are older: the priority goes before the due time of another queue.
        var free = await GatedAsync(host, Free, 5, due: DateTimeOffset.UtcNow.AddMinutes(-10));
        var premium = await GatedAsync(host, Premium, 5);

        await host.Worker.PollOnceAsync(Ct);

        await Wait.UntilAsync(() => Started(premium) == 3);
        await host.Worker.PollOnceAsync(Ct);
        Started(free).Should().Be(0, Diagnostics());
        host.Worker.RunningCount.Should().Be(3);
    }

    [Fact]
    public async Task Spec0084_FR010_AJobOfTheHigherQueue_StartsAtTheNextFreePlace_BeforeTheJobsThatWaitBelow() {
        var host = await TierHostAsync(configure: Tiers(places: 1));
        var first = await GatedAsync(host, Free, 1, due: DateTimeOffset.UtcNow.AddMinutes(-20));
        await host.Worker.PollOnceAsync(Ct);
        await Wait.UntilAsync(() => Started(first) == 1);
        var waiting = await GatedAsync(host, Free, 20, due: DateTimeOffset.UtcNow.AddMinutes(-10));
        var premium = await GatedAsync(host, Premium, 1);

        Script.Release(first[0]);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);
        await host.Worker.PollOnceAsync(Ct);

        await Wait.UntilAsync(() => Started(premium) == 1);
        Started(waiting).Should().Be(0);
    }

    [Fact]
    public async Task Spec0084_FR011_ALimitOnTheHigherQueue_LeavesTheRemainingPlacesToTheLowerOne() {
        var host = await TierHostAsync(configure: Tiers(places: 4, premiumPerNode: 3));
        var free = await GatedAsync(host, Free, 5);
        var premium = await GatedAsync(host, Premium, 5);

        await host.Worker.PollOnceAsync(Ct);

        await Wait.UntilAsync(() => Started(premium) == 3 && Started(free) == 1);
        await host.Worker.PollOnceAsync(Ct);
        (Started(premium), Started(free)).Should().Be((3, 1));
    }

    [Fact]
    public async Task Spec0084_SC002_WhileTheHigherQueueHasNoWork_TheLowerOneUsesEveryPlace() {
        var host = await TierHostAsync(configure: Tiers(places: 4, premiumPerNode: 3));
        var free = await GatedAsync(host, Free, 6);

        await host.Worker.PollOnceAsync(Ct);

        await Wait.UntilAsync(() => Started(free) == 4);
    }

    [Fact]
    public async Task Spec0084_FR010_APausedHigherQueue_LeavesItsPlacesToTheLowerOne() {
        var host = await TierHostAsync(configure: Tiers(places: 2));
        var premium = await GatedAsync(host, Premium, 2);
        var free = await GatedAsync(host, Free, 2);
        await using (var scope = host.CreateScope()) await scope.Get<JobQueues>().PauseAsync(Premium, "provider down", Ct);

        await host.Worker.PollOnceAsync(Ct);

        await Wait.UntilAsync(() => Started(free) == 2);
        Started(premium).Should().Be(0);
    }

    [Fact]
    public async Task Spec0084_FR012_QueuesOfOnePriority_TakeTurns_AndAQueueBelowWaits() {
        var host = await TierHostAsync(configure: services => services.Configure<JobsOptions>(options => {
            options.MaxConcurrentJobs = 1;
            options.Queues[Premium] = new JobQueueOptions { Priority = 5 };
            options.Queues[BatchJob.Queue] = new JobQueueOptions { Priority = 5 };
        }));
        var premium = await GatedAsync(host, Premium, 3);
        var batch = await GatedBatchAsync(host, 3);
        var free = await GatedAsync(host, Free, 3, due: DateTimeOffset.UtcNow.AddHours(-1));

        var order = new List<string>();
        for (var poll = 0; poll < 4; poll++) {
            await host.Worker.PollOnceAsync(Ct);
            var calls = poll + 1;
            await Wait.UntilAsync(() => Script.Calls.Count == calls, describe: Diagnostics);
            var started = Script.Calls.Last().Command.Tag;
            order.Add(premium.Contains(started) ? Premium : batch.Contains(started) ? BatchJob.Queue : Free);
            Script.Release(started);
            await Wait.UntilAsync(() => host.Worker.RunningCount == 0);
        }

        order.Should().NotContain(Free, "a queue below gets no place while one above has due work");
        for (var poll = 1; poll < order.Count; poll++)
            order[poll].Should().NotBe(order[poll - 1], "queues of one priority take turns: {0}", string.Join(", ", order));
        Started(free).Should().Be(0);
    }

    [Fact]
    public async Task Spec0084_FR013_AJobThatRuns_IsNotStoppedOrDelayed_ForAJobOfAHigherQueue() {
        var host = await TierHostAsync(configure: Tiers(places: 1));
        await host.StartWorkerAsync();
        var running = await GatedAsync(host, Free, 1);
        var low = await host.ValueAsync<Guid>($"SELECT id FROM elarion_jobs WHERE queue = {Free}");
        await Wait.UntilAsync(() => Script.CallsOf(running[0]).Count == 1);
        var token = Script.CallsOf(running[0])[0].Token;

        var high = await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = Premium });
        var polls = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > polls + 3);

        (await host.GetAsync(high.Id)).State.Should().Be(JobState.Waiting);
        token.IsCancellationRequested.Should().BeFalse();
        Script.Release(running[0]);
        var lowDone = await host.WaitForStateAsync(low, JobState.Succeeded);
        var highDone = await host.WaitForStateAsync(high.Id, JobState.Succeeded);
        lowDone.Attempts.Should().Be(1);
        highDone.StartedAt.Should().BeOnOrAfter(lowDone.EndedAt!.Value);
    }

    [Fact]
    public async Task Spec0084_FR009_AChangedPriority_IsUsedByTheNextClaim_WithoutARestart() {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> {
                ["Elarion:Jobs:MaxConcurrentJobs"] = "1", ["Elarion:Jobs:Queues:ocr:Priority"] = "10"
            })
            .Build();
        var host = await TierHostAsync(configure: services => services.AddElarionJobs(configuration));
        var free = await GatedAsync(host, Free, 2);
        var premium = await GatedAsync(host, Premium, 2);

        await host.Worker.PollOnceAsync(Ct);
        await Wait.UntilAsync(() => Started(free) == 1);
        Started(premium).Should().Be(0);
        Script.Release(Script.Calls.Last().Command.Tag);
        await Wait.UntilAsync(() => host.Worker.RunningCount == 0);

        configuration["Elarion:Jobs:Queues:ocr:Priority"] = "0";
        configuration["Elarion:Jobs:Queues:ocr-premium:Priority"] = "10";
        configuration.Reload();
        await host.Worker.PollOnceAsync(Ct);

        await Wait.UntilAsync(() => Started(premium) == 1);
        Started(free).Should().Be(1);
    }

    [Fact]
    public async Task Spec0084_FR015_AClaimWithPriorities_SendsNoMoreStatementsThanOneWithout() {
        var without = await StatementsOfAPollAsync(Tiers(places: 2, premiumPriority: 0));
        var with = await StatementsOfAPollAsync(Tiers(places: 2));

        with.Statements.Should().BeLessThanOrEqualTo(without.Statements, Diagnostics());
        without.Started.Should().Be(2);
        with.Started.Should().Be(2);
    }

    [Fact]
    public async Task Spec0084_FR015_AnIdlePoll_SendsTheSameStatements_WithAndWithoutPriorities() {
        var without = await StatementsOfAPollAsync(Tiers(places: 2, premiumPriority: 0), due: false);
        var with = await StatementsOfAPollAsync(Tiers(places: 2), due: false);

        with.Statements.Should().Be(without.Statements);
        with.Started.Should().Be(0);
    }

    [Fact]
    public async Task Spec0084_FR009_APriorityOfAQueueNoJobDeclares_IsNamedInAWarningAtStart() {
        var host = await TierHostAsync(configure: static services => services.Configure<JobsOptions>(static options => {
            options.Queues["ocr-premuim"] = new JobQueueOptions { Priority = 10 };
            options.Queues[Premium] = new JobQueueOptions { Priority = 5 };
            options.Queues["unknown-limited"] = new JobQueueOptions { PerNode = 1 };
        }));

        await host.StartWorkerAsync();

        var warnings = host.Logs.Entries.Where(static entry => entry.Level == LogLevel.Warning
                                                                && entry.Message.Contains("a priority", StringComparison.Ordinal))
            .ToList();
        warnings.Should().ContainSingle().Which.Message.Should().Contain("'ocr-premuim'")
            .And.NotContain("'unknown-limited'").And.Contain($"'{Premium}'");
    }

    // --- Support -----------------------------------------------------------------------------------------------------

    private Task<JobTestHost> TierHostAsync(StoreHost kind = StoreHost.Sql, Action<IServiceCollection>? configure = null) {
        return HostAsync(kind, services => {
            TestJobs.AddTiers(services);
            configure?.Invoke(services);
        });
    }

    // The tiers of the spec's example: the premium queue above, by default with a priority of 10.
    private static Action<IServiceCollection> Tiers(int places, int? premiumPerNode = null, int premiumPriority = 10) {
        return services => services.Configure<JobsOptions>(options => {
            options.MaxConcurrentJobs = places;
            options.Queues[Premium] = new JobQueueOptions { Priority = premiumPriority, PerNode = premiumPerNode };
        });
    }

    // Jobs of the tier job in `queue`, each held at a gate of its tag once it starts; due a moment apart from `due`.
    private async Task<List<string>> GatedAsync(JobTestHost host, string queue, int count, DateTimeOffset? due = null) {
        var tags = new List<string>();
        var from = due ?? DateTimeOffset.UtcNow.AddMinutes(-1);
        for (var index = 0; index < count; index++) {
            var tag = Gate();
            tags.Add(tag);
            await host.EnqueueAsync(new TierJob(tag), new JobOptions { Queue = queue, DueAt = from.AddSeconds(index) });
        }

        return tags;
    }

    private async Task<List<string>> GatedBatchAsync(JobTestHost host, int count) {
        var tags = new List<string>();
        for (var index = 0; index < count; index++) {
            var tag = Gate();
            tags.Add(tag);
            await host.EnqueueAsync(new BatchJob(tag), new JobOptions { DueAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        }

        return tags;
    }

    private string Gate() {
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        return tag;
    }

    private int Started(IEnumerable<string> tags) {
        var set = tags.ToHashSet(StringComparer.Ordinal);
        return Script.Calls.Count(call => set.Contains(call.Command.Tag));
    }

    private static Task<long> RunningInAsync(JobTestHost host, string queue) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"running"} AND queue = {queue}");
    }

    private static Task<string> QueueOfAsync(JobTestHost host, Guid id) {
        return host.ValueAsync<string>($"SELECT queue FROM elarion_jobs WHERE id = {id}");
    }

    // One claim of a worker of its own on the store, with room in `queue` only.
    private static async Task<IReadOnlyList<JobRow>> ClaimAsync(JobTestHost host, string queue) {
        JobStoreWorker store;
        await using (var scope = host.CreateScope()) {
            var provider = await JobStatements.ProviderOfAsync(scope.Get<ISqlSession>(), Ct);
            store = new JobStoreWorker("", scope.Get<IServiceScopeFactory>(), provider);
        }

        await store.RegisterAsync(TestTimings.Short, Ct);
        var catalog = host.Services.GetRequiredService<JobCatalog>();
        string[] known = [.. catalog.All.SelectMany(static job => job.Aliases.Prepend(job.Name))];
        var json = host.Services.GetRequiredService<Elarion.Abstractions.Serialization.IElarionJsonSerialization>().Options;
        var result = await store.ClaimAsync(known, [], catalog, [(queue, 10)], 10, static _ => null,
            host.Services.GetRequiredService<TimeProvider>(), Random.Shared.NextDouble, json, TestTimings.Short, null, Ct);
        return result.Claimed;
    }

    private static Task<EnqueuedJob> EnqueueKeyedAsync(JobTestHost host, string rule, string key, string tag,
        JobOptions options) {
        return rule switch {
            "replace" => host.EnqueueAsync(new ReplaceJob(tag, key), options),
            "merge" => host.EnqueueAsync(new MergeJob(tag, key, [tag]), options),
            _ => host.EnqueueAsync(new KeepJob(tag, key), options)
        };
    }

    // The job of TCommand, registered as the generator registers one that declares the tiers' queues.
    private static void WithQueues<TCommand>(IServiceCollection services) {
        var current = services.Single(static d => !d.IsKeyedService
                                                  && d.ImplementationInstance is JobDescriptor { CommandType: var type }
                                                  && type == typeof(TCommand));
        services.Remove(current);
        services.AddSingleton(((JobDescriptor)current.ImplementationInstance!) with { Queue = Free, OtherQueues = [Premium] });
    }

    // The statements of the second poll of a node whose loop does not run, with two jobs in each tier, due or not, held
    // once they start so they send nothing. Answers how many started.
    private async Task<(int Statements, int Started)> StatementsOfAPollAsync(Action<IServiceCollection> configure,
        bool due = true) {
        var host = await TierHostAsync(configure: services => {
            configure(services);
            // No renewal of the lease is due in the counted poll, which would make an idle poll a claim.
            services.AddSingleton(TestTimings.Short with {
                RenewInterval = TimeSpan.FromHours(1), LeaseDuration = TimeSpan.FromHours(3)
            });
        });
        // The first poll registers the worker and looks for jobs of unknown names once; neither is counted.
        await host.Worker.PollOnceAsync(Ct);
        var at = due ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddHours(1);
        var tags = new List<string>();
        foreach (var queue in new[] { Free, Premium })
            for (var index = 0; index < 2; index++) {
                var tag = Gate();
                tags.Add(tag);
                await host.EnqueueAsync(new TierJob(tag), new JobOptions { Queue = queue, DueAt = at.AddSeconds(index) });
            }

        string database;
        await using (var scope = host.CreateScope()) database = DatabaseOf(await scope.Session.GetConnectionAsync(Ct));
        var counter = new DatabaseStatements(database);
        using (SqlCommandListeners.Add(counter))
            await host.Worker.PollOnceAsync(Ct);

        if (due) await Wait.UntilAsync(() => Started(tags) == 2);
        return (counter.Count, Started(tags));
    }

    // What names a test's database in a connection: its file on SQLite, its database on PostgreSQL.
    private static string DatabaseOf(DbConnection connection) {
        return connection.DataSource + "/" + connection.Database;
    }

    private sealed class DatabaseStatements(string database) : ISqlCommandListener {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void OnCommand(DbCommand command) {
            if (command.Connection is { } connection && DatabaseOf(connection) == database) Interlocked.Increment(ref _count);
        }
    }
}

/// <summary>The queue chosen at enqueue and the order among queues on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlQueueChoiceTests(PostgreSqlJobStoreFixture fixture)
    : QueueChoiceTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The queue chosen at enqueue and the order among queues on SQLite.</summary>
public sealed class SqliteQueueChoiceTests(SqliteJobStoreFixture fixture)
    : QueueChoiceTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// The order in which a poll offers its places to the queues (spec 0084, FR-010 to FR-012, FR-015), and the queue of a
/// schedule's job (FR-005), without a database.
/// </summary>
public sealed class QueueOrderTests {
    private static readonly string[] Queues = ["a", "b", "c", "d", "e"];

    [Fact]
    public void Spec0084_FR015_WithoutPriorities_TheOrderIsTheRotationOfEveryQueue_AsBefore() {
        for (var offset = 0; offset < 12; offset++) {
            var before = Enumerable.Range(0, Queues.Length).Select(index => Queues[(index + offset) % Queues.Length]);

            JobWorker.Ordered(Queues, new Dictionary<string, JobQueueOptions>(), offset).Should().Equal(before);
            JobWorker.Ordered(Queues, new Dictionary<string, JobQueueOptions> {
                ["a"] = new() { PerNode = 2 }, ["c"] = new() { Priority = 0 }
            }, offset).Should().Equal(before, "limits and a priority of 0 order nothing");
        }
    }

    [Fact]
    public void Spec0084_FR010_FR012_HigherPrioritiesFirst_AndEachPriorityTakesTurnsInside() {
        var options = new Dictionary<string, JobQueueOptions> {
            ["b"] = new() { Priority = 10 }, ["d"] = new() { Priority = 10 }, ["e"] = new() { Priority = -1 }
        };

        var polls = Enumerable.Range(1, 6).Select(offset => JobWorker.Ordered(Queues, options, offset)).ToList();

        polls.Should().AllSatisfy(static order => {
            order[..2].Should().BeEquivalentTo(["b", "d"]);
            order[2..4].Should().BeEquivalentTo(["a", "c"]);
            order[4].Should().Be("e");
        });
        polls.Select(static order => order[0]).Should().Equal("d", "b", "d", "b", "d", "b");
        polls.Select(static order => order[2]).Should().Equal("c", "a", "c", "a", "c", "a");
    }

    [Fact]
    public void Spec0084_FR005_AScheduleStepEnqueuesIntoTheQueueOfTheJob() {
        // A schedule's job names no queue (FR-005): the row the step writes is the job's default.
        var descriptor = new JobDescriptor {
            Name = "test.tier-scheduled", Module = "JobTests", HandlerType = typeof(object), CommandType = typeof(TierJob),
            Queue = TierJob.Queue, OtherQueues = [TierJob.Premium],
            Serialize = static (_, _) => "{}", Deserialize = static (_, _) => new TierJob("x"),
            DispatchAsync = static (_, _, _) => ValueTask.FromResult<AppError?>(null)
        };

        var row = SqlJobs.NewRow(descriptor, new TierJob("x"), new System.Text.Json.JsonSerializerOptions(),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "test.tier-scheduled");

        row.Queue.Should().Be(TierJob.Queue);
    }

    [Fact]
    public void Spec0084_FR012_AnOffsetPastTheLargestNumber_StillRotates() {
        JobWorker.Ordered(Queues, new Dictionary<string, JobQueueOptions>(), int.MinValue).Should().HaveCount(5)
            .And.OnlyHaveUniqueItems();
    }
}
