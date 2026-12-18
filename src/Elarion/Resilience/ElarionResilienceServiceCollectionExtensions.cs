using Elarion.Abstractions.Resilience;
using Elarion.Resilience;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers Elarion resilience integration services.
/// </summary>
public static class ElarionResilienceServiceCollectionExtensions {
    /// <summary>
    /// Adds the dependency-light in-memory resilience policy catalog (<see cref="IResiliencePolicyCatalog"/>).
    /// This carries no third-party runtime dependency and is where a pipeline runner resolves policy metadata;
    /// the executable Polly-backed pipeline runner is opt-in via <c>AddElarionResilience</c> in the
    /// <c>Elarion.Resilience</c> package.
    /// </summary>
    public static IServiceCollection AddElarionResiliencePolicyCatalog(this IServiceCollection services) {
        // Note 29: TryAdd keeps host applications free to replace these services with custom implementations.
        services.TryAddSingleton<InMemoryResiliencePolicyCatalog>();
        services.TryAddSingleton<IResiliencePolicyCatalog>(sp =>
            sp.GetRequiredService<InMemoryResiliencePolicyCatalog>());
        return services;
    }

    /// <summary>Adds framework-owned metadata for a generated resilience policy.</summary>
    public static IServiceCollection AddElarionResiliencePolicyMetadata(
        this IServiceCollection services,
        ResiliencePolicyMetadata metadata) {
        // Note 30: Metadata is separate from the executable pipeline so a durable job's retry can calculate future due
        // times.
        services.AddSingleton(new ResiliencePolicyMetadataRegistration { Metadata = metadata });
        return services;
    }
}
