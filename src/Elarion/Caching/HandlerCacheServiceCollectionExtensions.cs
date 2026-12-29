using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the cache of <c>[Cacheable]</c> handlers.</summary>
public static class HandlerCacheServiceCollectionExtensions {
    /// <summary>
    /// Registers the framework's <see cref="IHandlerCache"/>, which keeps results in the memory of each node (ADR-0301). The generated
    /// <c>AddElarion</c> calls it; one of the application's own that is registered before stays.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The options from code; the host's configuration wins over them.</param>
    public static IServiceCollection AddElarionHandlerCaching(this IServiceCollection services,
        Action<HandlerCacheOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionJson();
        services.AddElarionNodeHints();
        if (configure is not null) services.Configure(configure);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<HandlerCacheOptions>, HandlerCacheConfiguration>(
            static sp => new HandlerCacheConfiguration(sp.GetService<IConfiguration>())));
        services.TryAddSingleton<HandlerCacheTagRegistry>();
        services.TryAddSingleton(static sp => new HandlerCacheStore(
            sp.GetRequiredService<INodeHints>(),
            sp.GetRequiredService<IOptions<HandlerCacheOptions>>().Value,
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetService<ILogger<HandlerCacheStore>>() ?? NullLogger<HandlerCacheStore>.Instance));
        services.TryAddScoped<ScopedCacheFreshness>();
        services.TryAddScoped<ICacheFreshness>(static sp => sp.GetRequiredService<ScopedCacheFreshness>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDispatchScopeInitializer, CacheFreshnessScopeInitializer>());
        services.TryAddScoped<IHandlerCache, HandlerCache>();
        return services;
    }
}
