using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Serialization;
using Elarion.Idempotency;
using Elarion.Messaging.Outbox;
using Elarion.Messaging.Outbox.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the transactional outbox as the integration-event (Plane B) delivery tier, on the SQL session (ADR-0145).
/// </summary>
public static class OutboxServiceCollectionExtensions {
    /// <summary>
    /// Registers the durable outbox <see cref="IIntegrationEventBus"/> on the scope's SQL session, plus its storage,
    /// dispatcher, background delivery worker, and the migration stream that creates its table.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional configuration of <see cref="OutboxOptions"/>.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// <para>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>): the plan picks up the stream
    /// <c>Elarion.Outbox</c> this call registers and creates <c>elarion_outbox_messages</c>. A publish inserts its row
    /// on the session, in the unit of work's transaction, so it commits with the handler's writes whether they went
    /// through the session or through a context.
    /// </para>
    /// <para>
    /// This replaces the in-memory integration tier; the domain plane and the generated consumer descriptors are
    /// registered separately. Consumers must be idempotent because delivery is at-least-once. Set
    /// <see cref="OutboxOptions.RunDeliveryWorker"/> to <see langword="false"/> on publisher-only instances; they still
    /// register the complete descriptor catalog used to create target-group envelopes.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddElarionOutbox(
        this IServiceCollection services,
        Action<OutboxOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var options = new OutboxOptions();
        configure?.Invoke(options);

        services.AddElarionJson();
        // The inbox (ADR-0022) is default-on for handler-form integration consumers, and the outbox is the tier
        // where it matters (at-least-once). Its store is the database's (Elarion.Idempotency.PostgreSql): nothing
        // registers an in-memory one here, and a host whose consumers use the inbox without a store refuses to start
        // (ADR-0152).
        services.AddElarionIdempotency();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(options);
        services.TryAddSingleton<OutboxConsumerCatalog>();
        services.TryAddSingleton<OutboxEventDispatcher>();

        services.TryAddScoped<IOutboxStore, OutboxStore>();

        // The outbox owns the integration plane: register last-wins so it is authoritative even if an in-memory
        // integration bus was registered for the domain plane's sake.
        services.AddScoped<IIntegrationEventBus, OutboxIntegrationEventBus>();

        // The table is a step of the host's migration plan, in a stream of the outbox's own.
        StoreDatabase.AddStream(services, OutboxMigrations.Stream);
        services.AddCodeMigration<OutboxTableMigration>();
        services.AddCodeMigration<OutboxTenantMigration>();
        services.AddCodeMigration<OutboxDueIndexMigration>();

        // Publisher-only nodes may opt out of claiming while retaining publish-time target metadata.
        if (options.RunDeliveryWorker) services.AddHostedService<OutboxDeliveryService>();

        return services;
    }
}
