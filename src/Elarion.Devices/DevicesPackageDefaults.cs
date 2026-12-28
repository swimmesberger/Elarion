using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Elarion.Devices.Operations;
using Elarion.Devices.PostgreSql;
using Elarion.Hosting.Defaults;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Devices.DevicesPackageDefaults")]

namespace Elarion.Devices;

/// <summary>
/// The default registration of <c>Elarion.Devices</c> (ADR-0152): a host on PostgreSQL gets the devices as soon as something uses
/// them, such as the module <c>Devices</c>. A host on another database registers nothing, and a use then refuses the start (spec
/// 0120, FR-038). So do a host that allows device keys and registered nothing to encrypt them with (ADR-0262), and one that
/// operates its devices with the module and brought only a part of a store of its own.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DevicesPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var services = elarion.Services;
        elarion.CheckAtStart(provider => ProtectorGap(services, provider));
        elarion.CheckAtStart(_ => OtherStoreGap(services));
        if (!elarion.Uses(ElarionCapability.Devices)) return;

        // What the modules declare needs no store, and an application that brings its own IDevices reads it too.
        DeviceRegistration.AddDeclarations(services);
        services.AddElarionAuditing();
        // One of the services over the store may still be the host's own.
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql } && !HasOtherStore(services))
            HostRegistrations.Keep(services, static services => services.AddElarionPostgreSqlDevices(),
                typeof(IDeviceCredentials), typeof(IDeviceConfigurations), typeof(IDeviceCommands), typeof(IDeviceCalls));
    }

    private static bool HasOtherStore(IServiceCollection services) {
        return services.Any(static descriptor =>
            !descriptor.IsKeyedService
            && ((descriptor.ServiceType == typeof(IDevices) && descriptor.ImplementationType != typeof(DeviceService))
                || (descriptor.ServiceType == typeof(IDeviceStore) && descriptor.ImplementationType != typeof(PostgreSqlDeviceStore))));
    }

    // The operations need every one of them, and an application that brings its own IDevices has not brought the others.
    private static string? OtherStoreGap(IServiceCollection services) {
        if (!Has(typeof(ListDevicesHandler)) || !Has(typeof(IDevices))) return null;

        Type[] others = [typeof(IDeviceConfigurations), typeof(IDeviceCommands), typeof(IDeviceCalls)];
        var missing = string.Join(", ", others.Where(type => !Has(type)).Select(static type => type.Name));
        return missing.Length == 0
            ? null
            : $"Module Devices operates the devices of the host's own IDevices, which came without {missing}: register them too, "
              + "or remove the registration of IDevices, and on PostgreSQL the host registers a whole store.";

        bool Has(Type type) {
            return services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == type);
        }
    }

    // Looked up by its registration, which the host may add after AddElarion.
    private static string? ProtectorGap(IServiceCollection services, IServiceProvider provider) {
        var store = services.LastOrDefault(static descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IDeviceStore));
        return store?.ImplementationType == typeof(PostgreSqlDeviceStore)
               && DeviceRegistration.FindOptions(services) is { AllowDeviceKeys: true }
               && provider.GetService<IColumnProtector>() is null
            ? DeviceKeyCipher.MissingProtector
            : null;
    }
}
