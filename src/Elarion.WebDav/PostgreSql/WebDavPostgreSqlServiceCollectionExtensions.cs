using Elarion.WebDav;
using Elarion.WebDav.PostgreSql;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the PostgreSQL published-collection store on the SQL session (ADR-0111, ADR-0145).</summary>
public static class WebDavPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers the WebDAV core (<see cref="WebDavServiceCollectionExtensions.AddElarionWebDav"/>) with the durable
    /// <see cref="IDavCollectionStore"/> on the scope's SQL session, replacing any other store, and the migration stream
    /// <c>Elarion.WebDav</c> that creates its tables. For a host with an <see cref="IDavProtocol"/> of its own: a calendar
    /// or address-book source that publishes brings the same store by itself.
    /// </summary>
    /// <remarks>
    /// The host has a PostgreSQL database for the SQL session (<c>UsePostgreSql</c>, or <c>AddElarionPostgreSql</c>), with or
    /// without EF Core contexts on it, and runs the migration plan, which creates <c>elarion_dav_collections</c>,
    /// <c>elarion_dav_objects</c> and <c>elarion_dav_changes</c>. The store is scoped: a publish joins the request's unit of
    /// work, so it commits and rolls back with the handler's writes.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// The options from code. The section <see cref="WebDavOptions.SectionName"/> of the host's configuration wins over them.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlWebDav(this IServiceCollection services, Action<WebDavOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionWebDav(configure);
        PublishedCollections.AddPostgreSqlStore(services);
        return services;
    }
}
