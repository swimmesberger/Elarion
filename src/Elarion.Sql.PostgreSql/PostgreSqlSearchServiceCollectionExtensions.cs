using Elarion.Migrations;
using Elarion.Sql.PostgreSql.Search;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the search over an application's records on PostgreSQL (ADR-0319).</summary>
public static class PostgreSqlSearchServiceCollectionExtensions {
    /// <summary>
    /// Adds the migration that creates the function <c>elarion_search_text(text)</c>, over which a migration of the
    /// application adds the column that <c>SearchPageAsync</c> searches. It runs before every migration of a module or of the
    /// application. With a store per tenant every tenant's store gets it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionPostgreSqlSearch();
    /// </code>
    /// <code>
    /// ALTER TABLE clients ADD COLUMN search text NOT NULL
    ///   GENERATED ALWAYS AS (elarion_search_text(number || ' ' || name || ' ' || email)) STORED;
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionPostgreSqlSearch(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => ReferenceEquals(d.ImplementationInstance, SearchMigrations.Stream))) return services;

        services.AddElarionMigrationStream(SearchMigrations.Stream);
        services.AddCodeMigration<SearchTextFunctionMigration>();
        return services;
    }
}
