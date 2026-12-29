using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Elarion.Coordination;

/// <summary>Reads <see cref="NodeHintsOptions"/> from the host's configuration.</summary>
internal sealed class NodeHintsConfiguration(IConfiguration? configuration) : IPostConfigureOptions<NodeHintsOptions> {
    public void PostConfigure(string? name, NodeHintsOptions options) {
        if (configuration is null) return;

        if (configuration[NodeHintsOptions.SeveralNodesKey] is { Length: > 0 } several)
            options.SeveralNodes = bool.TryParse(several, out var value)
                ? value
                : throw new InvalidOperationException(
                    $"The configuration value '{NodeHintsOptions.SeveralNodesKey}' is '{several}'. It is true or false.");

        if (configuration[NodeHintsOptions.ScopeKey] is { Length: > 0 } scope) options.Scope = scope;
        if (configuration[NodeHintsOptions.ConnectionStringKey] is { Length: > 0 } connection) options.ConnectionString = connection;
    }
}
