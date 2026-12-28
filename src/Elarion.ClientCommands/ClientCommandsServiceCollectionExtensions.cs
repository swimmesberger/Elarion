using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Queues;
using Elarion.ClientCommands;
using Elarion.ClientCommands.PostgreSql;
using Elarion.ClientCommands.PostgreSql.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers client commands (spec 0144, ADR-0293).</summary>
public static class ClientCommandsServiceCollectionExtensions {
    // One instance, so that a second call is recognized.
    private static readonly QueueHandlerDescriptor Consumer =
        PostgreSqlCommandLedger<ClientCommandLayer>.Consumer(ClientCommandLayer.QueueName);

    /// <summary>
    /// Registers <see cref="IClientCommands"/> and <see cref="IClientCommandInbox"/> on the host's PostgreSQL database, and the
    /// migration stream <c>Elarion.ClientCommands</c> that creates their table, in the store of the tenant under a store per tenant.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A host composed with <c>AddElarion</c> that names PostgreSQL has this by referencing the package. Any other registers its
    /// database, with or without EF Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>). Call it to
    /// change the options too: a repeated call changes the same ones.
    /// </para>
    /// <para>
    /// A command is a message of the queue <c>clients.command</c>, so this adds the queues (<c>AddElarionQueues()</c>), and at least
    /// one node has to run their worker.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionPostgreSqlClientCommands(options => options.Retention = TimeSpan.FromDays(30));
    /// </code>
    /// </example>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Changes the options.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlClientCommands(this IServiceCollection services,
        Action<ClientCommandsOptions>? configure = null) {
        AddCore(services, configure);
        services.TryAddScoped<ClientCommandNotice>();
        services.TryAddScoped<PostgreSqlCommandLedger<ClientCommandLayer>>();
        services.AddScoped<ICommandLedger<ClientCommandLayer>>(static provider =>
            provider.GetRequiredService<PostgreSqlCommandLedger<ClientCommandLayer>>());

        StoreDatabase.AddStream(services, ClientCommandMigrations.Stream);
        services.AddCodeMigration<ClientCommandTableMigration>();
        // A host that adds the queues itself, before or after, keeps its options.
        services.AddElarionQueues();
        if (services.All(static descriptor => descriptor.IsKeyedService || !ReferenceEquals(descriptor.ImplementationInstance, Consumer)))
            services.AddSingleton(Consumer);
        return services;
    }

    /// <summary>
    /// Registers <see cref="IClientCommands"/> and <see cref="IClientCommandInbox"/> in memory, for tests, in place of an earlier
    /// registration. A command is in no unit of work, no <see cref="ClientCommandEnded"/> is published, and nothing outlives the
    /// process.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddElarionInMemoryClientCommands();
    /// // ... the handler under test sends a command
    /// var command = await inbox.TakeAsync("kiosk-1");
    /// await inbox.ReportAsync("kiosk-1", new ClientCommandReport { Id = command!.Id, State = ClientCommandState.Succeeded });
    /// </code>
    /// </example>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionInMemoryClientCommands(this IServiceCollection services) {
        AddCore(services, null);
        services.AddSingleton<ICommandLedger<ClientCommandLayer>, InMemoryCommandLedger<ClientCommandLayer>>();
        return services;
    }

    private static void AddCore(IServiceCollection services, Action<ClientCommandsOptions>? configure) {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance).OfType<ClientCommandsOptions>().LastOrDefault();
        if (options is null) {
            options = new ClientCommandsOptions();
            services.AddSingleton(options);
            services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(ClientCommandsJsonContext.Default));
        }

        configure?.Invoke(options);
        options.Validate();

        services.TryAddSingleton(TimeProvider.System);
        services.AddElarionJson();
        services.RemoveAll<IClientCommands>();
        services.AddScoped<IClientCommands, ClientCommandService>();
        services.RemoveAll<IClientCommandInbox>();
        services.AddScoped<IClientCommandInbox, ClientCommandInbox>();
        services.RemoveAll<ICommandLedger<ClientCommandLayer>>();
        services.TryAddSingleton<ClientCommandLayer>();
        services.TryAddSingleton<ClientCommandWakes>();
        services.TryAddSingleton<ClientCommandCatalog>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ClientCommandCatalog>(
            static provider => provider.GetRequiredService<ClientCommandCatalog>()));
        services.TryAddSingleton<ClientCommandWatches>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ClientCommandWatches>(
            static provider => provider.GetRequiredService<ClientCommandWatches>()));
    }
}
