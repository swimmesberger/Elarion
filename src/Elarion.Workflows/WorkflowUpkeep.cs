using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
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
/// What a node that runs messages does for the runs when it starts and once an hour, in each store it serves: it makes the
/// stalled runs go on that this build has not replayed yet (spec 0083, FR-032), and deletes the ended runs past their
/// retention.
/// </summary>
/// <remarks>
/// <para>
/// A stalled run has no message, and its row names the build that stalled it (<see cref="WorkflowBuild"/>). The first worker
/// that claims the message this sends replays the run. Code that fits goes on and clears the stall. Code that does not
/// records its own build and the same reason again, at debug level, and stops: a node of the build that stalled a run never
/// wakes it, so a stalled run costs nothing while the build stays.
/// </para>
/// <para>
/// During a rolling deployment a node of the old build may claim the message a new node sent, and stall the run again under
/// its own build. The new nodes send another at their next upkeep: a replay per hour and new node while both builds run, and
/// none once the old nodes are gone.
/// </para>
/// </remarks>
internal sealed class WorkflowUpkeep(
    IServiceScopeFactory scopes,
    WorkflowCatalog catalog,
    WorkflowBuild build,
    IOptionsMonitor<WorkflowsOptions> options,
    IOptions<QueuesOptions> queues,
    TimeProvider time,
    ILogger<WorkflowUpkeep> logger,
    IStoreLoop? stores = null) : BackgroundService {
    private const int BatchSize = 500;

    /// <summary>How often the upkeep runs after the start of the node.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly string[] _known = catalog.KnownNames;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!queues.Value.RunWorker) return;

        using var timer = OwnFlow.Start(time, static clock => new PeriodicTimer(Interval, clock));
        do {
            try {
                await RunAsync(stoppingToken).ConfigureAwait(false);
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

    /// <summary>Runs the upkeep once in every store the node serves.</summary>
    public Task RunAsync(CancellationToken ct) {
        return EveryStore.RunAsync(stores, scopes, async (store, token) => {
            await WakeStalledAsync(store, token).ConfigureAwait(false);
            await PurgeAsync(store, token).ConfigureAwait(false);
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
                         AND (stall_build IS NULL OR stall_build <> {build.Id}) AND workflow IN {_known}
                     """, ct)
                .ConfigureAwait(false);
        foreach (var id in stalled) {
            await using var scope = store.CreateAsyncScope();
            var runs = scope.ServiceProvider.GetRequiredService<WorkflowRunStore>();
            await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
            if (await runs.LockAsync(id, ct).ConfigureAwait(false) is { IsOpen: true } run) {
                await runs.WakeAsync(run, ct).ConfigureAwait(false);
                // The message is a new row, which a cancel in a REPEATABLE READ transaction that began before does not see: it would
                // end the run while an advance goes on. A new version of the run's row makes PostgreSQL refuse that cancel.
                await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                    $"UPDATE elarion_workflow_runs SET stalled_on_utc = stalled_on_utc WHERE id = {id}", ct).ConfigureAwait(false);
            }

            await unit.CommitAsync(ct).ConfigureAwait(false);
        }

        if (stalled.Count > 0)
            logger.LogInformation(
                "{Count} stalled workflow run(s) are due again: this build ({Build}) has not replayed them yet.",
                stalled.Count, build.Id);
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
