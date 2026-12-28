using Elarion.Abstractions.Protection;
using Elarion.Webhooks.GuardedHttp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Webhooks;

/// <summary>Refuses the start of a host with an option that cannot be used, two events of one name, or no way to keep a secret.</summary>
internal sealed class WebhookStart(IServiceProvider services) : IHostedService {
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) {
        // Building each of them refuses what it cannot use.
        _ = services.GetRequiredService<GuardedHttpRules>();
        // Without an event there is no endpoint, and no secret to keep.
        if (services.GetRequiredService<WebhookCatalog>().All.Count > 0 && services.GetService<IColumnProtector>() is null)
            throw new InvalidOperationException(
                "This host sends webhooks and protects no columns, so it cannot keep the secret of an endpoint. Reference Elarion.DataProtection, or "
                + "register an IColumnProtector.");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
