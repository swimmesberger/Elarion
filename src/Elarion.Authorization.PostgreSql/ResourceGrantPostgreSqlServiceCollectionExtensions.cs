using Elarion.Abstractions.Authorization;
using Elarion.Authorization.PostgreSql;
using Elarion.Authorization.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Wires the durable resource grants on the SQL session (ADR-0145).</summary>
public static class ResourceGrantPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers the resource-grants store (<see cref="IResourceGrantStore"/>) and the grants-backed
    /// <see cref="IResourceAuthorizer"/> for <c>[RequireResource]</c> point checks, replacing the core fail-closed
    /// default whatever the registration order, and their migration stream <c>Elarion.ResourceGrants</c>, which creates
    /// <c>elarion_resource_grants</c>. A resource type with its own check (<c>AddElarionResourceFilterCheck</c>) is still
    /// answered by that check.
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>). Both services are scoped and work
    /// on the scope's session: a grant joins the unit of work's transaction. The <c>[ResourceFilter] Shared</c> list
    /// rule of an EF Core entity reads the same table through <c>AddElarionResourceGrantFilters&lt;TDbContext&gt;()</c>
    /// in <c>Elarion.Authorization.EntityFrameworkCore</c>.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlResourceGrants(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<IResourceGrantStore>();
        services.AddScoped<IResourceGrantStore, PostgreSqlResourceGrantStore>();
        // Replace the core fail-closed default so it wins regardless of registration order.
        services.Replace(ServiceDescriptor.Scoped<IResourceAuthorizer, PostgreSqlGrantResourceAuthorizer>());

        StoreDatabase.AddStream(services, ResourceGrantMigrations.Stream);
        services.AddCodeMigration<ResourceGrantsTableMigration>();
        return services;
    }
}
