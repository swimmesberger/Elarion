using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Running (spec 0068, FR-017, FR-019, FR-020, FR-024 to FR-027): one job per key across nodes, jobs a node does not
/// know, the order and the limits of a queue, a node that only enqueues, and the pipeline a job runs through.
/// </summary>
public abstract class JobKeyTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Fact]
    public async Task Spec0068_FR019_AJobDoesNotStartWhileOneOfItsKeyRuns_OnAnyNode_AndAnotherKeyStartsAtOnce() {
        var host = await RunningHostAsync();
        var other = await RunningPeerAsync(host);
        var deploy = Tag();
        Script.On(deploy, async call => {
            await Script.GateAsync(deploy, call.Token);
            return Result.Success();
        });
        var running = await host.EnqueueAsync(new KeyedJob(deploy, "stack-42"));
        await host.WaitForStateAsync(running.Id, JobState.Running);

        var backup = await other.EnqueueAsync(new KeyedJob(Tag(), "stack-42"));
        var elsewhere = await other.EnqueueAsync(new KeyedJob(Tag(), "stack-43"));

        await host.WaitForStateAsync(elsewhere.Id, JobState.Succeeded);
        (await host.GetAsync(backup.Id)).State.Should().Be(JobState.Waiting);
        Script.Release(deploy);
        var done = await host.WaitForStateAsync(backup.Id, JobState.Succeeded);
        done.StartedAt.Should().BeOnOrAfter((await host.GetAsync(running.Id)).EndedAt!.Value);
    }

    [Fact]
    public async Task Spec0068_FR019_TheDatabaseRefusesASecondRunningJobOfAKey() {
        // The second line behind the claim's lock: a unique index on the key of running jobs.
        var host = await HostAsync();
        var first = await host.EnqueueAsync(new KeyedJob(Tag(), "same"));
        var second = await host.EnqueueAsync(new KeyedJob(Tag(), "same"));
        await host.ExecuteAsync($"UPDATE elarion_jobs SET state = {"running"} WHERE id = {first.Id}");

        var act = async () => await host.ExecuteAsync($"UPDATE elarion_jobs SET state = {"running"} WHERE id = {second.Id}");

        await act.Should().ThrowAsync<System.Data.Common.DbException>();
    }

    [Fact]
    public async Task Spec0068_FR020_AWorkerLeavesAJobAloneWhoseNameItDoesNotKnow_AndWarnsOnceItIsOverdue() {
        var host = await HostAsync();
        var id = Guid.CreateVersion7();
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_jobs (id, name, queue, command, state, single_waiting, due_on_utc, attempt, failures,
                                       losses, cancel_requested, enqueued_on_utc)
             VALUES ({id}, {"test.from-a-newer-version"}, {"default"}, {"{}"}, {"waiting"}, {false},
                     {DateTimeOffset.UtcNow.AddHours(-1)}, 0, 0, 0, {false}, {DateTimeOffset.UtcNow.AddHours(-1)})
             """);
        await host.StartWorkerAsync();

        await Wait.UntilAsync(() => host.Logs.Has(LogLevel.Warning, "test.from-a-newer-version"));
        var claims = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > claims + 3);
        (await host.GetAsync(id)).State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task Spec0068_FR020_AJobOnlyTheNewVersionKnows_IsLeftByAnOldNode_AndRunByANewOne() {
        var old = await RunningHostAsync();
        var tag = Tag();
        var newer = Peer(old, services => TestJobs.Add<UnknownJob>(services, "test.new-version"));
        var job = await newer.EnqueueAsync(new UnknownJob(tag));
        var claims = old.Worker.Polls;
        await Wait.UntilAsync(() => old.Worker.Polls > claims + 3);
        (await old.GetAsync(job.Id)).State.Should().Be(JobState.Waiting);

        await newer.StartWorkerAsync();

        await old.WaitForStateAsync(job.Id, JobState.Succeeded);
        Script.CallsOf(tag).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0068_FR020_AJobStoredUnderAFormerName_RunsUnderItsNewOne() {
        var host = await HostAsync();
        var tag = Tag();
        var id = Guid.CreateVersion7();
        var command = System.Text.Json.JsonSerializer.Serialize(new PlainJob(tag), TestJobsJsonContext.Default.PlainJob);
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_jobs (id, name, queue, command, state, single_waiting, due_on_utc, attempt, failures,
                                       losses, cancel_requested, enqueued_on_utc)
             VALUES ({id}, {"test.plain-former"}, {"default"}, {command}, {"waiting"}, {false},
                     {DateTimeOffset.UtcNow}, 0, 0, 0, {false}, {DateTimeOffset.UtcNow})
             """);
        await host.StartWorkerAsync();

        await host.WaitForStateAsync(id, JobState.Succeeded);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR024_WaitingJobsOfAQueue_StartInTheOrderOfTheirDueTimes() {
        var host = await HostAsync(configure: services => services.Configure<JobsOptions>(o => o.MaxConcurrentJobs = 1));
        var order = new List<string>();
        Script.Default = call => {
            lock (order) order.Add(call.Command.Tag);
            return Task.FromResult(Result.Success());
        };
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 5; index++)
            await host.EnqueueAsync(new NoTransactionJob($"due{4 - index}"), new JobOptions { DueAt = now.AddMinutes(-index - 1) });
        await host.StartWorkerAsync();

        await Wait.UntilAsync(() => { lock (order) return order.Count == 5; });
        order.Should().Equal("due0", "due1", "due2", "due3", "due4");
    }

    [Fact]
    public async Task Spec0068_FR025_AQueueLimitedToOnePerNode_RunsOne_AndOtherQueuesAreNotHeldUp() {
        var host = await RunningHostAsync(configure: services =>
            services.Configure<JobsOptions>(o => o.Queues["reports"] = new JobQueueOptions { PerNode = 1 }));
        var tags = Enumerable.Range(0, 3).Select(_ => Tag()).ToArray();
        foreach (var tag in tags)
            Script.On(tag, async call => {
                await Script.GateAsync(tag, call.Token);
                return Result.Success();
            });
        var reports = new List<EnqueuedJob>();
        foreach (var tag in tags) reports.Add(await host.EnqueueAsync(new ReportJob(tag)));

        var plain = await host.EnqueueAsync(new PlainJob(Tag()));

        await host.WaitForStateAsync(plain.Id, JobState.Succeeded);
        await Wait.UntilAsync(() => Script.Calls.Count(call => tags.Contains(call.Command.Tag)) == 1);
        var claims = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > claims + 3);
        (await RunningAsync(host, "reports")).Should().Be(1);
        foreach (var tag in tags) Script.Release(tag);
        foreach (var report in reports) await host.WaitForStateAsync(report.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0068_FR025_AQueueLimitedAcrossNodes_RunsNoMoreThanItsLimit_OnAllNodes() {
        void Limit(IServiceCollection services) {
            services.Configure<JobsOptions>(o => o.Queues["reports"] = new JobQueueOptions { AcrossNodes = 1 });
        }

        var host = await RunningHostAsync(configure: Limit);
        await RunningPeerAsync(host, Limit);
        var tags = Enumerable.Range(0, 4).Select(_ => Tag()).ToArray();
        foreach (var tag in tags)
            Script.On(tag, async call => {
                await Script.GateAsync(tag, call.Token);
                return Result.Success();
            });
        foreach (var tag in tags) await host.EnqueueAsync(new ReportJob(tag));

        await Wait.UntilAsync(() => Script.Calls.Count(call => tags.Contains(call.Command.Tag)) == 1);
        var claims = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > claims + 5);
        (await RunningAsync(host, "reports")).Should().Be(1);
        Script.Calls.Count(call => tags.Contains(call.Command.Tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0068_FR025_AChangedLimit_AppliesWithoutARestart() {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Elarion:Jobs:Queues:reports:PerNode"] = "1" })
            .Build();
        var host = await RunningHostAsync(configure: services => services.AddElarionJobs(configuration));
        var tags = Enumerable.Range(0, 3).Select(_ => Tag()).ToArray();
        foreach (var tag in tags)
            Script.On(tag, async call => {
                await Script.GateAsync(tag, call.Token);
                return Result.Success();
            });
        foreach (var tag in tags) await host.EnqueueAsync(new ReportJob(tag));
        await Wait.UntilAsync(() => Script.Calls.Count(call => tags.Contains(call.Command.Tag)) == 1);
        var claims = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > claims + 3);
        (await RunningAsync(host, "reports")).Should().Be(1);

        configuration["Elarion:Jobs:Queues:reports:PerNode"] = "3";
        configuration.Reload();

        await Wait.UntilAsync(async () => await RunningAsync(host, "reports") == 3);
    }

    [Fact]
    public async Task Spec0068_FR026_ANodeThatRunsNoWorker_Enqueues_AndAnotherNodeRunsTheJob() {
        var host = await HostAsync();
        var enqueuer = Peer(host, services => services.AddElarionJobs(configure: o => o.RunWorker = false));
        var tag = Tag();

        var job = await enqueuer.EnqueueAsync(new PlainJob(tag));
        await RunningPeerAsync(host);

        await enqueuer.WaitForStateAsync(job.Id, JobState.Succeeded);
    }

    [Fact]
    public void Spec0068_FR026_RunWorkerFalse_RegistersNoWorker_FromCodeOrConfiguration() {
        var fromCode = new ServiceCollection().AddElarionJobs(configure: o => o.RunWorker = false);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Elarion:Jobs:RunWorker"] = "false" })
            .Build();
        var fromConfiguration = new ServiceCollection().AddElarionJobs(configuration);
        var running = new ServiceCollection().AddElarionJobs();

        fromCode.Should().NotContain(d => d.ServiceType == typeof(JobWorker));
        fromConfiguration.Should().NotContain(d => d.ServiceType == typeof(JobWorker));
        fromCode.Should().Contain(d => d.ServiceType == typeof(IJobs));
        running.Should().Contain(d => d.ServiceType == typeof(JobWorker));
    }

    [Fact]
    public async Task Spec0068_FR027_AJobThatHoldsItsTransactionTooLong_IsLoggedAsAWarning() {
        var host = await RunningHostAsync(configure: services =>
            services.AddSingleton(TestTimings.Short with { LongTransaction = TimeSpan.FromMilliseconds(200) }));
        var tag = Tag();
        Script.On(tag, async call => {
            await Wait.UntilAsync(() => host.Logs.Has(LogLevel.Warning, "held its command transaction"));
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new PlainJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        host.Logs.Has(LogLevel.Warning, job.Id.ToString()).Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0068_FR017_AJobRunsAsAnApplicationCall_UnderTheTraceThatEnqueuedIt(StoreHost kind) {
        var host = await RunningHostAsync(kind);
        var tag = Tag();
        using var enqueuing = new System.Diagnostics.Activity("enqueuing command").Start();

        var job = await host.EnqueueAsync(new PlainJob(tag));
        enqueuing.Stop();

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        var call = Script.CallsOf(tag).Single();
        call.IsApplicationCall.Should().BeTrue();
        call.IsJob.Should().BeTrue();
        call.JobId.Should().Be(job.Id);
        call.Activity.Should().NotBeNull();
        call.Activity!.TraceId.Should().Be(enqueuing.TraceId);
    }

    private static Task<long> RunningAsync(JobTestHost host, string queue) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"running"} AND queue = {queue}");
    }

    // FR-017: on a database that several tenants share, a run enters the tenant the job was enqueued in.
    [Fact]
    public async Task Spec0068_FR017_AJobOnADatabaseOfTwoTenants_RunsInsideTheTenantThatEnqueuedIt() {
        var host = await TenantHostAsync();
        var acmeTag = Tag();
        var globexTag = Tag();
        var acme = await EnqueueInAsync(host, "acme", new PlainJob(acmeTag));
        var globex = await EnqueueInAsync(host, "globex", new PlainJob(globexTag));

        await host.StartWorkerAsync();

        await host.WaitForStateAsync(acme.Id, JobState.Succeeded);
        await host.WaitForStateAsync(globex.Id, JobState.Succeeded);
        Script.CallsOf(acmeTag).Single().TenantId.Should().Be("acme");
        Script.CallsOf(globexTag).Single().TenantId.Should().Be("globex");
    }

    // FR-019: the rule for running jobs is not per tenant: a key excludes across the tenants of one database, as
    // [Exclusive] does.
    [Fact]
    public async Task Spec0068_FR019_ARunningKey_ExcludesAcrossTheTenantsOfOneDatabase() {
        var host = await TenantHostAsync();
        await host.StartWorkerAsync();
        var key = Tag();
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var acme = await EnqueueInAsync(host, "acme", new KeyedJob(tag, key));
        await host.WaitForStateAsync(acme.Id, JobState.Running);
        var globex = await EnqueueInAsync(host, "globex", new KeyedJob(Tag(), key));

        var polls = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls > polls + 5);
        (await host.GetAsync(globex.Id)).State.Should().Be(JobState.Waiting);

        Script.Release(tag);
        await host.WaitForStateAsync(globex.Id, JobState.Succeeded);
    }
}

/// <summary>Running on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobKeyTests(PostgreSqlJobStoreFixture fixture)
    : JobKeyTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Running on SQLite.</summary>
public sealed class SqliteJobKeyTests(SqliteJobStoreFixture fixture)
    : JobKeyTests(fixture), IClassFixture<SqliteJobStoreFixture>;
