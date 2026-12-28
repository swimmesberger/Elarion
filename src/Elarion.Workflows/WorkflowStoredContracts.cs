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

    /// <inheritdoc />
    public IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services, CancellationToken cancellationToken) {
        // Where each tenant has a store, a run lives in one of them.
        return WorkflowRunStore.IsOutsideTenant(services)
            ? AsyncEnumerable.Empty<StoredContractRows>()
            : WorkflowReplayCheck.ReadAsync(services, cancellationToken);
    }

    /// <summary>The name of a signal's contract: two workflows may each have a signal of the same name.</summary>
    public static string NameOf(string workflow, string signal) {
        return $"{workflow}/{signal}";
    }
}
