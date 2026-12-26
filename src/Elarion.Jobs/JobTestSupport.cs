using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Elarion.Jobs;

/// <summary>
/// The job store's side of the test support (spec 0068, FR-049): the list reads the store on the session it is given, the
/// drain is the queue's, for the messages of jobs, and the schedules start through the code of the node's upkeep.
/// </summary>
internal sealed class JobTestSupport(IServiceProvider services) : IJobTestSupport {
    /// <inheritdoc />
    public async Task<IReadOnlyList<JobListing>> ListAsync(IServiceProvider scope, Type commandType, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(commandType);
        var catalog = scope.GetRequiredService<JobCatalog>();
        var descriptor = catalog.For(commandType);
        var json = scope.GetRequiredService<IElarionJsonSerialization>().Options;
        IReadOnlyCollection<string> names = [descriptor.Name, .. descriptor.Aliases];
        // The scope's store, as IJobs reads: where the host keeps stores apart, one in no tenant reads the application's own.
        await using var store = JobStores.OpenForCaller(scope);
        var rows = await store.Session.QueryAsync<JobRow>(
                $"SELECT {JobTables.Columns} FROM {store.Tables.Jobs} WHERE name IN {names} ORDER BY enqueued_on_utc, id",
                ct)
            .ConfigureAwait(false);
        var infos = await JobRecords.DescribeAsync(store, catalog, rows, ct).ConfigureAwait(false);
        var listings = new List<JobListing>(rows.Count);
        foreach (var (row, info) in rows.Zip(infos)) {
            object command;
            try {
                command = descriptor.Deserialize(row.Command, json);
            }
            catch (Exception ex) {
                throw new InvalidOperationException(
                    $"The stored command of the job {row.Id} ('{row.Name}') cannot be read as {commandType.Name}: {ex.Message}",
                    ex);
            }

            listings.Add(new JobListing(info, command));
        }

        return listings;
    }

    /// <inheritdoc />
    public async Task<string?> ReadStateAsync(IServiceProvider scope, Guid jobId, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        await using var store = JobStores.OpenForCaller(scope);
        return await store.Session.QueryValueOrDefaultAsync<string?>(
                $"SELECT saved_state FROM {store.Tables.Jobs} WHERE id = {jobId}", ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobAttemptReport>> RunDueAsync(IServiceScopeFactory scopes, int maxRuns, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scopes);
        RefuseBesideWorker("The due jobs cannot run on the test");
        services.GetRequiredService<JobRetryPolicies>().Validate("The due jobs cannot run:");
        var catalog = services.GetRequiredService<JobCatalog>();
        string[] names = [.. catalog.All.SelectMany(JobMessages.NamesOf)];
        List<JobAttemptReport> attempts = [];
        await services.GetRequiredService<IQueueTestSupport>().RunDueAsync(scopes, maxRuns, ct, names, async call => {
            await using var scope = scopes.CreateAsyncScope();
            // In no tenant's scope: the drain runs the jobs of every tenant of the store.
            await using var store = JobStores.Open(scope.ServiceProvider, JobStores.ReadsOwnStore(scope.ServiceProvider), noTenant: true);
            if (await JobRecords.FindAsync(store, call.Ids[0], null, ct).ConfigureAwait(false) is not { } row) return;

            var job = (await JobRecords.DescribeAsync(store, catalog, [row], ct).ConfigureAwait(false))[0];
            attempts.Add(new JobAttemptReport {
                Job = job, Command = call.Request, Attempt = job.Attempts,
                // What ended it may be more than what its handler answered, as at a limit.
                Error = job.State is JobState.Failed or JobState.Interrupted ? job.LastError : JobErrors.Of(call.Error),
                Postponed = call.Error is { } error && AppError.TryGetRetryAfter(error, out _) && job.Postponement is { Waits: true }
            });
        }).ConfigureAwait(false);
        return attempts;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> StartDueSchedulesAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scopes);
        RefuseBesideWorker("The schedules cannot start on the test");
        using var upkeep = ActivatorUtilities.CreateInstance<JobUpkeep>(services);
        upkeep.Validate("The schedules cannot start:");
        return await upkeep.StartDueSchedulesAsync(scopes, ct).ConfigureAwait(false);
    }

    // The host's own worker would run the same jobs at the same time; which one ran a job would be chance.
    private void RefuseBesideWorker(string refusal) {
        if (services.GetRequiredService<IOptions<QueuesOptions>>().Value.RunWorker)
            throw new InvalidOperationException(
                refusal + ": the host runs its own queue worker, which would race the test for them. Set "
                + "Elarion:Queues:RunWorker to false in the host under test (QueuesOptions.RunWorker).");
    }
}
