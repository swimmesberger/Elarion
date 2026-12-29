using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Messaging;
using Elarion.Idempotency;
using Elarion.Messaging;
using Elarion.Messaging.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the in-memory integration-event (Plane B) tier, commit-gated by the unit of work.
/// </summary>
/// <remarks>
/// This is the simple, best-effort alternative to the durable bus (<c>Elarion.Messaging.Journals</c>): an integration event published in a transaction
/// is held per scope, handed to an in-process delivery pump after the commit and discarded on rollback; one published
/// outside a transaction is handed over at once, as the durable bus writes its entry at once. The buffer takes part in the
/// scope's SQL session, so what an EF Core context on the session writes is covered as well. Events handed over but
/// undelivered at process exit are lost; use the job store for durable delivery.
/// </remarks>
public static class InMemoryEventBusServiceCollectionExtensions {
    /// <summary>
    /// Adds the in-memory domain (Plane A) and integration (Plane B) event buses and the after-commit delivery tier.
    /// </summary>
    /// <remarks>
    /// Combines <see cref="EventBusServiceCollectionExtensions.AddElarionDomainEventBus"/> (from <c>Elarion</c>) with
    /// <see cref="AddElarionInMemoryIntegrationEventBus(IServiceCollection, EventBusOptions?)"/>: an event published in a
    /// unit of work on the SQL session is delivered after the session commits, with or without an EF Core context.
    /// Generated event consumer descriptor registration must still be called separately.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionInMemoryEventBus();
    /// builder.AddElarion(elarion => elarion.UseSqlite(connectionString));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionInMemoryEventBus(
        this IServiceCollection services,
        EventBusOptions? options = null) {
        services.AddElarionDomainEventBus();
        return services.AddElarionInMemoryIntegrationEventBus(options);
    }

    /// <summary>
    /// Adds the in-memory domain and integration event buses using values from the <c>EventBus</c> configuration
    /// section; see <see cref="AddElarionInMemoryEventBus(IServiceCollection, EventBusOptions?)"/>.
    /// </summary>
    public static IServiceCollection AddElarionInMemoryEventBus(
        this IServiceCollection services,
        IConfiguration configuration) {
        services.AddElarionDomainEventBus();
        return services.AddElarionInMemoryIntegrationEventBus(configuration);
    }

    /// <summary>
    /// Registers the integration-event bus: the bus, the hosted delivery pump and the per-scope buffer, which takes part
    /// in the scope's SQL session.
    /// </summary>
    /// <remarks>
    /// An event published in a unit of work is delivered after the session commits, with or without an EF Core context
    /// on the session. Without a database (<c>UseInMemory</c>) there is no transaction to wait for, and every event is
    /// delivered at once; so is one published in a transaction the session does not know.
    /// </remarks>
    public static IServiceCollection AddElarionInMemoryIntegrationEventBus(
        this IServiceCollection services,
        EventBusOptions? options = null) {
        options ??= new EventBusOptions();
        services.TryAddSingleton(options);
        // The inbox (ADR-0022) is default-on for handler-form integration consumers. This tier is in process memory by
        // the host's explicit choice, so its inbox store is too (TryAdd: a durable store registration wins); it only
        // guards in-process multi-delivery. The unit of work stays the database's: nothing here stands in for it.
        services.AddElarionIdempotency();
        services.TryAddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.TryAddSingleton<EventSubscriptionRegistry>();
        services.TryAddSingleton<EventDispatchPump>();
        // TryAddEnumerable keyed on the concrete factory-target keeps a second registration call from adding a
        // second reader to the SingleReader channel (undefined behaviour). Every registration below is idempotent
        // so AddElarionInMemoryIntegrationEventBus is safe to call more than once (e.g. via AddElarionInMemoryEventBus).
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, EventDispatchPump>(sp =>
                sp.GetRequiredService<EventDispatchPump>()));
        services.TryAddScoped<EventDispatchScope>();
        // The host names this bus, so it takes the place of the durable one, which a host with Elarion.Messaging.Journals has by default,
        // whichever was registered first.
        services.Replace(ServiceDescriptor.Scoped<IIntegrationEventBus, InMemoryIntegrationEventBus>());
        return services;
    }

    /// <summary>
    /// Registers the integration-event bus using values from the <c>EventBus</c> configuration section; see
    /// <see cref="AddElarionInMemoryIntegrationEventBus(IServiceCollection, EventBusOptions?)"/>.
    /// </summary>
    public static IServiceCollection AddElarionInMemoryIntegrationEventBus(
        this IServiceCollection services,
        IConfiguration configuration) {
        return services.AddElarionInMemoryIntegrationEventBus(ReadOptions(configuration));
    }

    private static EventBusOptions ReadOptions(IConfiguration configuration) {
        return new EventBusOptions {
            Enabled = ReadBool(configuration, "EventBus:Enabled", true),
            DeliveryChannelCapacity = Math.Max(1, ReadInt(configuration, "EventBus:DeliveryChannelCapacity", 1024)),
            DeliveryChannelWaitTimeout =
                ReadTimeSpan(configuration, "EventBus:DeliveryChannelWaitTimeout", TimeSpan.FromSeconds(5))
        };
    }

    private static bool ReadBool(IConfiguration configuration, string key, bool defaultValue) {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;

        if (bool.TryParse(value, out var parsed)) return parsed;

        throw new InvalidOperationException($"Configuration value '{key}' must be a boolean.");
    }

    private static TimeSpan ReadTimeSpan(IConfiguration configuration, string key, TimeSpan defaultValue) {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;

        if (TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;

        throw new InvalidOperationException($"Configuration value '{key}' must be a time span (hh:mm:ss).");
    }

    private static int ReadInt(IConfiguration configuration, string key, int defaultValue) {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;

        if (int.TryParse(value, out var parsed)) return parsed;

        throw new InvalidOperationException($"Configuration value '{key}' must be an integer.");
    }
}
