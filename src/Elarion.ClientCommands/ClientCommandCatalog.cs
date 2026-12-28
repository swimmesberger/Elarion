using System.Collections.Frozen;
using Elarion.Abstractions.Connections;
using Microsoft.Extensions.Hosting;

namespace Elarion.ClientCommands;

/// <summary>
/// The client commands the modules of the host declare. It is a hosted service only so that a name declared twice stops the host
/// at its start and not at the first send.
/// </summary>
internal sealed class ClientCommandCatalog : IHostedService {
    private readonly FrozenDictionary<Type, ClientCommandDescriptor> _byType;

    public ClientCommandCatalog(IEnumerable<ClientCommandDescriptor> declared) {
        var byType = new Dictionary<Type, ClientCommandDescriptor>();
        var byName = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var command in declared) {
            byType[command.Type] = command;
            if (byName.TryGetValue(command.Name, out var other) && other != command.Type)
                throw new InvalidOperationException(
                    $"The client command '{command.Name}' is declared twice, by {other} and by {command.Type}. Name one of them "
                    + "differently.");
            byName[command.Name] = command.Type;
        }

        _byType = byType.ToFrozenDictionary();
    }

    public ClientCommandDescriptor Get(Type type) {
        return _byType.GetValueOrDefault(type) ?? throw new InvalidOperationException(
            $"{type} is no declared client command of this host. Mark it [ClientCommand] in the namespace of a module that is "
            + "switched on.");
    }

    public Task StartAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
