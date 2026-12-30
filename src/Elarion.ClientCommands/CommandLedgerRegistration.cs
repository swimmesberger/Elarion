using System.ComponentModel;
using Elarion.ClientCommands.PostgreSql;
using Elarion.ClientCommands.PostgreSql.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.ClientCommands;

/// <summary>
/// Registers the ledger of a layer in place of an earlier one of the same layer. The host registers the layer itself, a singleton.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class CommandLedgerRegistration {
    /// <summary>
    /// The ledger on the host's PostgreSQL database, with the migration stream of the table all layers share and the consumer of
    /// the layer's queue.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="queueName">The <see cref="ICommandLayer.Queue"/> of the layer.</param>
    public static void AddPostgreSqlLedger<TLayer>(IServiceCollection services, string queueName) where TLayer : class, ICommandLayer {
        // A repeated call adds no second consumer; one the application declares under the name is refused at the start.
        if (services.All(static descriptor => descriptor.ServiceType != typeof(PostgreSqlCommandLedger<TLayer>))) {
            services.AddScoped<PostgreSqlCommandLedger<TLayer>>();
            services.AddSingleton(PostgreSqlCommandLedger<TLayer>.Consumer(queueName));
        }

        services.RemoveAll<ICommandLedger<TLayer>>();
        services.AddScoped<ICommandLedger<TLayer>>(static provider => provider.GetRequiredService<PostgreSqlCommandLedger<TLayer>>());

        StoreDatabase.AddStream(services, ClientCommandMigrations.Stream);
        services.AddCodeMigration<ClientCommandTableMigration>();
        services.AddCodeMigration<ClientCommandsWithoutTenantMigration>();
        // A host that adds the queues itself, before or after, keeps its options.
        services.AddElarionQueues();
    }

    /// <summary>The ledger in memory, for tests.</summary>
    public static void AddInMemoryLedger<TLayer>(IServiceCollection services) where TLayer : class, ICommandLayer {
        services.RemoveAll<ICommandLedger<TLayer>>();
        services.AddSingleton<ICommandLedger<TLayer>, InMemoryCommandLedger<TLayer>>();
    }
}
