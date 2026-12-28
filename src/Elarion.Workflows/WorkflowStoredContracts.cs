using Elarion.Abstractions.Contracts;

namespace Elarion.Workflows;

/// <summary>The inputs of the composed workflows and the values of their signals, which a run keeps until it takes them.</summary>
internal sealed class WorkflowStoredContracts(WorkflowCatalog catalog) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. catalog.Workflows.Select(static workflow => new StoredContract {
            Kind = StoredContractKinds.Workflows, Name = workflow.Name, Aliases = workflow.Aliases, Module = workflow.Module,
            PayloadType = workflow.InputType
        }),
        .. catalog.Workflows.SelectMany(static workflow => workflow.Signals.Select(signal => new StoredContract {
            Kind = StoredContractKinds.Signals, Name = NameOf(workflow.Name, signal.Name),
            Aliases = [.. workflow.Aliases.Select(alias => NameOf(alias, signal.Name))], Module = workflow.Module,
            PayloadType = signal.ValueType
        }))
    ];

    private static string NameOf(string workflow, string signal) {
        return $"{workflow}/{signal}";
    }
}
