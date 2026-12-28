using Elarion.Migrations;
using Elarion.Settings.InProcess;
using Elarion.Settings.Sql.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Settings.Sql;

/// <summary>
/// Warns at host start when the durable settings store runs with the in-process change source, whose notifications
/// do not cross process boundaries.
/// </summary>
internal sealed class MultiInstanceChangeNotificationWarning(
    ISettingsChangeSource changeSource,
    ILogger<MultiInstanceChangeNotificationWarning> logger) : IHostedService {
    public Task StartAsync(CancellationToken cancellationToken) {
        if (changeSource is InProcessSettingsChangeSource)
            logger.LogWarning(
                "Elarion settings use the durable database store with the in-process change source: change " +
                "notifications are single-instance, so in a multi-node deployment a settings change on one node " +
                "will not reach other nodes' watchers, schedules or node timers until they restart. Register a " +
                "cross-instance ISettingsChangeSource (Postgres LISTEN/NOTIFY, Redis) to propagate changes across nodes.");

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
