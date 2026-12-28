using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Hosting;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.StoreLoop;
using Elarion.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Workflows;

/// <summary>
/// What a node that runs messages does for the runs in each store it serves: when it starts and every minute it makes the
/// stalled runs go on that this build has not replayed yet (spec 0083, FR-032; spec 0161, FR-032), and when it starts and
/// every hour it deletes the ended runs past their retention.
/// </summary>
/// <remarks>
/// <para>
/// A stalled run has no message, and its row names the build that stalled it (<see cref="BuildIdentity"/>). The first worker
/// that claims the message this sends replays the run. Code that fits goes on and clears the stall. Code that does not
/// records its own build and the same reason again, at debug level, and stops: a node of the build that stalled a run never
/// wakes it, so a stalled run costs nothing while the build stays.
/// </para>
/// <para>
/// During a rolling deployment a node of the old build may claim the message a new node sent, and stall the run again under
/// its own build. The new nodes send another a minute later: a replay per minute while both builds run, and none once the
/// old nodes are gone.
/// </para>
/// </remarks>
internal sealed class WorkflowUpkeep(
    IServiceScopeFactory scopes,
    WorkflowCatalog catalog,
    BuildIdentity build,
    IOptionsMonitor<WorkflowsOptions> options,
    IOptions<QueuesOptions> queues,
    TimeProvider time,
    ILogger<WorkflowUpkeep> logger,
    IStoreLoop? stores = null) : BackgroundService {
    private const int BatchSize = 500;

    /// <summary>How often a node looks for runs another build stalled: a run waits in a rolling deployment as long as a message does.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    // The ended runs are deleted once an hour.
    private const int RoundsPerPurge = 60;

    private readonly string[] _known = catalog.KnownNames;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!queues.Value.RunWorker) return;

        using var timer = OwnFlow.Start(time, static clock => new PeriodicTimer(Interval, clock));
        var round = 0;
        do {
            try {
                await RunAsync(stoppingToken, purges: round++ % RoundsPerPurge == 0).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                return;
            }
            catch (Exception ex) {
                // A database that is away for a moment must not end the upkeep.
                logger.LogError(ex, "The upkeep of the workflow runs failed; it runs again in {Interval}.", Interval);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>Runs the upkeep once in every store the node serves; <paramref name="purges"/> says whether it deletes ended runs.</summary>
    public Task RunAsync(CancellationToken ct, bool purges = true) {
        return EveryStore.RunAsync(stores, scopes, async (store, token) => {
            await WakeStalledAsync(store, token).ConfigureAwait(false);
            if (purges) await PurgeAsync(store, token).ConfigureAwait(false);
        }, logger, "The upkeep of the workflow runs", ct);
    }

    private async Task WakeStalledAsync(IServiceScopeFactory store, CancellationToken ct) {
        if (_known.Length == 0) return;

        List<Guid> stalled;
        await using (var scope = store.CreateAsyncScope())
            stalled = await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryValuesAsync<Guid>(
                    $"""
                     SELECT id FROM elarion_workflow_runs
                     WHERE stalled_on_utc IS NOT NULL AND state = {WorkflowRunStates.Running}
                         AND (stall_build IS NULL OR stall_build <> {build.Value}) AND workflow IN {_known}
                     """, ct)
                .ConfigureAwait(false);
        foreach (var id in stalled) {
            await using var scope = store.CreateAsyncScope();
            var runs = scope.ServiceProvider.GetRequiredService<WorkflowRunStore>();
            await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
            if (await runs.LockAsync(id, ct).ConfigureAwait(false) is { IsOpen: true } run)
                await runs.WakeAsync(run, ct).ConfigureAwait(false);
            await unit.CommitAsync(ct).ConfigureAwait(false);
        }

        if (stalled.Count > 0)
            logger.LogInformation(
                "{Count} stalled workflow run(s) are due again: this build ({Build}) has not replayed them yet.",
                stalled.Count, build.Value);
    }

    private async Task PurgeAsync(IServiceScopeFactory store, CancellationToken ct) {
        var now = time.GetUtcNow();
        var succeededBefore = now - options.CurrentValue.SucceededRetention;
        var failedBefore = now - options.CurrentValue.FailedRetention;
        await using var scope = store.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var purged = 0;
        int deleted;
        do {
            deleted = await session.ExecuteAsync(
                    $"""
                     DELETE FROM elarion_workflow_runs WHERE id IN (
                         SELECT id FROM elarion_workflow_runs
                         WHERE ended_on_utc IS NOT NULL
                             AND (state = {WorkflowRunStates.Failed} AND ended_on_utc < {failedBefore}
                                 OR state <> {WorkflowRunStates.Failed} AND ended_on_utc < {succeededBefore})
                         ORDER BY ended_on_utc
                         LIMIT {BatchSize})
                     """, ct)
                .ConfigureAwait(false);
            purged += deleted;
        } while (deleted == BatchSize);

        if (purged > 0) logger.LogInformation("Deleted {Count} ended workflow run(s) past their retention.", purged);
    }
}
