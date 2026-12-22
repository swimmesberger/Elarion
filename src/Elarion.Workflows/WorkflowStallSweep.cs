// ELMOD035: the statements join the Jobs module's own jobs table, which JobTables picks at run time from its two sets.
#pragma warning disable ELMOD035

using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Workflows;

/// <summary>
/// Makes the stalled runs due that this build has not replayed yet (spec 0083, FR-032), in each store the job worker
/// serves: when the worker starts, and at each purge after.
/// </summary>
/// <remarks>
/// <para>
/// A stalled run waits, not due, with the identity of the build that stalled it (<see cref="WorkflowBuild"/>). A worker
/// that starts makes due the stalled runs of workflows it knows whose build is not its own, in one statement per store
/// that the partial index of stalled runs serves; the first worker to claim such a run replays it. Code that fits goes on
/// and clears the stall. Code that does not records its own build and the same reason again, at debug level, and stops:
/// a node of the build that stalled a run never makes it due, so a stalled run costs nothing while the build stays.
/// </para>
/// <para>
/// During a rolling deployment a node of the old build may claim the run a new node made due, and stall it again under
/// its own build. The new nodes make it due once more at their next purge (<see cref="JobTimings.PurgeInterval"/>, an
/// hour by default): a replay per hour and new node while both builds run, and none once the old nodes are gone.
/// </para>
/// </remarks>
internal sealed class WorkflowStallSweep(
    WorkflowCatalog catalog,
    WorkflowBuild build,
    TimeProvider time,
    ILogger<WorkflowStallSweep> logger) : IJobStoreUpkeep {
    private readonly string[] _known = catalog.KnownNames;

    /// <inheritdoc />
    public string What => "The sweep of stalled workflow runs";

    /// <inheritdoc />
    public async Task<int> RunAsync(IServiceProvider services, CancellationToken ct) {
        // The application's own store has no workflow tables (FR-007).
        if (_known.Length == 0 || JobStores.ReadsOwnStore(services)) return 0;

        var now = time.GetUtcNow();
        await using var store = JobStores.OpenForCaller(services, services.GetRequiredService<ISqlSession>(),
            services.GetRequiredService<ISqlDatabase>());
        var due = await store.Session.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.Jobs} SET due_on_utc = {now}
                 WHERE state = {JobStates.Waiting} AND due_on_utc > {now} AND id IN (
                     SELECT id FROM elarion_workflow_runs
                     WHERE stalled_on_utc IS NOT NULL AND (stall_build IS NULL OR stall_build <> {build.Id})
                         AND workflow IN {_known})
                 """,
                ct)
            .ConfigureAwait(false);
        if (due > 0)
            logger.LogInformation(
                "{Count} stalled workflow run(s) are due again: this build ({Build}) has not replayed them yet.", due,
                build.Id);
        return due;
    }
}
