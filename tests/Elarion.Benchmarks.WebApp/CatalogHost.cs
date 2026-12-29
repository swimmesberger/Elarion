using Elarion.Abstractions.Hosting;
using Elarion.Benchmarks.WebApp.Catalog;

namespace Elarion.Benchmarks.WebApp;

/// <summary>
/// The idiomatic Elarion host of the end-to-end web benchmark, composed as an application on the SQL tier composes
/// itself: the database named once, the module's migrations applied at start, the current user read from the token, every
/// permission granted to the <c>admin</c> role, and every Elarion route behind authorization.
/// </summary>
public static class CatalogHost {
    public static WebApplication Build(BenchmarkHostOptions options) {
        ArgumentNullException.ThrowIfNull(options);
        var builder = WebApplication.CreateBuilder(options.Args);
        BenchmarkInfrastructure.ConfigureShared(builder, options);

        var folder = options.PostgreSql is null ? ".Migrations." : ".MigrationsPostgreSql.";
        builder.Services.AddElarionMigrations(migrations =>
            migrations.AddScripts(typeof(CatalogModule).Assembly, typeof(CatalogModule).Namespace + folder));
        builder.AddElarion(elarion => UseDatabase(elarion)
            .UseCurrentUser(user => {
                user.UserIdClaimType = BenchmarkInfrastructure.UserIdClaimType;
                user.RoleClaimType = BenchmarkInfrastructure.RoleClaimType;
            })
            .UseAuthorization(grants => grants.GrantAll(BenchmarkInfrastructure.Role)));

        var app = builder.Build();
        app.UseAuthentication();
        app.UseElarion();
        app.UseAuthorization();
        app.MapElarion().RequireAuthorization();
        return app;

        IElarionBuilder UseDatabase(IElarionBuilder elarion) {
            if (options.PostgreSql is { } usePostgreSql) {
                usePostgreSql(elarion);
                return elarion;
            }

            var database = new InMemorySqliteDatabase();
            builder.Services.AddSingleton(database);
            return elarion.UseSqlite(database.ConnectionString);
        }
    }
}
