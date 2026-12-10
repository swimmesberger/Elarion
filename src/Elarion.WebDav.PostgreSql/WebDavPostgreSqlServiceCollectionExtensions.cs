using Elarion;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.WebDav;
using Elarion.WebDav.PostgreSql;
using Elarion.WebDav.PostgreSql.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the PostgreSQL published-collection store on the SQL session (ADR-0111, ADR-0145).</summary>
public static class WebDavPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers the WebDAV core (<see cref="WebDavServiceCollectionExtensions.AddElarionWebDav"/>) with the durable
    /// <see cref="IDavCollectionStore"/> on the scope's SQL session, replacing any other store, and the migration stream
    /// <c>Elarion.WebDav</c> that creates its tables.
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>), which creates
    /// <c>elarion_dav_collections</c>, <c>elarion_dav_objects</c> and <c>elarion_dav_changes</c>. The store is scoped:
    /// a publish joins the request's unit of work, so it commits and rolls back with the handler's writes.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The section holding the <see cref="WebDavOptions"/> keys, or <see langword="null"/>.</param>
    /// <param name="configure">Adjusts the options after binding.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlWebDav(this IServiceCollection services,
        IConfiguration? configuration = null, Action<WebDavOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionWebDav(configuration, configure);
        services.TryAddSingleton(TimeProvider.System);
        services.RemoveAll<IDavCollectionStore>();
        services.AddScoped<IDavCollectionStore, PostgreSqlDavCollectionStore>();

        StoreDatabase.AddStream(services, WebDavMigrations.Stream);
        services.AddCodeMigration<DavStoreTablesMigration>();
        return services;
    }
}
