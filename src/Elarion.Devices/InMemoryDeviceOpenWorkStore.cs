using Elarion.ClientCommands;

namespace Elarion.Devices;

/// <summary>
/// Versions in memory, beside <see cref="InMemoryDeviceStore"/>, and what is open for a device with the commands of a ledger in
/// memory.
/// </summary>
internal sealed class InMemoryDeviceOpenWorkStore(
    InMemoryDeviceStore devices,
    ICommandLedger<DeviceCommandLayer> commands,
    DeviceChangeFeed feed,
    DeviceLinkWakes wakes) : IDeviceOpenWorkStore, IDeviceLinkStore {
    private readonly Dictionary<string, DeviceConfigurationEntry> _configurations = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public bool Serves(string? tenantId) {
        return true;
    }

    public ValueTask RaiseAsync(IReadOnlyCollection<string> deviceIds, CancellationToken cancellationToken) {
        lock (_lock) {
            foreach (var id in deviceIds) {
                var entry = Configuration(id);
                _configurations[id] = entry with { Wanted = entry.Wanted + 1 };
            }
        }

        foreach (var id in deviceIds) wakes.Wake(id);
        return ValueTask.CompletedTask;
    }

    public ValueTask<DeviceConfigurationEntry> FindConfigurationAsync(string deviceId, CancellationToken cancellationToken) {
        lock (_lock) return ValueTask.FromResult(Configuration(deviceId));
    }

    public ValueTask PutConfigurationAsync(DeviceConfigurationEntry configuration, string? tenantId,
        CancellationToken cancellationToken) {
        lock (_lock)
            _configurations[configuration.DeviceId] = configuration with {
                Wanted = Math.Max(configuration.Wanted, Configuration(configuration.DeviceId).Wanted)
            };
        feed.Changed(DeviceChange.OfWork(configuration.DeviceId, tenantId));
        wakes.Wake(configuration.DeviceId);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<DeviceOpenWorkEntry> TakeOpenAsync(CommandPrincipal device, DateTimeOffset now,
        CancellationToken cancellationToken) {
        // The command first, so that the version is not older than it.
        var command = await commands.TakeAsync(device, now, cancellationToken).ConfigureAwait(false);
        return new DeviceOpenWorkEntry(await FindConfigurationAsync(device.Id, cancellationToken).ConfigureAwait(false), command);
    }

    public ValueTask<long> NextLinkAsync(string deviceId, CancellationToken cancellationToken) {
        return devices.NextLinkAsync(deviceId, cancellationToken);
    }

    public async ValueTask<IReadOnlyDictionary<string, long>> FindLinksAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken) {
        return (await devices.FindManyAsync(deviceIds, cancellationToken).ConfigureAwait(false))
            .ToDictionary(static device => device.Id, static device => device.Status?.Link ?? 0, StringComparer.Ordinal);
    }

    public async ValueTask<IReadOnlyCollection<DeviceLinkPeek>> PeekAsync(IReadOnlyCollection<DeviceIdentity> devices,
        CancellationToken cancellationToken) {
        var next = await commands.PeekAsync([.. devices.Select(static device => device.ToPrincipal())], cancellationToken)
            .ConfigureAwait(false);
        lock (_lock)
            return devices.Select(device => new DeviceLinkPeek(device.Id, Configuration(device.Id).Wanted,
                next.TryGetValue(device.ToPrincipal(), out var command) ? command : null)).ToArray();
    }

    public ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        return commands.DeleteEndedAsync(before, cancellationToken);
    }

    private DeviceConfigurationEntry Configuration(string deviceId) {
        return _configurations.GetValueOrDefault(deviceId) ?? DeviceConfigurationEntry.None(deviceId);
    }
}
