using Elarion.AspNetCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the operation wire's services for a host that composes without <c>builder.AddElarion()</c>.</summary>
public static class ElarionOperationsServiceCollectionExtensions {
    /// <summary>
    /// Registers what <c>MapElarionOperations</c> needs besides the host's <c>OperationDispatcher</c> and canonical JSON
    /// options. <c>builder.AddElarion()</c> calls it when a composed module has an operation on the wire; call it only
    /// for a host wired by hand.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddElarionOperations(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionHttpJson();
        services.TryAddSingleton<ElarionOperationsMap>();
        return services;
    }
}
