using Elarion.Abstractions.Connections;
using Elarion.Connections;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the connection kernel: the node-local registry, the client-events bridge and client calls.</summary>
public static class ConnectionsServiceCollectionExtensions {
    /// <summary>
    /// Adds the connection kernel services (idempotent; later <paramref name="configure"/> delegates
    /// compose onto the same <see cref="ElarionConnectionsOptions"/> instance). Adapters resolve
    /// <see cref="IClientConnectionRegistry"/> to report lifecycle edges and
    /// <see cref="ClientConnectionEventBridge"/> to serve client-event subscriptions; hosts add their own
    /// <see cref="IClientConnectionObserver"/>s with <c>TryAddEnumerable</c>. <see cref="IClientCalls"/> asks a connected
    /// client. Client-event bridging
    /// additionally requires <c>AddElarionClientEvents</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional kernel-wide connection options (e.g.
    /// <see cref="ElarionConnectionsOptions.DefaultInvokeTimeout"/>).</param>
    public static IServiceCollection AddElarionConnections(
        this IServiceCollection services, Action<ElarionConnectionsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        // Compose repeat calls onto the one instance this method registered. Keyed descriptors are
        // skipped (reading ImplementationInstance on them throws); a host-registered non-instance
        // descriptor fails loud instead of being silently shadowed by a fresh default.
        var descriptor = services.LastOrDefault(candidate =>
            candidate.ServiceType == typeof(ElarionConnectionsOptions) && !candidate.IsKeyedService);
        if (descriptor is not null && descriptor.ImplementationInstance is not ElarionConnectionsOptions)
            throw new InvalidOperationException(
                "ElarionConnectionsOptions is already registered with a factory or implementation type. "
                + "Configure connections via AddElarionConnections(options => …) instead of registering the options yourself.");

        var existing = descriptor?.ImplementationInstance as ElarionConnectionsOptions;
        var options = existing ?? new ElarionConnectionsOptions();
        configure?.Invoke(options);
        if (options.DefaultInvokeTimeout is { } timeout
            && timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentException(
                "DefaultInvokeTimeout must be positive, Timeout.InfiniteTimeSpan, or null.", nameof(configure));

        if (options.MaxIdentityMetadataEntries < 0)
            throw new ArgumentException("MaxIdentityMetadataEntries must be non-negative.", nameof(configure));

        if (options.MaxIdentityMetadataKeyLength <= 0)
            throw new ArgumentException("MaxIdentityMetadataKeyLength must be positive.", nameof(configure));

        if (options.MaxIdentityMetadataValueLength < 0)
            throw new ArgumentException("MaxIdentityMetadataValueLength must be non-negative.", nameof(configure));

        if (options.MaxPrincipalIdentities <= 0)
            throw new ArgumentException("MaxPrincipalIdentities must be positive.", nameof(configure));

        if (options.MaxPrincipalClaims < 0)
            throw new ArgumentException("MaxPrincipalClaims must be non-negative.", nameof(configure));

        if (options.MaxPrincipalActorDepth < 0)
            throw new ArgumentException("MaxPrincipalActorDepth must be non-negative.", nameof(configure));

        if (existing is null) services.AddSingleton(options);

        services.TryAddSingleton<IClientConnectionRegistry, ClientConnectionRegistry>();
        services.TryAddSingleton<ClientConnectionEventBridge>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IClientConnectionObserver, ClientConnectionEventBridgeObserver>());
        // A connection ends with the sign-in behind it (spec 0141).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IClientConnectionObserver, ClientConnectionSignIns>());
        AddClientCalls(services);
        return services;
    }

    private static void AddClientCalls(IServiceCollection services) {
        services.AddElarionJson();
        services.TryAddSingleton<ClientCallCatalog>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ClientCallCatalog>(
            static provider => provider.GetRequiredService<ClientCallCatalog>()));
        services.TryAddSingleton<ClientCallDelivery>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IClientConnectionObserver, ClientCallDelivery>(
            static provider => provider.GetRequiredService<ClientCallDelivery>()));
        services.TryAddSingleton<IClientCallReceiver>(static provider => provider.GetRequiredService<ClientCallDelivery>());
        services.TryAddScoped<IClientCalls, ClientCalls>();
    }
}
