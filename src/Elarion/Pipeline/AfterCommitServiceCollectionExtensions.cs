using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for <see cref="IAfterCommit"/>.</summary>
public static class AfterCommitServiceCollectionExtensions {
    /// <summary>
    /// Registers the scoped <see cref="IAfterCommit"/>. The generated <c>AddElarion</c> calls it; once it is registered,
    /// the generated pipeline of every scoped handler attaches <see cref="AfterCommitDecorator{TRequest,TResponse}"/>.
    /// </summary>
    public static IServiceCollection AddElarionAfterCommit(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<AfterCommitWork>();
        services.TryAddScoped<IAfterCommit>(static sp => sp.GetRequiredService<AfterCommitWork>());
        return services;
    }
}
