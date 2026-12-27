using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Devices.Updates.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Devices.Updates.DeviceUpdatesPackageDefaults")]

namespace Elarion.Devices.Updates;

/// <summary>
/// What <c>Elarion.Devices.Updates</c> adds to a host composed with <c>AddElarion</c> (ADR-0152): the start check that refuses
/// a host which has the module <c>DeviceUpdates</c> and did not call <c>AddElarionDeviceUpdates</c>, or has no devices on
/// PostgreSQL.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DeviceUpdatesPackageDefaults : IElarionPackageDefaults {
    internal const string Missing =
        "Module DeviceUpdates rolls device software out, and nothing is registered for it: call "
        + "AddElarionDeviceUpdates(options => options.PublicKeys.Add(pem)) beside AddElarionPostgreSqlDevices(), or switch the "
        + "module off by naming it in [assembly: SwitchableModules(\"DeviceUpdates\")] and setting "
        + "Modules:DeviceUpdates:Enabled to false.";

    // It stands in until the host registers the real one, so that the host is refused with the sentence above.
    private static readonly Func<IServiceProvider, IDeviceReleases> Placeholder =
        static _ => throw new InvalidOperationException(Missing);

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var services = elarion.Services;
        if (services.All(static descriptor =>
                descriptor.IsKeyedService || descriptor.ServiceType != typeof(ListDeviceReleasesHandler)))
            return;

        services.TryAddScoped(Placeholder);
        services.AddElarionAuditing();
        elarion.CheckAtStart(_ => ReferenceEquals(Last(services, typeof(IDeviceReleases))?.ImplementationFactory, Placeholder)
                                  || Last(services, typeof(IDeviceStore))?.ImplementationType != typeof(PostgreSql.PostgreSqlDeviceStore)
            ? Missing
            : null);
    }

    private static ServiceDescriptor? Last(IServiceCollection services, Type type) {
        return services.LastOrDefault(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == type);
    }
}
