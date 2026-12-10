using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Scheduling;
using Elarion.Scheduling;
using Elarion.Scheduling.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// Cross-instance scheduler coordination against a real PostgreSQL instance: the claim semantics of the PostgreSQL
/// coordinator, written once against the SQL session (ADR-0145), in both hosts it must work in unchanged, and, end to
/// end, two independent scheduler "nodes" sharing one claims table executing a recurring job exactly once per
/// occurrence (ADR-0025). Each node is a host of its own on the shared database. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SchedulerClaimsIntegrationTests(PostgreSqlSchedulerClaimsFixture fixture)
    : IClassFixture<PostgreSqlSchedulerClaimsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string UniqueJob() {
        return $"job-{Guid.NewGuid():N}";
    }

    private static IScheduledOccurrenceCoordinator Coordinator(StoreTestHost node) {
        return node.Services.GetRequiredService<IScheduledOccurrenceCoordinator>();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ExactClaim_SameOccurrence_WinsExactlyOnceAcrossNodes(StoreHost kind) {
        var nodeA = await fixture.GetHostAsync(kind);
        await using var nodeB = fixture.CreatePeer(nodeA);
        var occurrence = new ScheduledOccurrence {
            JobName = UniqueJob(),
            DueTimeUtc = DateTimeOffset.UtcNow
        };

        var results = await Task.WhenAll(
            Coordinator(nodeA).TryClaimAsync(occurrence, Ct).AsTask(),
            Coordinator(nodeB).TryClaimAsync(occurrence, Ct).AsTask());

        results.Count(claimed => claimed).Should().Be(1);
        (await nodeA.ScalarAsync<long>(
                "SELECT count(*) FROM elarion_scheduler_claims WHERE job_name = $1", occurrence.JobName))
            .Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ExactClaim_DifferentOccurrences_BothWin(StoreHost kind) {
        var node = await fixture.GetHostAsync(kind);
        var jobName = UniqueJob();
        var first = DateTimeOffset.UtcNow;

        (await Coordinator(node).TryClaimAsync(
            new ScheduledOccurrence { JobName = jobName, DueTimeUtc = first }, Ct)).Should().BeTrue();
        (await Coordinator(node).TryClaimAsync(
            new ScheduledOccurrence { JobName = jobName, DueTimeUtc = first.AddSeconds(1) }, Ct)).Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task WindowClaim_SecondClaimWithinWindow_IsRejected(StoreHost kind) {
        var nodeA = await fixture.GetHostAsync(kind);
        await using var nodeB = fixture.CreatePeer(nodeA);
        var jobName = UniqueJob();
        var window = TimeSpan.FromMinutes(5);
        var due = DateTimeOffset.UtcNow;

        (await Coordinator(nodeA).TryClaimAsync(
                new ScheduledOccurrence { JobName = jobName, DueTimeUtc = due, DedupeWindow = window }, Ct))
            .Should().BeTrue();

        // A different node fires "the same" interval occurrence a moment later (node-anchored grids never
        // align exactly) — the window suppresses it.
        (await Coordinator(nodeB).TryClaimAsync(
                new ScheduledOccurrence
                    { JobName = jobName, DueTimeUtc = due.AddMilliseconds(250), DedupeWindow = window }, Ct))
            .Should().BeFalse();

        // The next interval slot is outside the window and claims normally.
        (await Coordinator(nodeB).TryClaimAsync(
                new ScheduledOccurrence {
                    JobName = jobName, DueTimeUtc = due + window + TimeSpan.FromMilliseconds(1), DedupeWindow = window
                }, Ct))
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task WindowClaim_ConcurrentRacers_WinExactlyOnce(StoreHost kind) {
        var nodeA = await fixture.GetHostAsync(kind);
        await using var nodeB = fixture.CreatePeer(nodeA);
        var jobName = UniqueJob();
        var window = TimeSpan.FromMinutes(5);
        var due = DateTimeOffset.UtcNow;

        // Different due instants inside one window, claimed concurrently: the per-job advisory lock
        // serializes them, so a bare NOT EXISTS race cannot admit both.
        var results = await Task.WhenAll(
            Coordinator(nodeA).TryClaimAsync(
                new ScheduledOccurrence { JobName = jobName, DueTimeUtc = due, DedupeWindow = window }, Ct).AsTask(),
            Coordinator(nodeB).TryClaimAsync(
                new ScheduledOccurrence
                    { JobName = jobName, DueTimeUtc = due.AddMilliseconds(50), DedupeWindow = window }, Ct).AsTask());

        results.Count(claimed => claimed).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task WindowClaim_WaitsForAnOlderNodeHoldingTheBareJobKey(StoreHost kind) {
        var newNode = await fixture.GetHostAsync(kind);
        var jobName = UniqueJob();

        // An older node's window claim locks the bare job name (ADR-0087 rolling-upgrade bridge).
        await using var oldNode = new NpgsqlConnection(newNode.ConnectionString);
        await oldNode.OpenAsync(Ct);
        await using var held = await oldNode.BeginTransactionAsync(Ct);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))",
                         oldNode, held)) {
            lockCommand.Parameters.Add(new NpgsqlParameter { Value = jobName });
            await lockCommand.ExecuteNonQueryAsync(Ct);
        }

        var claim = Coordinator(newNode).TryClaimAsync(
            new ScheduledOccurrence
                { JobName = jobName, DueTimeUtc = DateTimeOffset.UtcNow, DedupeWindow = TimeSpan.FromMinutes(5) },
            Ct).AsTask();
        while (await newNode.ScalarAsync<long>(
                   "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted") == 0) {
            claim.IsCompleted.Should().BeFalse("the new node must queue behind the older node's key");
            await Task.Delay(20, Ct);
        }

        claim.IsCompleted.Should().BeFalse();
        await held.CommitAsync(Ct);
        (await claim).Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Purge_DeletesOnlyClaimsPastRetention(StoreHost kind) {
        var node = await fixture.GetHostAsync(kind);
        var jobName = UniqueJob();
        var options = node.Services.GetRequiredService<SchedulerClaimsOptions>();
        var now = DateTimeOffset.UtcNow;
        var old = new ScheduledOccurrence { JobName = jobName, DueTimeUtc = now - options.ClaimRetention - TimeSpan.FromHours(1) };
        var recent = new ScheduledOccurrence { JobName = jobName, DueTimeUtc = now };
        (await Coordinator(node).TryClaimAsync(old, Ct)).Should().BeTrue();
        (await Coordinator(node).TryClaimAsync(recent, Ct)).Should().BeTrue();

        var purge = new SchedulerClaimPurgeService(
            node.Services.GetRequiredService<IServiceScopeFactory>(),
            options,
            TimeProvider.System,
            NullLogger<SchedulerClaimPurgeService>.Instance);
        (await purge.PurgeAsync(Ct)).Should().BeGreaterThanOrEqualTo(1);

        (await node.ScalarAsync<long>(
                "SELECT count(*) FROM elarion_scheduler_claims WHERE job_name = $1 AND occurrence_utc < $2",
                jobName, now.AddMinutes(-1)))
            .Should().Be(0);
        (await node.ScalarAsync<long>("SELECT count(*) FROM elarion_scheduler_claims WHERE job_name = $1", jobName))
            .Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task TwoSchedulerNodes_RecurringCronJob_ExecutesEachOccurrenceExactlyOnce(StoreHost kind) {
        var database = await fixture.GetHostAsync(kind);
        var jobName = UniqueJob();
        var executions = new ConcurrentDictionary<DateTimeOffset, int>();

        await using var nodeA = fixture.CreatePeer(database, services => AddCountingJob(services, jobName, executions));
        await using var nodeB = fixture.CreatePeer(database, services => AddCountingJob(services, jobName, executions));
        var schedulerA = nodeA.Services.GetRequiredService<InMemoryScheduler>();
        var schedulerB = nodeB.Services.GetRequiredService<InMemoryScheduler>();

        await schedulerA.StartAsync(Ct);
        await schedulerB.StartAsync(Ct);
        try {
            // A one-second cron produces wall-clock-deterministic occurrences on both nodes; give it a few.
            await Task.Delay(TimeSpan.FromSeconds(4), Ct);
        }
        finally {
            await schedulerA.StopAsync(CancellationToken.None);
            await schedulerB.StopAsync(CancellationToken.None);
        }

        executions.Should().NotBeEmpty();
        executions.Count.Should().BeGreaterThanOrEqualTo(2);
        // The claim table is the fence: no occurrence may have executed on both nodes.
        executions.Where(pair => pair.Value != 1).Should().BeEmpty();
    }

    // One full scheduler node: the in-memory scheduler with the PostgreSQL coordinator and a one-second cron job that
    // counts each executed occurrence.
    private static void AddCountingJob(
        IServiceCollection services, string jobName, ConcurrentDictionary<DateTimeOffset, int> executions) {
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(new ScheduledJobDescriptor {
            Name = jobName,
            Schedule = ScheduledJobSchedule.Cron("* * * * * *"),
            InvokeAsync = (_, _, context, _) => {
                executions.AddOrUpdate(context.DueTimeUtc, 1, static (_, count) => count + 1);
                return ValueTask.CompletedTask;
            }
        });
        services.AddElarionScheduler();
    }
}

/// <summary>The scheduler claims fixture: the PostgreSQL coordinator on the SQL session.</summary>
public sealed class PostgreSqlSchedulerClaimsFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlSchedulerClaims();
    }
}
