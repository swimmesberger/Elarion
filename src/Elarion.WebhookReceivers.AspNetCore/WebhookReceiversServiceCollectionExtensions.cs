using Elarion.Abstractions.Webhooks;
using Elarion.AspNetCore;
using Elarion.Idempotency.PostgreSql;
using Elarion.WebhookReceivers.AspNetCore;
using Elarion.Webhooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers incoming webhooks (spec 0160, ADR-0313).</summary>
public static class WebhookReceiversServiceCollectionExtensions {
    /// <summary>
    /// Registers what takes the webhooks of the receivers of the host's modules, at the URLs <c>app.MapElarion()</c> maps, with the queues and the
    /// durable idempotency store it needs. The secrets come from the configuration, unless the host registers an <see cref="IWebhookSources"/>.
    /// </summary>
    /// <remarks>
    /// A host that names PostgreSQL in <c>AddElarion</c> has this by referencing the package, and calls it only to set options from code. A
    /// repeated call adds its options to those of the first. At least one node has to run the worker of the queues.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionWebhookReceivers(builder.Configuration, options =&gt; options.Path = "/hooks");
    /// </code>
    /// </example>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration; its section <see cref="WebhookReceiversOptions.SectionName"/> wins over <paramref name="configure"/>.
    /// </param>
    /// <param name="configure">The options from code.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionWebhookReceivers(this IServiceCollection services, IConfiguration? configuration = null,
        Action<WebhookReceiversOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        var known = services.Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance).OfType<WebhookReceiversOptions>().LastOrDefault();
        var options = known ?? new WebhookReceiversOptions();
        configure?.Invoke(options);
        if (configuration is not null) options.ReadFrom(configuration.GetSection(WebhookReceiversOptions.SectionName));
        if (known is not null) return services;

        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddElarionJson();
        services.AddElarionQueues();
        // A host that registered the store with options of its own keeps them.
        if (services.All(static descriptor => descriptor.ServiceType != typeof(IdempotencyPurgeOptions))) services.AddElarionPostgreSqlIdempotency();

        services.AddSingleton<IWebhookReceivers, WebhookReceiverCatalog>();
        services.TryAddScoped<IWebhookSources, ConfiguredWebhookSources>();
        services.AddSingleton<WebhookIntake>();
        services.AddSingleton<IElarionEndpointContributor, WebhookReceiverRoutes>();
        services.AddHostedService<WebhookReceiverStart>();
        return services;
    }
}
