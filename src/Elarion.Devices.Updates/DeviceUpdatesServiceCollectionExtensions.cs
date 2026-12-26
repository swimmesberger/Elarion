using Elarion.Devices;
using Elarion.Devices.Updates;
using Elarion.Devices.Updates.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers updates of device software (spec 0131, ADR-0281).</summary>
public static class DeviceUpdatesServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IDeviceReleases"/> and <see cref="IDeviceUpdates"/> beside the devices of
    /// <c>AddElarionPostgreSqlDevices()</c>, and the migration stream <c>Elarion.Devices.Updates</c> that creates their tables.
    /// <c>MapElarionDeviceProtocol</c> then offers releases to the devices that report.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets the options, with at least one public key; a repeated call changes the same ones.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">There is no public key, or one that cannot be used.</exception>
    public static IServiceCollection AddElarionDeviceUpdates(this IServiceCollection services,
        Action<DeviceUpdateOptions> configure) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = services.LastOrDefault(static descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(DeviceUpdateOptions))?.ImplementationInstance as DeviceUpdateOptions;
        if (options is null) services.AddSingleton(options = new DeviceUpdateOptions());
        configure(options);
        if (options.Problem() is { } problem) throw new InvalidOperationException(problem);

        services.TryAddSingleton(TimeProvider.System);
        services.AddElarionAuditing();
        services.RemoveAll<IDeviceReleases>();
        services.AddScoped<IDeviceReleases, DeviceReleaseService>();
        services.RemoveAll<IDeviceUpdates>();
        services.AddScoped<IDeviceUpdates, DeviceUpdateService>();
        StoreDatabase.AddStream(services, DeviceUpdateMigrations.Stream);
        services.AddCodeMigration<DeviceUpdateTablesMigration>();
        return services;
    }
}
