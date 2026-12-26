using Elarion.Abstractions;
using Elarion.AmbientTenant;

namespace Elarion.Devices;

/// <summary>The rules of <see cref="IDeviceConfigurations"/>.</summary>
internal sealed class DeviceConfigurationService(
    IDeviceStore devices,
    IDeviceOpenWorkStore store,
    DeviceKinds kinds,
    IServiceProvider services) : IDeviceConfigurations {
    /// <inheritdoc />
    public ValueTask<Result> ChangedAsync(string deviceId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        return ChangedAsync([deviceId], cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<Result> ChangedAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(deviceIds);
        var ids = deviceIds.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return Result.Success();

        var tenant = TenantLabel.Read(services);
        var found = (await devices.FindManyAsync(ids, cancellationToken).ConfigureAwait(false))
            .Where(device => tenant is null || device.TenantId == tenant).ToArray();
        if (found.Length < ids.Count) return DeviceErrors.NotFound;
        if (found.Any(device => !IsConfigured(device))) return DeviceErrors.NotConfigured;

        foreach (var group in found.GroupBy(static device => device.TenantId, StringComparer.Ordinal)) {
            using var inTenant = TenantLabel.Enter(services, group.Key);
            await store.RaiseAsync([.. group.Select(static device => device.Id).Order(StringComparer.Ordinal)],
                cancellationToken).ConfigureAwait(false);
        }

        return Result.Success();
    }

    /// <inheritdoc />
    public async ValueTask<DeviceConfigurationState?> FindAsync(string deviceId,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var device = await devices.FindAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null || !IsConfigured(device)
                           || (TenantLabel.Read(services) is { } tenant && device.TenantId != tenant)) return null;

        using var inTenant = TenantLabel.Enter(services, device.TenantId);
        return (await store.FindConfigurationAsync(deviceId, cancellationToken).ConfigureAwait(false)).ToState();
    }

    private bool IsConfigured(DeviceEntry device) {
        return kinds.Find(device.Kind)?.Configuration is not null && store.Serves(device.TenantId);
    }
}
