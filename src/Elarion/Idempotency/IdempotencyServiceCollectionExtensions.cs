using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Serialization;
using Elarion.Idempotency;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the transport-neutral idempotency building blocks: the scoped key accessor and its dispatch-scope
/// initializer. The store comes from the host's database (<c>AddElarionPostgreSqlIdempotency</c>) and the unit of work
/// from its SQL session (ADR-0142); the in-memory stand-ins of both are registered only when the host says it runs
/// without a database (<c>UseInMemory()</c>, ADR-0152), never as a side effect.
/// </summary>
public static class IdempotencyServiceCollectionExtensions {
    /// <summary>Adds the idempotency key accessor and its initializer.</summary>
    public static IServiceCollection AddElarionIdempotency(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionJson();
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddScoped<ScopedIdempotencyKeyAccessor>();
        services.TryAddScoped<IIdempotencyKeyAccessor>(sp => sp.GetRequiredService<ScopedIdempotencyKeyAccessor>());
        services.TryAddScoped<IIdempotencyKeySeed>(sp => sp.GetRequiredService<ScopedIdempotencyKeyAccessor>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDispatchScopeInitializer, IdempotencyKeyScopeInitializer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStoredContracts, IdempotencyStoredContracts>());

        return services;
    }
}
