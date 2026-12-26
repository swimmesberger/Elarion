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
        }

        configure?.Invoke(options);
        options.Validate();

        services.TryAddSingleton(TimeProvider.System);
        services.RemoveAll<IDevices>();
        services.AddScoped<IDevices, DeviceService>();
        services.RemoveAll<IDeviceCredentials>();
        services.AddSingleton<IDeviceCredentials, DeviceCredentialService>();
        services.RemoveAll<IDeviceStore>();
        services.RemoveAll<IDeviceCredentialStore>();
        services.TryAddSingleton<HmacChallengeVerifier>();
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
