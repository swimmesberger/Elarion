using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Devices.Updates.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Devices.Updates.DeviceUpdatesPackageDefaults")]

namespace Elarion.Devices.Updates;

/// <summary>
/// The default registration of <c>Elarion.Devices.Updates</c> (ADR-0152): a host on PostgreSQL gets the store of releases, beside the
/// devices, as soon as something uses it. A host that runs such a use refuses to start without the public key of its build.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DeviceUpdatesPackageDefaults : IElarionPackageDefaults {
    internal const string OtherStore =
        "Device updates keep their rollouts beside the devices in PostgreSQL, and the host registers another store of devices. "
        + "Remove that registration: on PostgreSQL the host registers the devices by itself.";

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (!elarion.Uses(ElarionCapability.DeviceUpdates) || elarion.Database is not { Kind: ElarionDatabaseKind.PostgreSql })
            return;

        elarion.Services.AddElarionDeviceUpdates();
        elarion.CheckAtStart(Gap);
    }

    // Only the host knows the key its build signs with, and only a node that runs the module needs it.
    private static string? Gap(IServiceProvider provider) {
        if (!provider.GetServices<ElarionCapabilityUse>().Any(static use => use is { Capability: ElarionCapability.DeviceUpdates, IsRequired: true }))
            return null;

        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetService<IDeviceStore>() is not PostgreSql.PostgreSqlDeviceStore
            ? OtherStore
            : provider.GetRequiredService<DeviceUpdateOptions>().Problem();
    }
}
