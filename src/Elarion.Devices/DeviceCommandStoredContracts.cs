using Elarion.Abstractions.Contracts;

namespace Elarion.Devices;

/// <summary>The declared commands of the devices, each under the kind of the devices that know it.</summary>
internal sealed class DeviceCommandStoredContracts(IEnumerable<DeviceCommandDescriptor> commands) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. commands.Distinct().Select(static command => new StoredContract {
            Kind = StoredContractKinds.ClientCommands, Name = $"{command.Kind}/{command.Name}", PayloadType = command.Type,
            ResultType = command.ResultType
        })
    ];
}
