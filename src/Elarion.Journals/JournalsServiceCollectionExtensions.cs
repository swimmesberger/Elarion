using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Stores;
using Elarion.ConfigurationSections;
using Elarion.Journals;
using Elarion.Journals.Migrations;
using Elarion.Journals.Migrations.Catalog;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the journals (ADR-0275).</summary>
public static class JournalsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IJournal{T}"/>, <see cref="IJournalReader{T}"/>, <see cref="IJournalStore"/>, <see cref="IJournalControl"/>, the journals' tables as
    /// a migration stream and the worker that runs the consumers, which stays idle where <see cref="JournalsOptions.RunWorker"/> is off.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// The options from code. The section <see cref="JournalsOptions.SectionName"/> of the host's configuration wins over them and
    /// is read again when it changes.
    /// </param>
    /// <remarks>
    /// What a consumer fails for goes to a queue, so this registers the queues too. Safe to call twice: each call adds its
    /// options. An <see cref="IJournalStore"/> of its own that the host registered before stays, and this adds nothing beside it.
    /// </remarks>
    public static IServiceCollection AddElarionJournals(this IServiceCollection services, Action<JournalsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        SectionOptions.Add<JournalsOptions>(services, JournalsOptions.SectionName, static (options, section) => options.ReadFrom(section), configure);

        var isRegistered = services.Any(static d => d.ServiceType == typeof(SqlJournalStore));
        if (!isRegistered && services.Any(static d => d.ServiceType == typeof(IJournalStore))) return services;

        services.AddElarionQueues();
        if (!isRegistered) AddOnce(services);
        // The stores may have been added since the first call.
        if (services.Any(static d => d.ServiceType == typeof(IStoreLoop)) && services.All(static d => d.ServiceType != typeof(JournalsOwnStoreTables))) {
            services.AddSingleton<JournalsOwnStoreTables>();
            StoreDatabase.AddStream(services, JournalsCatalogMigrations.Stream);
            services.AddCodeMigration<JournalCatalogTablesMigration>();
            services.AddCodeMigration<JournalCatalogWithoutTenantMigration>();
        }

        return services;
    }

    private static void AddOnce(IServiceCollection services) {
        services.AddElarionJson();
        services.AddElarionMessageContext();
        services.TryAddSingleton(TimeProvider.System);
        services.AddElarionNodeHints();
        services.AddSingleton<JournalCatalog>();
        services.AddSingleton<JournalDatabase>();
        services.AddSingleton<JournalWakeUp>();
        services.AddSingleton<JournalHints>();
        services.AddSingleton<JournalFeeds>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQueueHandlerSource, JournalPrivateQueues>());
        services.AddScoped<JournalCommitted>();
        services.AddScoped<SqlJournalStore>();
        services.AddScoped<IJournalStore>(static sp => sp.GetRequiredService<SqlJournalStore>());
        services.AddScoped<IJournalControl, SqlJournalControl>();
        services.AddScoped(typeof(IJournal<>), typeof(SqlJournal<>));
        services.AddScoped(typeof(IJournalReader<>), typeof(SqlJournalReader<>));
        services.AddSingleton<IJournalTestSupport, JournalTestSupport>();
        StoreDatabase.AddStream(services, JournalsMigrations.Stream);
        services.AddCodeMigration<JournalTablesMigration>();
        services.AddCodeMigration<JournalWithoutTenantMigration>();
        services.AddSingleton<JournalWorker>();
        services.AddHostedService(static sp => sp.GetRequiredService<JournalWorker>());
    }
}
