using Elarion.Abstractions.Dispatch;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the admission of operations.</summary>
public static class ElarionOperationAdmissionServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IOperationAdmission"/>, which asks the rate limit policy of an operation (ADR-0286).
    /// <c>AddElarion</c> and <c>AddElarionRateLimit</c> do; idempotent.
    /// </summary>
    public static IServiceCollection AddElarionOperationAdmission(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<OperationAdmission>();
        services.TryAddScoped<IOperationAdmission>(static sp => sp.GetRequiredService<OperationAdmission>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDispatchScopeInitializer, OperationAdmissionScopeInitializer>());
        return services;
    }
}
