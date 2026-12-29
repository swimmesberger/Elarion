using Elarion.Abstractions.Coordination;

namespace Elarion.ClientCommands;

/// <summary>Tells every node, this one included, that a principal may have a new next command.</summary>
internal sealed class ClientCommandWakes(INodeHints hints) {
    /// <summary>The channel of the hints, each the key of a principal.</summary>
    public const string Channel = "elarion_client_commands";

    public void Send(string key) {
        hints.Send(Channel, key);
    }
}
