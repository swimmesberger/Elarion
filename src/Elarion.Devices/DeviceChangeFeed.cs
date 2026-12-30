using Elarion.Abstractions.ClientEvents;
using Elarion.ClientEventFeeds;
using Elarion.Devices.Operations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Devices;

/// <summary>One change of a device as <c>devices.changed</c> tells it (spec 0120, FR-039).</summary>
/// <param name="Id">The device's id.</param>
/// <param name="State">Its state after the change; null for a change of its configuration or its commands.</param>
/// <param name="Presence">Its presence after the change; null like <paramref name="State"/>.</param>
/// <param name="Tenant">Its tenant, or <see langword="null"/>.</param>
internal sealed record DeviceChange(string Id, DeviceState? State, DevicePresence? Presence, string? Tenant) {
    public static DeviceChange Of(DeviceEntry device, DeviceKinds kinds) {
        return new DeviceChange(device.Id, device.State, kinds.PresenceOf(device), device.TenantId);
    }

    /// <summary>Its configuration was applied or failed, or a command of it was sent or changed its state (spec 0121).</summary>
    public static DeviceChange OfWork(string deviceId, string? tenant) {
        return new DeviceChange(deviceId, null, null, tenant);
    }
}

/// <summary>
/// Publishes committed changes of devices as the client event <c>devices.changed</c>, on this node and without making the
/// caller wait (<see cref="ClientEventFeed{TKey, TChange, TEvent}"/> says how). It is off when the host has no client
/// events or the module is switched off.
/// </summary>
internal sealed class DeviceChangeFeed(IServiceProvider services, TimeProvider time, ILogger<DeviceChangeFeed>? logger = null)
    : ClientEventFeed<string, DeviceChange, DeviceChanged>(services, time, logger ?? NullLogger<DeviceChangeFeed>.Instance) {
    internal static readonly TimeSpan Window = ClientEventFeedLimits.Window;

    internal const int MostChanges = ClientEventFeedLimits.MostChanges;

    /// <inheritdoc />
    protected override DeviceChanged ReadAgain { get; } = new() { ReadAgain = true };

    /// <inheritdoc />
    protected override string KeyOf(DeviceChange change) => change.Id;

    /// <inheritdoc />
    protected override ClientEventScope AudienceOf(DeviceChange change) {
        return change.Tenant is { } tenant ? ClientEventScope.Store(tenant) : ClientEventScope.OwnStore;
    }

    /// <inheritdoc />
    protected override DeviceChanged ToEvent(DeviceChange change) {
        return new DeviceChanged { Id = change.Id, State = change.State, Presence = change.Presence };
    }
}
