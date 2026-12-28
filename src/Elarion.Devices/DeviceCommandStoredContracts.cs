using System.Runtime.CompilerServices;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.MultiTenancy;
using Elarion.AmbientTenant;
using Elarion.ClientCommands;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices;

/// <summary>The declared commands of the devices, each under the kind of the devices that know it.</summary>
internal sealed class DeviceCommandStoredContracts(IEnumerable<DeviceCommandDescriptor> commands) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. commands.Distinct().Select(static command => new StoredContract {
            Kind = StoredContractKinds.ClientCommands, Name = NameOf(command.Kind, command.Name), PayloadType = command.Type,
            ResultType = command.ResultType
        })
    ];

    /// <inheritdoc />
    public async IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        // Where each tenant has a store, a command is in the store of its principal's tenant.
        if (TenantLabel.Read(services) is null && services.GetService(typeof(IStoreLoop)) is not null) yield break;

        // The label of a device's command is the kind of the device.
        await foreach (var names in services.GetRequiredService<ICommandLedger<DeviceCommandLayer>>().CountAsync(cancellationToken)
                           .ConfigureAwait(false))
            yield return new StoredContractRows {
                Kind = StoredContractKinds.ClientCommands, Name = NameOf(names.Label, names.Name), Open = names.Open, Ended = names.Ended
            };
    }

    private static string NameOf(string? kind, string name) {
        return $"{kind}/{name}";
    }
}
