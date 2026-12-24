using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A job bound to a role (spec 0104, FR-010 to FR-014): only a process that holds the role's lease runs it, and it looks
/// at the lease again right before the job starts.
/// </summary>
public abstract class JobRoleTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Gateway = "gateway";

    [Fact]
    public async Task Spec0104_FR010_AJobOfARole_WaitsWhileNobodyHoldsIt_AndRunsWhereItIsTaken() {
        var lease = new MutableRoleLease { Role = Gateway };
        var node = await RunningHostAsync(configure: Holding(lease));
        var tag = Tag();

        var bound = await node.EnqueueAsync(new PlainJob(tag), new JobOptions { Role = Gateway });
        // A job without a role that was enqueued after it runs, so the worker has looked past the bound one (FR-012).
        var free = await node.EnqueueAsync(new PlainJob(Tag()));
        await node.WaitForStateAsync(free.Id, JobState.Succeeded);
        var waiting = await node.GetAsync(bound.Id);
        waiting.State.Should().Be(JobState.Waiting);
        waiting.Attempts.Should().Be(0);
        waiting.Role.Should().Be(Gateway);

        lease.IsHeld = true;

        await node.WaitForStateAsync(bound.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0104_FR010_OfTwoNodes_OnlyTheHolderRunsTheRolesJobs() {
        var other = await RunningHostAsync(configure: Holding(new MutableRoleLease { Role = "another", IsHeld = true }));
        var holder = await RunningPeerAsync(other, Holding(new MutableRoleLease { Role = Gateway, IsHeld = true }));
        var tag = Tag();
        var ranOn = new ConcurrentBag<bool>();
        Script.On(tag, call => {
            ranOn.Add(call.Services.GetRequiredService<IRoleLeaseRegistry>().Leases.Any(static lease => lease.Role == Gateway));
            return Task.FromResult(Result.Success());
        });

        var jobs = new List<Guid>();
        for (var index = 0; index < 10; index++)
            jobs.Add((await other.EnqueueAsync(new PlainJob(tag), new JobOptions { Role = Gateway })).Id);
        foreach (var id in jobs) await holder.WaitForStateAsync(id, JobState.Succeeded);

        ranOn.Should().HaveCount(10).And.AllSatisfy(static onHolder => onHolder.Should().BeTrue());
    }

    [Fact]
    public async Task Spec0104_FR011_ARoleLostBetweenTheClaimAndTheStart_LetsTheJobWaitAgain_WithoutUsingAnAttempt() {
        var lease = new MutableRoleLease { Role = Gateway };
        var node = await HostAsync(configure: Holding(lease));
        var tag = Tag();
        var runs = 0;
        Script.On(tag, _ => {
            Interlocked.Increment(ref runs);
            return Task.FromResult(Result.Success());
        });
        var job = await node.EnqueueAsync(new PlainJob(tag), new JobOptions { Role = Gateway });
        // Held for the read and the claim, gone once the claimed job is among the runs, which is before it starts.
        lease.HeldWhile(() => node.Worker.RunningCount == 0);

        await node.Worker.PollOnceAsync(Ct);
        await Wait.UntilAsync(() => node.Worker.RunningCount == 0);

        var waiting = await node.GetAsync(job.Id);
        waiting.State.Should().Be(JobState.Waiting);
        waiting.DueAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow);
        waiting.LastError.Should().BeNull();
        runs.Should().Be(0);
        (await FailuresAsync(node, job.Id)).Should().Be(0);
        (await LossesAsync(node, job.Id)).Should().Be(0);

        lease.IsHeld = true;
        await node.Worker.PollOnceAsync(Ct);
        await node.WaitForStateAsync(job.Id, JobState.Succeeded);
        runs.Should().Be(1);
        await node.StopWorkerAsync();
    }

    [Fact]
    public async Task Spec0104_FR012_ManyJobsOfARoleNobodyHolds_DoNotKeepAnotherJobFromStarting() {
        var node = await HostAsync(configure: static services => services.Configure<JobsOptions>(static o => o.MaxConcurrentJobs = 1));
        for (var index = 0; index < 30; index++)
            await node.EnqueueAsync(new PlainJob(Tag()), new JobOptions { Role = Gateway });
        // With a key too: that claim takes its lock alone and reads several candidates at once.
        var keyed = await node.EnqueueAsync(new KeyedJob(Tag(), "k1"), new JobOptions { Role = Gateway });
        var free = await node.EnqueueAsync(new KeyedJob(Tag(), "k2"));

        await node.StartWorkerAsync();

        await node.WaitForStateAsync(free.Id, JobState.Succeeded);
        (await node.GetAsync(keyed.Id)).State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task Spec0104_FR010_AJobKeepsItsRoleThroughARetry_AndAReplacementGivesItsOwn() {
        var node = await HostAsync();
        var key = Tag();
        var first = await node.EnqueueAsync(new ReplaceJob(Tag(), key), new JobOptions { Role = Gateway });

        var second = await node.EnqueueAsync(new ReplaceJob(Tag(), key), new JobOptions { Role = "another" });
        second.Id.Should().Be(first.Id);
        (await node.GetAsync(first.Id)).Role.Should().Be("another");

        await using (var scope = node.CreateScope()) {
            var jobs = scope.Get<IJobs>();
            await jobs.CancelAsync(first.Id, Ct);
            (await jobs.RetryAsync(first.Id, Ct)).Should().Be(JobRetryOutcome.Waiting);
        }

        (await node.GetAsync(first.Id)).Role.Should().Be("another");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Spec0104_FR010_ABlankRole_IsRefused(string role) {
        var node = await HostAsync();

        var enqueue = async () => await node.EnqueueAsync(new PlainJob(Tag()), new JobOptions { Role = role });

        (await enqueue.Should().ThrowAsync<ArgumentException>()).WithMessage("*JobOptions.Role*");
    }

    internal static Action<IServiceCollection> Holding(params IRoleLease[] leases) {
        return services => services.AddSingleton<IRoleLeaseRegistry>(new FakeRoleLeaseRegistry(leases));
    }
}

/// <summary>Jobs bound to a role on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobRoleTests(PostgreSqlJobStoreFixture fixture)
    : JobRoleTests(fixture), IClassFixture<PostgreSqlJobStoreFixture> {
    [Fact]
    public async Task Spec0104_FR010_ANodeThatDoesNotHoldTheRole_WakesTheOneThatDoes() {
        var web = await RunningHostAsync();
        var holder = await RunningPeerAsync(web, services => {
            Holding(new MutableRoleLease { Role = "gateway", IsHeld = true })(services);
            services.Configure<JobsOptions>(static o => o.PollingInterval = TimeSpan.FromMinutes(1));
        });
        await Wait.UntilAsync(() => holder.Worker.Listenings >= 1 && holder.Worker.Polls >= 2);

        var job = await web.EnqueueAsync(new PlainJob(Tag()), new JobOptions { Role = "gateway" });

        await holder.WaitForStateAsync(job.Id, JobState.Succeeded, TimeSpan.FromSeconds(20));
        web.Services.GetRequiredService<JobHints>().Sent.Should().Be(1);
    }
}

/// <summary>Jobs bound to a role on SQLite.</summary>
public sealed class SqliteJobRoleTests(SqliteJobStoreFixture fixture)
    : JobRoleTests(fixture), IClassFixture<SqliteJobStoreFixture>;
