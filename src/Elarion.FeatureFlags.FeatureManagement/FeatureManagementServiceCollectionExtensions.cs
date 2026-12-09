using Elarion.FeatureFlags.OpenFeature;
using Microsoft.Extensions.Configuration;
using OpenFeature;
using OpenFeature.Contrib.Providers.FeatureManagement;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registration helper for the Microsoft.FeatureManagement-backed default Elarion feature-flag provider.
/// </summary>
public static class FeatureManagementServiceCollectionExtensions {
    /// <summary>
    /// Registers the Microsoft.FeatureManagement OpenFeature provider as the backend behind Elarion's
    /// OpenFeature-backed <see cref="Elarion.Abstractions.Features.IBackendFeatureFlagEvaluator"/>, the single owner of
    /// every <c>[BackendFeatureFlag]</c>. Flag definitions are read
    /// from <paramref name="configuration"/> (the conventional <c>FeatureManagement</c>/<c>feature_management</c>
    /// section), so a declared backend flag works out of the box. This is one line of sugar over
    /// <c>AddOpenFeature(...)</c> + <c>AddElarionOpenFeature()</c> — to use a different OpenFeature provider, call
    /// those directly instead.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration carrying the feature flag definitions.</param>
    public static IServiceCollection AddElarionFeatureManagement(
        this IServiceCollection services,
        IConfiguration configuration) {
        services.AddOpenFeature(builder =>
            builder.AddProvider(_ => new FeatureManagementProvider(configuration)));

        services.AddElarionOpenFeature();

        return services;
    }
}
