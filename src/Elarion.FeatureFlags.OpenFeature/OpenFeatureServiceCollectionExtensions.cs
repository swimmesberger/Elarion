using Elarion.Abstractions.Features;
using Elarion.FeatureFlags.OpenFeature;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registration helpers for the OpenFeature-backed Elarion feature-flag provider.
/// </summary>
public static class OpenFeatureServiceCollectionExtensions {
    /// <summary>
    /// Registers the OpenFeature-backed <see cref="IBackendFeatureFlagEvaluator"/> — the single owner of every
    /// <c>[BackendFeatureFlag]</c> — over the OpenFeature <c>IFeatureClient</c>. The host is responsible for configuring OpenFeature and a provider — typically
    /// <c>services.AddOpenFeature(b =&gt; b.AddProvider(...))</c> — so this can compose with any backend
    /// (LaunchDarkly, ConfigCat, flagd, Microsoft.FeatureManagement via <c>AddElarionFeatureManagement</c>, ...).
    /// </summary>
    public static IServiceCollection AddElarionOpenFeature(this IServiceCollection services) {
        services.TryAddScoped<IBackendFeatureFlagEvaluator, OpenFeatureFlagEvaluator>();

        return services;
    }
}
