using Elarion;
using Elarion.Settings;
using Elarion.Settings.PostgreSql;
using Elarion.Settings.Sql;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the PostgreSQL <c>LISTEN/NOTIFY</c> change source for Elarion settings.</summary>
public static class SettingsPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Replaces the in-process settings change source with the cross-instance PostgreSQL
    /// <c>LISTEN/NOTIFY</c> source, so a settings write on one node fires <c>IChangeToken</c> watchers — and
    /// everything built on them: <c>ISettingsManager.Watch</c>, the settings <c>IConfiguration</c> provider,
    /// and the live <c>${...}</c> values of schedules and node timers — on every node. Also replaces the settings store's
    /// change notifier with one that publishes on the write's own session, so a write inside the unit of work
    /// is announced only on commit (PostgreSQL <c>NOTIFY</c> is transactional).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">
    /// The connection string of the PostgreSQL database the settings live in, or under a store per tenant the tenant
    /// catalog's; the source opens its own dedicated listen connection there.
    /// </param>
    /// <param name="configure">Optional configuration of <see cref="PostgreSqlSettingsChangeOptions"/>.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// Compose with <c>AddElarionSqlSettings</c> (either order); the host's SQL session must target the same
    /// database as <paramref name="connectionString"/>, which under a store per tenant is the catalog: a write in a
    /// tenant store is then announced on the catalog after its commit (ADR-0166). The multi-instance startup warning
    /// the settings store otherwise logs does not fire once this source is registered.
    /// </remarks>
    public static IServiceCollection AddElarionPostgreSqlSettingsChanges(
        this IServiceCollection services,
        string connectionString,
        Action<PostgreSqlSettingsChangeOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return AddCore(
            services,
            configure,
            provider => new PostgreSqlSettingsChangeSource(
                NpgsqlDataSource.Create(connectionString),
                true,
                provider.GetRequiredService<PostgreSqlSettingsChangeOptions>(),
                provider.GetRequiredService<ILogger<PostgreSqlSettingsChangeSource>>()));
    }

    /// <summary>
    /// The <see cref="NpgsqlDataSource"/> overload of
    /// <see cref="AddElarionPostgreSqlSettingsChanges(IServiceCollection, string, Action{PostgreSqlSettingsChangeOptions}?)"/>
    /// for hosts that already manage a data source; the source borrows it and does not dispose it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="dataSource">The data source of the PostgreSQL database the settings live in.</param>
    /// <param name="configure">Optional configuration of <see cref="PostgreSqlSettingsChangeOptions"/>.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlSettingsChanges(
        this IServiceCollection services,
        NpgsqlDataSource dataSource,
        Action<PostgreSqlSettingsChangeOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dataSource);

        return AddCore(
            services,
            configure,
            provider => new PostgreSqlSettingsChangeSource(
                dataSource,
                false,
                provider.GetRequiredService<PostgreSqlSettingsChangeOptions>(),
                provider.GetRequiredService<ILogger<PostgreSqlSettingsChangeSource>>()));
    }

    private static IServiceCollection AddCore(
        IServiceCollection services,
        Action<PostgreSqlSettingsChangeOptions>? configure,
        Func<IServiceProvider, PostgreSqlSettingsChangeSource> sourceFactory) {
        var options = new PostgreSqlSettingsChangeOptions();
        configure?.Invoke(options);

        services.AddElarionSettings();
        services.TryAddSingleton(options);
        services.TryAddSingleton(sourceFactory);

        // Replace (not TryAdd) the watch/publish seams so this call is authoritative regardless of whether
        // AddElarionSettings/AddElarionSqlSettings ran first.
        services.RemoveAll<ISettingsChangeSource>();
        services.RemoveAll<ISettingsChangePublisher>();
        services.AddSingleton<ISettingsChangeSource>(provider =>
            provider.GetRequiredService<PostgreSqlSettingsChangeSource>());
        services.AddSingleton<ISettingsChangePublisher>(provider =>
            provider.GetRequiredService<PostgreSqlSettingsChangeSource>());

        // The store notifies on the write's session so transactional writes are commit-gated by NOTIFY; a write in a
        // tenant store, whose database no listener hears, is announced on the catalog after its commit (ADR-0166).
        // Scoped and built by a factory: the store that asks for it is the settings store on the SQL session, which
        // registers the after-commit dispatch and the session it needs.
        services.RemoveAll<ISqlSettingsChangeNotifier>();
        services.AddScoped<ISqlSettingsChangeNotifier>(static provider =>
            new PostgreSqlTransactionalSettingsChangeNotifier(
                provider.GetRequiredService<PostgreSqlSettingsChangeOptions>(),
                new SessionSettingsChangeNotifier(
                    provider.GetRequiredService<SettingsChangeDispatch>(),
                    provider.GetRequiredService<ISqlSessionEnlistment>()),
                provider.GetService<ISqlCatalogSession>()));

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, PostgreSqlSettingsChangeListener>());

        return services;
    }
}
