using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Idempotency;

/// <summary>
/// Registers the transport-neutral idempotency building blocks with their in-memory defaults: the scoped key
/// accessor, its dispatch-scope initializer, the in-memory store, and a no-op unit of work. A durable host
/// swaps the store by calling <c>AddElarionPostgreSqlIdempotency</c>, and the unit of work by
/// registering its database: the SQL session is the unit of work (ADR-0142).
/// </summary>
public static class IdempotencyServiceCollectionExtensions {
    /// <summary>Adds the idempotency accessor/initializer and the in-memory store + no-op unit of work.</summary>
    public static IServiceCollection AddElarionIdempotency(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionJson();
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddScoped<ScopedIdempotencyKeyAccessor>();
        services.TryAddScoped<IIdempotencyKeyAccessor>(sp => sp.GetRequiredService<ScopedIdempotencyKeyAccessor>());
        services.TryAddScoped<IIdempotencyKeySeed>(sp => sp.GetRequiredService<ScopedIdempotencyKeyAccessor>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDispatchScopeInitializer, IdempotencyKeyScopeInitializer>());

        services.TryAddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        // The in-memory unit of work's advisory locks are shared by every scope of the host (ADR-0156).
        services.TryAddSingleton<InMemoryAdvisoryLocks>();
        services.TryAddScoped<IUnitOfWork, InMemoryUnitOfWork>();

        return services;
    }
}
