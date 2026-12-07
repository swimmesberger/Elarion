using Elarion.Authorization.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Creates <c>elarion_resource_grants</c> the way a host does: by running the resource-grants store's migration stream.
/// A test context that maps the grants (<c>ApplyElarionResourceGrants</c>) excludes the table from its own schema, so
/// <c>EnsureCreated</c> leaves it to this.
/// </summary>
internal static class ResourceGrantSchema {
    public static async Task CreateAsync(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlResourceGrants();
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IMigrationRunner>().MigrateAsync();
    }
}
