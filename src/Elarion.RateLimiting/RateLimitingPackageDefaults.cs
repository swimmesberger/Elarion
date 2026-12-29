using System.Reflection;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.RateLimiting.RateLimitingPackageDefaults")]

namespace Elarion.RateLimiting;

/// <summary>
/// The default registration of <c>Elarion.RateLimiting</c> (ADR-0152): the counting, when a composed module has an
/// operation with <c>[RateLimit]</c>, and the check that the host registered every policy such an operation names.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class RateLimitingPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (!elarion.Uses(ElarionCapability.RateLimiting)) return;

        elarion.Services.AddElarionOperationAdmission();
        elarion.Services.TryAddSingleton<IOperationRateLimiter, PlatformOperationRateLimiter>();
        elarion.CheckAtStart(Check);
    }

    private static string? Check(IServiceProvider services) {
        // A host that counts by itself knows its policies.
        if (services.GetService<IOperationRateLimiter>() is not PlatformOperationRateLimiter limiter) return null;

        var missing = services.GetServices<ElarionCapabilityUse>()
            .Where(use => use is { Capability: ElarionCapability.RateLimiting, IsRequired: true, Detail: { } policy }
                                 && !limiter.Knows(policy))
            .Select(static use => Missing(use.Detail!, $"Handler {use.Handler} of module {use.Module}"))
            .ToList();
        return missing.Count == 0 ? null : string.Join(Environment.NewLine, missing);
    }

    internal static string Missing(string policy, string who) {
        return $"{who} names the rate limit policy '{policy}', which the host does not register: call "
               + $"AddElarionRateLimit(\"{policy}\", permits: …, window: …).";
    }
}
