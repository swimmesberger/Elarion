using Elarion.Abstractions.Pipeline;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Elarion.WebDav.PostgreSql.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Elarion.WebDav.PostgreSql;

/// <summary>
/// Where published collections are kept: a source that publishes brings the PostgreSQL store and its tables, unless the
/// host registered a store before (ADR-0306). An application whose sources are all live has neither.
/// </summary>
internal static class PublishedCollections {
    private const string OtherStores =
        "call AddElarionInMemoryDavStore() for tests, or register an IDavCollectionStore of your own.";

    /// <summary>Registers the PostgreSQL store with its migration stream unless there is a store.</summary>
    public static void AddDefaultStore(IServiceCollection services) {
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IDavCollectionStore) && !descriptor.IsKeyedService)) return;

        AddPostgreSqlStore(services);
    }

    /// <summary>Registers the PostgreSQL store with its migration stream in place of any other.</summary>
    public static void AddPostgreSqlStore(IServiceCollection services) {
        RemoveStore(services);
        services.TryAddSingleton(TimeProvider.System);
        // By a factory: a host without a database is told what the store needs, and not that a constructor argument is missing.
        services.AddScoped<IDavCollectionStore>(static provider => new PostgreSqlDavCollectionStore(
            provider.GetService<ISqlSession>() ?? throw new InvalidOperationException(
                "Published calendars and address books are kept in the host's PostgreSQL database, and this host has no database. "
                + "Compose it with UsePostgreSql (or call AddElarionPostgreSql), " + OtherStores),
            provider.GetRequiredService<IUnitOfWork>(),
            provider.GetRequiredService<IOptions<WebDavOptions>>(),
            provider.GetRequiredService<TimeProvider>()));

        StoreDatabase.AddStream(services, WebDavMigrations.Stream);
        services.AddCodeMigration<DavStoreTablesMigration>();
    }

    /// <summary>Takes out the store there is, and the tables of the PostgreSQL store with it.</summary>
    public static void RemoveStore(IServiceCollection services) {
        services.RemoveAll<IDavCollectionStore>();
        for (var i = services.Count - 1; i >= 0; i--) {
            var descriptor = services[i];
            if (descriptor.IsKeyedService) continue;
            if (ReferenceEquals(descriptor.ImplementationInstance, WebDavMigrations.Stream)
                || descriptor.ImplementationType == typeof(DavStoreTablesMigration))
                services.RemoveAt(i);
        }
    }

    /// <summary>The scope's store, or an answer that says what registers one.</summary>
    public static IDavCollectionStore StoreOf(IServiceProvider services) {
        return services.GetService<IDavCollectionStore>() ?? throw new InvalidOperationException(
            "No IDavCollectionStore is registered. AddElarionCalDavSource and AddElarionCardDavSource bring the PostgreSQL store, and "
            + "a protocol of your own calls AddElarionPostgreSqlWebDav(); otherwise " + OtherStores);
    }
}
