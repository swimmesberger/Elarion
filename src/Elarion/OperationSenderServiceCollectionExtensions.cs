using Elarion;
using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the typed send through the way in, <see cref="IOperationSender"/>.</summary>
public static class OperationSenderServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IOperationSender"/> (scoped), which sends a request through its operation's way in, so the
    /// scope's user is checked as its caller (ADR-0246). The generated <c>AddElarion</c> registers it.
    /// </summary>
    public static IServiceCollection AddElarionOperationSender(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IOperationSender, OperationSender>();
        return services;
    }
}
