using Elarion;
using Elarion.Migrations;
using Elarion.Settings;
using Elarion.Settings.Sql;
using Elarion.Settings.Sql.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Wires the durable settings store on the SQL session (ADR-0145): it replaces the in-process store with the
/// database one, whose changes are told with their commit, and registers the migration stream that creates its table.
/// </summary>
public static class SqlSettingsServiceCollectionExtensions {
    /// <summary>
    /// Registers the durable settings store and its migration stream <c>Elarion.Settings</c>.
    /// </summary>
    /// <remarks>
    /// The host registers its database for the SQL session (<c>AddElarionPostgreSql</c> or <c>AddElarionSqlite</c>),
    /// with or without EF Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>), which creates
    /// <c>elarion_settings</c>. A write inside the unit of work commits with the handler's writes, and the
    /// watchers hear of it with that commit: on every node when the host says that it has several
    /// (<c>Elarion:SeveralNodes</c>).
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionSqlSettings(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionSettings();
        services.RemoveAll<ISettingsStore>();
        services.AddScoped<ISettingsStore, SqlSettingsStore>();

        StoreDatabase.AddStream(services, SettingsMigrations.Stream);
        services.AddCodeMigration<SettingsTableMigration>();

        return services;
    }
}
