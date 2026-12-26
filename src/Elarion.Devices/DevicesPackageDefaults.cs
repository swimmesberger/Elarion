using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Devices.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Devices.DevicesPackageDefaults")]

namespace Elarion.Devices;

/// <summary>
/// What <c>Elarion.Devices</c> adds to a host composed with <c>AddElarion</c> (ADR-0152): the start check that refuses a
/// host which has the module <c>Devices</c> and no device store (spec 0120, FR-038). It registers no store: which one is
/// the host's choice.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DevicesPackageDefaults : IElarionPackageDefaults {
    internal const string MissingStore =
        "Module Devices operates the application's devices, and no device store is registered: reference "
        + "Elarion.Devices.PostgreSql and call AddElarionPostgreSqlDevices(), or switch the module off by naming it in "
        + "[assembly: SwitchableModules(\"Devices\")] and setting Modules:Devices:Enabled to false.";

    // It stands in until a store is registered, which may be after AddElarion, so that the host is refused with the sentence
    // above and not by the container, which would name a constructor parameter.
    private static readonly Func<IServiceProvider, IDevices> Missing =
        static _ => throw new InvalidOperationException(MissingStore);

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var services = elarion.Services;
        // The module's own registration put its handlers there, unless it is switched off.
        if (services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(ListDevicesHandler)))
            return;

        services.TryAddScoped(Missing);
        services.AddElarionAuditing();
        elarion.CheckAtStart(_ => ReferenceEquals(
            services.LastOrDefault(static descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IDevices))
                ?.ImplementationFactory, Missing)
            ? MissingStore
            : null);
    }
}
