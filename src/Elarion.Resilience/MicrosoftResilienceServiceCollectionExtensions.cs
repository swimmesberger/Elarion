using Elarion.Abstractions.Resilience;
using Elarion.Resilience;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the Microsoft/Polly-backed resilience runtime. This is the heavy half of Elarion resilience
/// (it pulls <c>Microsoft.Extensions.Resilience</c>); the policy catalog and metadata registration are
/// dependency-light and live in Elarion core, so referencing this package is what opts an application into the
/// executable pipeline runner.
/// </summary>
public static class MicrosoftResilienceServiceCollectionExtensions {
    /// <summary>Adds the default Microsoft/Polly-backed resilience runtime (policy catalog + pipeline runner).</summary>
    public static IServiceCollection AddElarionResilience(this IServiceCollection services) {
        // The lightweight policy catalog lives in core; ensure it is present, then add the Polly-backed runner.
        services.AddElarionResiliencePolicyCatalog();
        services.TryAddSingleton<IResiliencePipelineRunner, MicrosoftResiliencePipelineRunner>();

        return services;
    }
}
