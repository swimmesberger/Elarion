using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Jobs;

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
}
