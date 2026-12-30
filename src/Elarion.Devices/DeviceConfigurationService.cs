using Elarion.Abstractions;
using Elarion.Sql;

namespace Elarion.Devices;

/// <summary>The rules of <see cref="IDeviceConfigurations"/>.</summary>
internal sealed class DeviceConfigurationService(
    IDeviceStore devices,
    IDeviceOpenWorkStore store,
    DeviceKinds kinds) : IDeviceConfigurations {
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

        var found = await devices.FindManyAsync(ids, cancellationToken).ConfigureAwait(false);
        if (found.Count < ids.Count) return DeviceErrors.NotFound;
        if (found.Any(device => !IsConfigured(device))) return DeviceErrors.NotConfigured;

        await store.RaiseAsync([.. ids.Order(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    /// <inheritdoc />
    public async ValueTask<DeviceConfigurationState?> FindAsync(string deviceId,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var device = await devices.FindAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null || !IsConfigured(device)) return null;

        return (await store.FindConfigurationAsync(deviceId, cancellationToken).ConfigureAwait(false)).ToState();
    }

    private bool IsConfigured(DeviceEntry device) {
        return kinds.Find(device.Kind)?.Configuration is not null;
    }
}
