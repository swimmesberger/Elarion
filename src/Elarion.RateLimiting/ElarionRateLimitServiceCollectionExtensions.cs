using System.Threading.RateLimiting;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the rate limit policies that operations name with <see cref="RateLimitAttribute"/> (ADR-0286).</summary>
public static class ElarionRateLimitServiceCollectionExtensions {
    /// <summary>
    /// Registers a policy that lets one caller in <paramref name="permits"/> times per <paramref name="window"/>, over
    /// all transports. This node counts for itself: three nodes allow up to three times as many.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="name">The name operations use.</param>
    /// <param name="permits">The calls per window.</param>
    /// <param name="window">The length of one window. After it ends the caller has all its calls again.</param>
    /// <param name="key">
    /// What counts together; <see cref="RateLimitedCall.CallerKey"/> when left out, the signed-in user or device and
    /// otherwise the network address.
    /// </param>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionRateLimit("pairing", permits: 10, window: TimeSpan.FromMinutes(1));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionRateLimit(
        this IServiceCollection services, string name, int permits, TimeSpan window,
        Func<RateLimitedCall, string>? key = null) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permits);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        // The partitions are replenished together by the partitioned limiter: no timer per caller.
        var options = new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window, AutoReplenishment = false };
        return services.AddElarionRateLimit(name, (_, _) => new FixedWindowRateLimiter(options), key);
    }

    /// <summary>
    /// Registers a policy that counts with a limiter of the host, such as one that counts in Redis for all nodes.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="name">The name operations use.</param>
    /// <param name="limiter">
    /// Creates the limiter of one key. The key contains the policy's name, so it can be used as it is in a store that
    /// several policies share. A limiter of calls that run at the same time does not work here: a call holds nothing
    /// until its end.
    /// </param>
    /// <param name="key">What counts together; <see cref="RateLimitedCall.CallerKey"/> when left out.</param>
    /// <example>
    /// <code>
    /// // With the package RedisRateLimiting:
    /// builder.Services.AddElarionRateLimit("export", (services, key) =&gt;
    ///     new RedisFixedWindowRateLimiter&lt;string&gt;(key, new RedisFixedWindowRateLimiterOptions {
    ///         PermitLimit = 100,
    ///         Window = TimeSpan.FromDays(1),
    ///         ConnectionMultiplexerFactory = services.GetRequiredService&lt;IConnectionMultiplexer&gt;
    ///     }));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionRateLimit(
        this IServiceCollection services, string name, Func<IServiceProvider, string, RateLimiter> limiter,
        Func<RateLimitedCall, string>? key = null) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(limiter);
        if (services.Any(descriptor => descriptor.ImplementationInstance is RateLimitPolicy policy && policy.Name == name))
            throw new InvalidOperationException($"The rate limit policy '{name}' is already registered.");

        services.AddSingleton(new RateLimitPolicy(name, key ?? (static call => call.CallerKey), limiter));
        services.AddElarionOperationAdmission();
        services.TryAddSingleton<IOperationRateLimiter, PlatformOperationRateLimiter>();
        return services;
    }
}
