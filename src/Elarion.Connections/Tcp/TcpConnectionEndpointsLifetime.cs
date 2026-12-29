using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Elarion.Connections.Tcp;

/// <summary>
/// Forwards host lifetime to the singleton manager. A separate type (rather than registering the manager
/// itself) so <c>TryAddEnumerable</c> can deduplicate by implementation type while the hosted instance is
/// the same one apps resolve to apply endpoints.
/// </summary>
internal sealed class TcpConnectionEndpointsLifetime(TcpConnectionEndpoints endpoints) : IHostedService {
    public Task StartAsync(CancellationToken cancellationToken) {
        return ((IHostedService)endpoints).StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return ((IHostedService)endpoints).StopAsync(cancellationToken);
    }
}
