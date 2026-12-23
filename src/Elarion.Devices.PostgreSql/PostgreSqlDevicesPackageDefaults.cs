using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Elarion.Devices.PostgreSql;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Devices.PostgreSql.PostgreSqlDevicesPackageDefaults")]

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// What <c>Elarion.Devices.PostgreSql</c> adds to a host composed with <c>AddElarion</c> (ADR-0152): the start check that
/// refuses a host that stores device keys and registered nothing to encrypt them with (ADR-0262). It registers no store;
/// a host opts into them with <c>AddElarionPostgreSqlDeviceIdentity</c>.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlDevicesPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var services = elarion.Services;
        elarion.CheckAtStart(provider => ProtectorGap(services, provider));
    }

    // The store is looked up by its registration, which the host may add after AddElarion: resolving it would construct
    // it, which is what fails without a protector.
    private static string? ProtectorGap(IServiceCollection services, IServiceProvider provider) {
        var store = services.LastOrDefault(static descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IDeviceKeyStore));
        return store?.ImplementationType == typeof(PostgreSqlDeviceKeyStore) && provider.GetService<IColumnProtector>() is null
            ? DeviceKeyCipher.MissingProtector
            : null;
    }
}
