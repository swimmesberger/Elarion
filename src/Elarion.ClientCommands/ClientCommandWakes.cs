using Elarion.Sql;

namespace Elarion.ClientCommands;

/// <summary>Tells every node, this one included, that a principal may have a new next command.</summary>
internal sealed class ClientCommandWakes(ISqlHints? hints = null) {
    /// <summary>The channel of the hints, each the key of a principal.</summary>
    public const string Channel = "elarion_client_commands";

    /// <summary>Set by the one <see cref="ClientCommandWatches"/>.</summary>
    public Action<string>? Woken { get; set; }

    public void Send(string key) {
        if (hints is null) Woken?.Invoke(key);
        else hints.Send(Channel, key);
    }
}
