using Elarion.Connections;
using Elarion.Connections.PostgreSql;
using Elarion.Connections.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers client calls across the nodes of an application (spec 0133, ADR-0282).</summary>
public static class ConnectionsPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Lets <c>IClientCalls</c> reach the clients that are connected to any node on the host's PostgreSQL database, and adds the
    /// migration stream <c>Elarion.Connections</c> that creates its table. It adds the connection kernel too.
    /// </summary>
    /// <remarks>
    /// The host registers its database (<c>UsePostgreSql</c>), with or without EF Core contexts on it, and runs the migration
    /// plan (<c>AddElarionMigrations</c>). Under a store per tenant the table is in the catalog. A host composed with
    /// <c>AddElarion</c> that names PostgreSQL has this from the package's default registration and needs no call.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlClientCalls(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionConnections();
        services.AddElarionNodeHints();
        services.TryAddSingleton<PostgreSqlClientCallRelay>();
        services.TryAddSingleton<IClientCallRelay>(static provider => provider.GetRequiredService<PostgreSqlClientCallRelay>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PostgreSqlClientCallRelay>(
            static provider => provider.GetRequiredService<PostgreSqlClientCallRelay>()));
        StoreDatabase.AddStream(services, ClientCallMigrations.Stream);
        services.AddCodeMigration<ClientCallTableMigration>();
        return services;
    }
}
