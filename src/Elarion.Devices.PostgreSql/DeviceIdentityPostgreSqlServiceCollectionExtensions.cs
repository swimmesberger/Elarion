using Elarion;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Devices.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Wires the durable device identity stores on the SQL session (ADR-0054, ADR-0145).</summary>
public static class DeviceIdentityPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers the full device identity chain (<c>AddElarionDeviceIdentity</c>: <see cref="IDevicePairingService"/>,
    /// <see cref="HmacChallengeVerifier"/>) with the durable <see cref="IDeviceKeyStore"/> and
    /// <see cref="IPairingCodeStore"/>, and their migration stream <c>Elarion.Devices</c>, which creates
    /// <c>elarion_device_keys</c> and <c>elarion_device_pairing_codes</c>.
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>). The stores work on a session of
    /// their own per call, outside the request's unit of work.
    /// <para>
    /// Device keys are stored encrypted (ADR-0262), so the host also registers an <c>IColumnProtector</c>:
    /// <c>AddElarionColumnProtection()</c> from <c>Elarion.DataProtection</c>, or its own. Without one it does not start.
    /// Register the migration plan before this call: keys a version before ADR-0262 stored in the clear are encrypted
    /// when the host starts, after the plan has run.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional provisioning defaults (code length, alphabet, lifetime, key size).</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlDeviceIdentity(
        this IServiceCollection services,
        Action<DeviceProvisioningOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionDeviceIdentity(configure);
        services.RemoveAll<IDeviceKeyStore>();
        services.AddSingleton<IDeviceKeyStore, PostgreSqlDeviceKeyStore>();
        services.RemoveAll<IPairingCodeStore>();
        services.AddSingleton<IPairingCodeStore, PostgreSqlPairingCodeStore>();

        StoreDatabase.AddStream(services, DeviceIdentityMigrations.Stream);
        services.AddCodeMigration<DeviceIdentityTablesMigration>();
        services.AddCodeMigration<DeviceKeyProtectionMigration>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DeviceKeyProtectionStart>());
        return services;
    }
}
