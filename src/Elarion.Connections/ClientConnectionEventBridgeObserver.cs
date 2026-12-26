using Elarion.Abstractions.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Connections;

/// <summary>
/// Forwards lifecycle edges to the singleton bridge. A separate type (rather than registering the bridge
/// itself) so <c>TryAddEnumerable</c> can deduplicate by implementation type and the observer resolves the
/// same instance adapters use for <see cref="ClientConnectionEventBridge.SubscribeAsync"/>.
/// </summary>
internal sealed class ClientConnectionEventBridgeObserver(ClientConnectionEventBridge bridge)
    : IClientConnectionObserver {
    public ValueTask OnConnectedAsync(IClientConnectionSink connection, CancellationToken ct = default) {
        return bridge.OnConnectedAsync(connection, ct);
    }

    public ValueTask OnDisconnectedAsync(ClientConnection connection, ClientConnectionEnd end,
        CancellationToken ct = default) {
        return bridge.OnDisconnectedAsync(connection, end, ct);
    }

    public ValueTask OnIdentityPromotedAsync(
        ClientConnection previous,
        ClientConnection current,
        CancellationToken ct = default) {
        return bridge.OnIdentityPromotedAsync(previous, current, ct);
    }
}
