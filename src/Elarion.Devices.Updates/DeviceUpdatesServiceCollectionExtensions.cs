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
    /// Registers <see cref="IDeviceReleases"/> and <see cref="IDeviceUpdates"/>, the devices they belong to where the host has none, and the
    /// migration stream <c>Elarion.Devices.Updates</c> that creates their tables. <c>MapElarionDeviceProtocol</c> then offers
    /// releases to the devices that report.
    /// </summary>
    /// <remarks>
    /// The composition entry calls it on a host with PostgreSQL as soon as something uses device updates; the host calls it to set
    /// the public key of its build, before or after <c>AddElarion</c>. A host composed with <c>AddElarion</c> that has no key
    /// refuses to start.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets the options, with at least one public key; a repeated call changes the same ones.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">A key is not the public half of a P-256 key, or
    /// <see cref="DeviceUpdateOptions.ReturnsWithin"/> is out of its range.</exception>
    public static IServiceCollection AddElarionDeviceUpdates(this IServiceCollection services,
        Action<DeviceUpdateOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.LastOrDefault(static descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(DeviceUpdateOptions))?.ImplementationInstance as DeviceUpdateOptions;
        if (options is null) services.AddSingleton(options = new DeviceUpdateOptions());
        configure?.Invoke(options);
        if (options.Mistake() is { } mistake) throw new InvalidOperationException(mistake);

        if (services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(IDeviceStore)))
            services.AddElarionPostgreSqlDevices();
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
