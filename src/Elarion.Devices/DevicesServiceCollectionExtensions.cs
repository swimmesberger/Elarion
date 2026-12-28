using Elarion.ClientCommands;
using Elarion.Devices;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers devices in memory (spec 0111).</summary>
public static class DevicesServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IDevices"/>, <see cref="IDeviceCredentials"/> and <see cref="HmacChallengeVerifier"/> with the
    /// devices in memory: for tests and single-node demos, because the devices are gone with the process and a call is
    /// not part of the caller's unit of work. An application registers <c>AddElarionPostgreSqlDevices()</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Changes the options; a repeated call changes the same ones.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionInMemoryDevices(
        this IServiceCollection services, Action<DeviceOptions>? configure = null) {
        DeviceRegistration.AddCore(services, configure);
        services.AddSingleton<InMemoryDeviceStore>();
        services.AddSingleton<IDeviceStore>(static provider => provider.GetRequiredService<InMemoryDeviceStore>());
        services.AddSingleton<IDeviceCredentialStore>(
            static provider => provider.GetRequiredService<InMemoryDeviceStore>());
        CommandLedgerRegistration.AddInMemoryLedger<DeviceCommandLayer>(services);
        services.AddSingleton<InMemoryDeviceOpenWorkStore>();
        services.AddSingleton<IDeviceOpenWorkStore>(static provider => provider.GetRequiredService<InMemoryDeviceOpenWorkStore>());
        services.AddSingleton<IDeviceLinkStore>(static provider => provider.GetRequiredService<InMemoryDeviceOpenWorkStore>());
        services.AddSingleton<IDevicePresenceStore>(
            static provider => provider.GetRequiredService<InMemoryDeviceStore>());
        return services;
    }
}
