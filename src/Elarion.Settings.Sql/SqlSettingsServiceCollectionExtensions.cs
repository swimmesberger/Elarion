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
/// Wires the durable settings store on the SQL session (ADR-0145): it replaces the in-process store with the
/// database one, announces changes after commit, and registers the migration stream that creates its table.
/// </summary>
public static class SqlSettingsServiceCollectionExtensions {
    /// <summary>
    /// Registers the durable settings store, its after-commit change dispatch, and its migration stream
    /// <c>Elarion.Settings</c>.
    /// </summary>
    /// <remarks>
    /// The host registers its database for the SQL session (<c>AddElarionPostgreSql</c> or <c>AddElarionSqlite</c>),
    /// with or without EF Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>), which creates
    /// <c>elarion_settings</c>. A write inside the unit of work commits with the handler's writes. Change notification
    /// stays in process until a cross-instance source is registered (<c>AddElarionPostgreSqlSettingsChanges</c>); the
    /// host logs a warning at start while it is not.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionSqlSettings(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionSettings();
        services.RemoveAll<ISettingsStore>();
        services.AddScoped<ISettingsStore, SqlSettingsStore>();

        // How the store signals a successful write: by default through the in-process publisher, at once outside a
        // transaction and after commit inside one. A backend-aware source (PostgreSQL LISTEN/NOTIFY) replaces the
        // notifier with one whose delivery the database commit-gates. Scoped, so it shares the scope's buffer.
        services.TryAddScoped<ISqlSettingsChangeNotifier, SessionSettingsChangeNotifier>();
        services.TryAddScoped<SettingsChangeDispatch>();

        // Surface the single-instance-notification limitation of the durable store + in-process source at runtime.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, MultiInstanceChangeNotificationWarning>());

        StoreDatabase.AddStream(services, SettingsMigrations.Stream);
        services.AddCodeMigration<SettingsTableMigration>();

        return services;
    }
}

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
                "will not reach other nodes' watchers or scheduler until they restart. Register a cross-instance " +
                "ISettingsChangeSource (Postgres LISTEN/NOTIFY, Redis) to propagate changes across nodes.");

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
