using Elarion.Abstractions.Contracts;

namespace Elarion.DurableObjects;

/// <summary>The states of the composed durable objects.</summary>
internal sealed class DurableObjectStoredContracts(DurableObjectCatalog catalog) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. catalog.All.Select(static durable => new StoredContract {
            Kind = StoredContractKinds.Objects, Name = durable.Name, Module = durable.Module, PayloadType = durable.StateType
        })
    ];
}
