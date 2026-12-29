using Elarion.Abstractions.Coordination;
using Elarion.Coordination;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the hints between the nodes of a host (ADR-0300).</summary>
public static class NodeHintsServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="INodeHints"/> and <see cref="ICommitHints"/>. The generated <c>AddElarion</c> calls it, and so does
    /// every package that uses them. An <see cref="INodeHints"/> of the application's own stays, whichever comes first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The options from code; the host's configuration wins over them.</param>
    public static IServiceCollection AddElarionNodeHints(this IServiceCollection services,
        Action<NodeHintsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions();
        if (configure is not null) services.Configure(configure);
        // After every Configure, so that a deployment has the last word.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<NodeHintsOptions>, NodeHintsConfiguration>(
            static sp => new NodeHintsConfiguration(sp.GetService<IConfiguration>())));
        services.TryAddSingleton<INodeHints>(static sp => {
            if (sp.GetRequiredService<IOptions<NodeHintsOptions>>().Value.SeveralNodes) {
                var provider = sp.GetService<INodeHintsProvider>() ?? throw new InvalidOperationException(
                    $"'{NodeHintsOptions.SeveralNodesKey}' is true, but nothing carries hints between the nodes of this host. PostgreSQL "
                    + "does. A host without it registers an INodeHints of its own, or runs as one node.");
                if (provider.Create() is { } hints) return hints;
            }

            return new InProcessNodeHints(sp.GetService<ILogger<InProcessNodeHints>>() ?? NullLogger<InProcessNodeHints>.Instance);
        });
        // The SQL session, whichever of the two is registered first, takes this one's place.
        services.TryAddScoped<ICommitHints, DirectCommitHints>();
        return services;
    }

    /// <summary>
    /// For the package of a database, not for an application: the hints between the nodes that use it, and the check that finds a
    /// second one. The first provider that is registered stays.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="provider">Builds what the database brings, once.</param>
    public static IServiceCollection AddElarionNodeHintsProvider(this IServiceCollection services,
        Func<IServiceProvider, INodeHintsProvider> provider) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(provider);
        services.AddElarionNodeHints();
        services.TryAddSingleton(provider);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OtherNodesCheck>(static sp => new OtherNodesCheck(
            sp.GetRequiredService<INodeHints>(), sp.GetRequiredService<INodeHintsProvider>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetService<ILogger<OtherNodesCheck>>() ?? NullLogger<OtherNodesCheck>.Instance)));
        return services;
    }
}
