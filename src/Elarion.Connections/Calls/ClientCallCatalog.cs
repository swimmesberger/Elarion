using System.Collections.Frozen;
using Elarion.Abstractions.Connections;
using Microsoft.Extensions.Hosting;

namespace Elarion.Connections;

/// <summary>
/// The client calls the modules of the host declare. It is a hosted service only so that a name declared twice stops the
/// host at its start and not at the first call.
/// </summary>
internal sealed class ClientCallCatalog : IHostedService {
    private readonly FrozenDictionary<Type, ClientCallDescriptor> _byType;
    private readonly FrozenDictionary<string, ClientCallDescriptor> _byName;

    public ClientCallCatalog(IEnumerable<ClientCallDescriptor> declared) {
        var byType = new Dictionary<Type, ClientCallDescriptor>();
        var byName = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var call in declared) {
            byType[call.CallType] = call;
            if (byName.TryGetValue(call.Name, out var other) && other != call.CallType)
                throw new InvalidOperationException(
                    $"The client call '{call.Name}' is declared twice, by {other} and by {call.CallType}. Name one of them "
                    + "differently.");
            byName[call.Name] = call.CallType;
        }

        _byType = byType.ToFrozenDictionary();
        _byName = _byType.Values.ToFrozenDictionary(static call => call.Name, StringComparer.Ordinal);
    }

    public ClientCallDescriptor Get(Type type) {
        return _byType.GetValueOrDefault(type) ?? throw new InvalidOperationException(
            $"{type} is no declared client call of this host. Mark it [ClientCall] in the namespace of a module that is "
            + "switched on.");
    }

    /// <summary>The call with this name, or null: another node can run a newer application than this one.</summary>
    public ClientCallDescriptor? Find(string name) {
        return _byName.GetValueOrDefault(name);
    }

    public Task StartAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
