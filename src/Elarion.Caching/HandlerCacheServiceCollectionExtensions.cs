using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Serialization;
using Elarion.Caching;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Service registration helpers for generated handler caching.
/// </summary>
public static class HandlerCacheServiceCollectionExtensions {
    /// <summary>
    /// Adds the default HybridCache-backed handler cache implementation.
    /// </summary>
    public static IServiceCollection AddElarionHandlerCaching(this IServiceCollection services) {
        services.AddElarionJson();
        services.AddHybridCache();
        services.TryAddScoped<IHandlerCache, HybridHandlerCache>();

        return services;
    }
}
