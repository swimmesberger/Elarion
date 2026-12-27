using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Elarion.Devices.Operations;
using Elarion.Devices.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Devices.DevicesPackageDefaults")]

namespace Elarion.Devices;

/// <summary>
/// What <c>Elarion.Devices</c> adds to a host composed with <c>AddElarion</c> (ADR-0152): the start checks that refuse a
/// host which has the module <c>Devices</c> and no device store (spec 0120, FR-038), and one that allows device keys and
/// registered nothing to encrypt them with (ADR-0262). It registers no store: which one is the host's choice.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DevicesPackageDefaults : IElarionPackageDefaults {
    internal const string MissingStore =
        "Module Devices operates the application's devices, and no device store is registered: call "
        + "AddElarionPostgreSqlDevices(), or switch the module off by naming it in "
        + "[assembly: SwitchableModules(\"Devices\")] and setting Modules:Devices:Enabled to false.";

    // It stands in until a store is registered, which may be after AddElarion, so that the host is refused with the sentence
    // above and not by the container, which would name a constructor parameter.
    private static readonly Func<IServiceProvider, IDevices> Missing =
        static _ => throw new InvalidOperationException(MissingStore);

    private static readonly Func<IServiceProvider, IDeviceConfigurations> MissingConfigurations =
        static _ => throw new InvalidOperationException(MissingStore);

    private static readonly Func<IServiceProvider, IDeviceCommands> MissingCommands =
        static _ => throw new InvalidOperationException(MissingStore);

    private static readonly Func<IServiceProvider, IDeviceCalls> MissingCalls =
        static _ => throw new InvalidOperationException(MissingStore);

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var services = elarion.Services;
        elarion.CheckAtStart(provider => ProtectorGap(services, provider));
        // The module's own registration put its handlers there, unless it is switched off.
        if (services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(ListDevicesHandler)))
            return;

        services.TryAddScoped(Missing);
        services.TryAddScoped(MissingConfigurations);
        services.TryAddScoped(MissingCommands);
        services.TryAddScoped(MissingCalls);
        DeviceRegistration.AddDeclarations(services);
        services.AddElarionAuditing();
        // Each by itself: an application that brings its own IDevices has not brought the others.
        elarion.CheckAtStart(_ => IsMissing<IDevices>(services, Missing)
                                  || IsMissing<IDeviceConfigurations>(services, MissingConfigurations)
                                  || IsMissing<IDeviceCommands>(services, MissingCommands)
                                  || IsMissing<IDeviceCalls>(services, MissingCalls)
            ? MissingStore
            : null);
    }

    private static bool IsMissing<TService>(IServiceCollection services, Func<IServiceProvider, TService> standIn) {
        return ReferenceEquals(services.LastOrDefault(static descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(TService))?.ImplementationFactory, standIn);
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
