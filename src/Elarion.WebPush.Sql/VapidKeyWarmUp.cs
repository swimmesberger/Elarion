using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.WebPush.Sql.Migrations;
using Elarion.WebPush.Sql.Migrations.Keys;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.WebPush.Sql;

/// <summary>
/// Resolves the VAPID key pair at host start, so its first-use generation and insert never run inside a request's
/// unit of work — where, on SQLite, the insert on the key store's own session would wait for the request's write lock.
/// </summary>
internal sealed class VapidKeyWarmUp(IVapidKeyProvider keys, ILogger<VapidKeyWarmUp> logger) : IHostedService {
    public async Task StartAsync(CancellationToken cancellationToken) {
        try {
            await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
            // Not fatal: the provider retries on first use. Typically the schema is created after the host starts.
            logger.LogWarning(ex, "Could not resolve the Web Push VAPID key pair at start; it is resolved on first use.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
