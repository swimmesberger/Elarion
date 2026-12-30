using Elarion.Abstractions.Webhooks;
using Elarion.CommitNotices;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.Webhooks;
using Elarion.Webhooks.GuardedHttp;
using Elarion.Webhooks.Migrations;
using Elarion.Webhooks.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers outgoing webhooks (spec 0159, ADR-0312).</summary>
public static class WebhooksServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IWebhookPublisher"/> on the host's PostgreSQL database, the consumer that sends the events, and the migration
    /// stream <c>Elarion.Webhooks</c> that creates their tables, in the store of the tenant under a store per tenant.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A host composed with <c>AddElarion</c> that names PostgreSQL has this by referencing the package. Any other registers its database and an
    /// <see cref="Elarion.Abstractions.Protection.IColumnProtector"/>, and runs the migration plan (<c>AddElarionMigrations</c>). A repeated
    /// call adds its options to those of the first.
    /// </para>
    /// <para>
    /// An event is sent by a message of the queue <c>webhooks.deliver</c> for each endpoint, so this adds the queues
    /// (<c>AddElarionQueues()</c>), and at least one node has to run their worker.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionWebhooks(builder.Configuration, options =&gt; options.MaxEndpoints = 50);
    /// </code>
    /// </example>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration; its section <see cref="WebhooksOptions.SectionName"/> wins over <paramref name="configure"/>.
    /// </param>
    /// <param name="configure">The options from code.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionWebhooks(this IServiceCollection services, IConfiguration? configuration = null,
        Action<WebhooksOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        var section = configuration?.GetSection(WebhooksOptions.SectionName);
        var known = services.Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance).OfType<WebhooksOptions>().LastOrDefault();
        var options = known ?? new WebhooksOptions();
        configure?.Invoke(options);
        if (section is not null) options.ReadFrom(section);
        if (known is not null) return services;

        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddElarionJson();
        services.AddElarionQueues();
        services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(WebhookEventsJsonContext.Default));

        services.AddSingleton(static provider => provider.GetRequiredService<WebhooksOptions>()
            .ToRules(provider.GetService<IHostEnvironment>()?.IsDevelopment() == true));
        services.TryAddSingleton<INameResolver, SystemNameResolver>();
        services.AddSingleton<GuardedConnector>();
        services.AddSingleton(static provider => {
            var rules = provider.GetRequiredService<GuardedHttpRules>();
            return new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, provider.GetRequiredService<GuardedConnector>()),
                provider.GetRequiredService<TimeProvider>());
        });

        services.AddSingleton<WebhookCatalog>();
        services.AddSingleton<WebhookTestSupport>();
        services.AddSingleton<IWebhookTestSupport>(static provider => provider.GetRequiredService<WebhookTestSupport>());
        services.AddScoped<CommitNotice>();
        services.AddScoped<WebhookRecords>();
        services.AddScoped<WebhookEndpoints>();
        services.AddElarionAuditing();
        services.AddScoped<EndpointAccess>();
        services.AddScoped<WebhookBrowser>();
        services.TryAddScoped<IWebhookPublisher, WebhookPublisher>();
        services.AddSingleton(static provider => WebhookDeliverLayer.Consumer(provider.GetRequiredService<WebhooksOptions>()));
        services.AddHostedService<WebhookStart>();
        services.AddSingleton<WebhookUpkeep>();
        services.AddHostedService(static provider => provider.GetRequiredService<WebhookUpkeep>());

        StoreDatabase.AddStream(services, WebhookMigrations.Stream);
        services.AddCodeMigration<WebhookTablesMigration>();
        services.AddCodeMigration<WebhooksWithoutTenantMigration>();
        return services;
    }
}
