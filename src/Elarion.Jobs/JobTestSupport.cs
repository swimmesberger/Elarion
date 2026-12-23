using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Resilience;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Substitution;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Elarion.Jobs;

/// <summary>
/// The job store's side of the test support (spec 0068, FR-049): the list reads the store on the session it is given,
/// and the drain runs a worker of its own, made for the call and never hosted, through the hosted worker's code.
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
        await using var store = JobStores.Open(scope, scope.GetRequiredService<ISqlSession>(),
            scope.GetRequiredService<ISqlDatabase>(), JobStores.ReadsOwnStore(scope));
        var rows = await store.Session.QueryAsync<JobRow>(
                $"SELECT {JobStatements.Columns} FROM {store.Tables.Jobs} WHERE name IN {names} ORDER BY enqueued_on_utc, id",
                ct)
            .ConfigureAwait(false);
        var listings = new List<JobListing>(rows.Count);
        foreach (var row in rows) {
            object command;
            try {
                command = descriptor.Deserialize(row.Command, json);
            }
            catch (Exception ex) {
                throw new InvalidOperationException(
                    $"The stored command of the job {row.Id} ('{row.Name}') cannot be read as {commandType.Name}: {ex.Message}",
                    ex);
            }

            listings.Add(new JobListing(row.ToInfo(catalog), command));
        }

        return listings;
    }

    /// <inheritdoc />
    public async Task<string?> ReadStateAsync(IServiceProvider scope, Guid jobId, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        await using var store = JobStores.Open(scope, scope.GetRequiredService<ISqlSession>(),
            scope.GetRequiredService<ISqlDatabase>(), JobStores.ReadsOwnStore(scope));
        return await store.Session.QueryValueOrDefaultAsync<string?>(
                $"SELECT saved_state FROM {store.Tables.Jobs} WHERE id = {jobId}", ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobAttemptReport>> RunDueAsync(IServiceScopeFactory scopes, int maxRuns,
        CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scopes);
        using var worker = Worker(scopes, "The due jobs cannot run on the test");
        return await worker.DrainAsync(scopes, maxRuns, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> StartDueSchedulesAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scopes);
        using var worker = Worker(scopes, "The schedules cannot start on the test");
        return await worker.StartDueSchedulesAsync(scopes, ct).ConfigureAwait(false);
    }

    // A worker made for the call and never hosted, refused beside the host's own.
    private JobWorker Worker(IServiceScopeFactory scopes, string refusal) {
        // The host's own worker would claim the same jobs at the same time; which one ran a job would be chance.
        if (services.GetService<JobWorker>() is not null)
            throw new InvalidOperationException(
                refusal + ": the host runs its own job worker, which would race the test for them. Set "
                + "Elarion:Jobs:RunWorker to false in the host under test (JobsOptions.RunWorker).");

        return new JobWorker(
            scopes,
            services.GetRequiredService<JobCatalog>(),
            services.GetRequiredService<IOptionsMonitor<JobsOptions>>(),
            services.GetRequiredService<JobTimings>(),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<JobWakeUp>(),
            services.GetRequiredService<IElarionJsonSerialization>(),
            services.GetService<ILogger<JobWorker>>() ?? NullLogger<JobWorker>.Instance,
            services.GetServices<ResiliencePolicyMetadataRegistration>(),
            services.GetServices<IConcurrencyFailureClassifier>(),
            services.GetService<IStoreLoop>(),
            services.GetService<IVariableSource>(),
            ownStoreTables: services.GetService<JobsOwnStoreTables>(),
            endCount: services.GetService<IJobEndCount>(),
            roles: services.GetService<IRoleLeaseRegistry>()) { IsTestDrain = true };
    }
}
