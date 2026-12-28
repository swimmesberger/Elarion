using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Contracts;

namespace Elarion.ClientCommands;

/// <summary>The declared client commands: what a client is told, and what it brings back.</summary>
internal sealed class ClientCommandStoredContracts(IEnumerable<ClientCommandDescriptor> commands) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. commands.Distinct().Select(static command => new StoredContract {
            Kind = StoredContractKinds.ClientCommands, Name = command.Name, PayloadType = command.Type, ResultType = command.ResultType
        })
    ];
}
