using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Pipeline;
using Elarion.Idempotency;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The in-memory stand-ins of the framework's stores, for a host that runs without a database: a unit of work that
/// commits nothing and an idempotency store in process memory. The composition entry registers them for
/// <c>UseInMemory()</c> (ADR-0152); a test that composes services by hand calls this instead.
/// </summary>
public static class InMemoryStoresServiceCollectionExtensions {
    /// <summary>Adds the in-memory unit of work and idempotency store, unless the host registered its own.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddElarionInMemoryStores(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionInMemoryIdempotencyStore();
        // The in-memory unit of work's advisory locks are shared by every scope of the host (ADR-0156).
        services.TryAddSingleton<InMemoryAdvisoryLocks>();
        // So is its warning that it commits nothing: logged once per host, not once per request.
        services.TryAddSingleton<InMemoryUnitOfWorkWarning>();
        services.TryAddScoped<IUnitOfWork, InMemoryUnitOfWork>();
        return services;
    }

    /// <summary>
    /// Adds the idempotency store in process memory alone, unless the host registered one: the inbox of a bus that keeps its events in
    /// memory too, whatever the unit of work is.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddElarionInMemoryIdempotencyStore(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionIdempotency();
        services.TryAddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return services;
    }
}
