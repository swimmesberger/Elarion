using Elarion.Abstractions.Contracts;
using Elarion.Identity;
using Elarion.MultiTenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Devices;

/// <summary>What the registration of every device store shares.</summary>
internal static class DeviceRegistration {
    /// <summary>
    /// Registers the rules over a store, in place of an earlier one, and applies <paramref name="configure"/> to the
    /// host's one <see cref="DeviceOptions"/>.
    /// </summary>
    public static void AddCore(IServiceCollection services, Action<DeviceOptions>? configure) {
        ArgumentNullException.ThrowIfNull(services);

        var options = FindOptions(services);
        if (options is null) {
            options = new DeviceOptions();
            services.AddSingleton(options);
            services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(DevicesJsonContext.Default));
        }

        configure?.Invoke(options);
        options.Validate();

        services.TryAddSingleton(TimeProvider.System);
        // The module's operations name the device they changed in the audit scope; the trail is the host's choice.
        services.AddElarionAuditing();
        // The JSON contracts a status is read and written with.
        services.AddElarionJson();
        services.RemoveAll<IDevices>();
        services.AddScoped<IDevices, DeviceService>();
        services.RemoveAll<IDeviceCredentials>();
        services.AddSingleton<IDeviceCredentials, DeviceCredentialService>();
        services.RemoveAll<IDeviceStore>();
        services.RemoveAll<IDeviceCredentialStore>();
        services.RemoveAll<IDevicePresenceStore>();
        services.RemoveAll<IDeviceOpenWorkStore>();
        // It holds a ledger in memory, which a store on PostgreSQL replaces.
        services.RemoveAll<InMemoryDeviceOpenWorkStore>();
        services.RemoveAll<IDeviceLinkStore>();
        services.RemoveAll<IDeviceConfigurations>();
        services.AddScoped<IDeviceConfigurations, DeviceConfigurationService>();
        services.RemoveAll<IDeviceCommands>();
        services.AddScoped<IDeviceCommands, DeviceCommandService>();
        // A device is asked over its connection.
        services.AddElarionConnections();
        services.RemoveAll<IDeviceCalls>();
        services.AddScoped<IDeviceCalls, DeviceCallService>();
        services.TryAddScoped<DeviceOpenWorkReader>();
        AddDeclarations(services);
        services.TryAddSingleton<DeviceCommandLayer>();
        services.TryAddSingleton<DeviceLinkWakes>();
        services.TryAddSingleton<DeviceLinks>();
        services.TryAddSingleton<IDeviceLinks>(static provider => provider.GetRequiredService<DeviceLinks>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DeviceLinks>(
            static provider => provider.GetRequiredService<DeviceLinks>()));
        services.TryAddSingleton<DeviceContacts>();
        services.TryAddSingleton<DeviceChangeFeed>();
        services.TryAddSingleton<HmacChallengeVerifier>(static provider => new HmacChallengeVerifier(
            provider.GetRequiredService<IDeviceCredentials>(), provider.GetService<ClaimsCurrentUserOptions>(),
            provider.GetService<TenantScopingOptions>()) {
            Contacts = provider.GetRequiredService<DeviceContacts>()
        });
        services.TryAddSingleton<DevicePresenceService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DevicePresenceService>(
            static provider => provider.GetRequiredService<DevicePresenceService>()));
    }

    /// <summary>What the application's modules declare: device kinds and commands. It needs no store.</summary>
    public static void AddDeclarations(IServiceCollection services) {
        services.TryAddSingleton<DeviceCommandCatalog>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStoredContracts, DeviceCommandStoredContracts>());
        services.TryAddSingleton<DeviceKinds>(static provider => new DeviceKinds(
            provider.GetServices<DeviceKindDescriptor>(), provider.GetService<IConfiguration>()));
    }

    /// <summary>The options an earlier call registered, or null.</summary>
    public static DeviceOptions? FindOptions(IServiceCollection services) {
        // A keyed descriptor throws when its instance is read, so it is skipped.
        var descriptor = services.LastOrDefault(static candidate =>
            candidate.ServiceType == typeof(DeviceOptions) && !candidate.IsKeyedService);
        if (descriptor is null) return null;
        return descriptor.ImplementationInstance as DeviceOptions ?? throw new InvalidOperationException(
            "DeviceOptions is registered with a factory or a type. Configure it on the call that registers the store, "
            + "for example AddElarionPostgreSqlDevices(options => …).");
    }
}
