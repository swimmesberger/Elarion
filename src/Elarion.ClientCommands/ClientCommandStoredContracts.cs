using System.Runtime.CompilerServices;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.MultiTenancy;
using Elarion.AmbientTenant;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.ClientCommands;

/// <summary>The declared client commands, with what the client brings back.</summary>
internal sealed class ClientCommandStoredContracts(IEnumerable<ClientCommandDescriptor> commands) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. commands.Distinct().Select(static command => new StoredContract {
            Kind = StoredContractKinds.ClientCommands, Name = command.Name, PayloadType = command.Type, ResultType = command.ResultType
        })
    ];

    // The client reads the command and not this build, so only its name is looked at.
    /// <inheritdoc />
    public async IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        // Where each tenant has a store, a command is in the store of its principal's tenant.
        if (TenantLabel.Read(services) is null && services.GetService(typeof(IStoreLoop)) is not null) yield break;

        await foreach (var names in services.GetRequiredService<ICommandLedger<ClientCommandLayer>>().CountAsync(cancellationToken)
                           .ConfigureAwait(false))
            yield return new StoredContractRows {
                Kind = StoredContractKinds.ClientCommands, Name = names.Name, Open = names.Open, Ended = names.Ended
            };
    }
}
