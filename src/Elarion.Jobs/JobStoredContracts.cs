using System.Runtime.CompilerServices;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Jobs;
using Elarion.Sql;

namespace Elarion.Jobs;

/// <summary>
/// The jobs whose handlers the modules declare. The job of a workflow's schedule is not among them: its name and its command
/// are those of the workflow, which says so itself.
/// </summary>
internal sealed class JobStoredContracts(IEnumerable<JobDescriptor> jobs) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. jobs.Distinct().Select(static job => new StoredContract {
            Kind = StoredContractKinds.Jobs, Name = job.Name, Aliases = job.Aliases, Module = job.Module, PayloadType = job.CommandType,
            IsHandled = true
        })
    ];

    /// <inheritdoc />
    /// <remarks>A job that waits is a message, which the queue reads. Here is what else has a former name: jobs that ended, and schedules.</remarks>
    public async IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        var known = Contracts.SelectMany(static job => job.Aliases.Prepend(job.Name)).ToArray();
        if (known.Length == 0) yield break;

        await using var store = JobStores.OpenForCaller(services);
        var names = await store.Session.QueryAsync<EndedJobs>(
                $"""
                 SELECT name, count(*) AS ended FROM {store.Tables.Jobs} WHERE state <> {JobStates.Open} AND name IN {known} GROUP BY name
                 UNION ALL SELECT name, 1 AS ended FROM {store.Tables.Schedules} WHERE renamed_to IS NULL AND name IN {known}
                 """, cancellationToken)
            .ConfigureAwait(false);
        foreach (var name in names) yield return new StoredContractRows { Kind = StoredContractKinds.Jobs, Name = name.Name, Ended = name.Ended };
    }
}

/// <summary>How many jobs of a name ended, or its one schedule.</summary>
[SqlRecord]
internal sealed partial record EndedJobs {
    public required string Name { get; init; }
    public required long Ended { get; init; }
}
