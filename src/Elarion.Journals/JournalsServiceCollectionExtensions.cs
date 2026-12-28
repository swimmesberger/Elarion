using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Journals;
using Elarion.Journals.Migrations;
using Elarion.Journals.Migrations.Catalog;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the journals (ADR-0275).</summary>
public static class JournalsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IJournal{T}"/>, <see cref="IJournalReader{T}"/>, <see cref="IJournalStore"/>, <see cref="IJournalControl"/>, the journals' tables as
    /// a migration stream and, unless <see cref="JournalsOptions.RunWorker"/> is off, the worker that runs the consumers.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration; its section <see cref="JournalsOptions.SectionName"/> wins over <paramref name="configure"/>
    /// and is read again when it changes.
    /// </param>
    /// <param name="configure">The options from code.</param>
    /// <remarks>
    /// What a consumer fails for goes to a queue: a host that did not register <c>AddElarionQueues</c> itself gets it here,
    /// with the section <c>Elarion:Queues</c>. A host that keeps a store per tenant adds the stores first.
    /// </remarks>
    public static IServiceCollection AddElarionJournals(this IServiceCollection services, IConfiguration? configuration = null,
        Action<JournalsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        var section = configuration?.GetSection(JournalsOptions.SectionName);
        var options = services.AddOptions<JournalsOptions>();
        if (configure is not null) options.Configure(configure);
        if (section is not null) {
            options.Configure(o => o.ReadFrom(section));
            services.AddSingleton<IOptionsChangeTokenSource<JournalsOptions>>(new JournalsOptionsChangeTokenSource(section));
        }

        if (services.Any(static d => d.ServiceType == typeof(JournalCatalog))) return services;

        if (services.All(static d => d.ServiceType != typeof(IQueueStore))) services.AddElarionQueues(configuration);
        services.AddElarionJson();
        services.AddElarionMessageContext();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<JournalCatalog>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStoredContracts, JournalStoredContracts>());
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
        if (services.Any(static d => d.ServiceType == typeof(IStoreLoop))) {
            services.AddSingleton<JournalsOwnStoreTables>();
            StoreDatabase.AddStream(services, JournalsCatalogMigrations.Stream);
            services.AddCodeMigration<JournalCatalogTablesMigration>();
        }

        services.AddSingleton<JournalWorker>();
        services.AddHostedService(static sp => sp.GetRequiredService<JournalWorker>());
        return services;
    }
}
