using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;

namespace Elarion.Devices.Operations;

/// <summary>
/// The client event <c>devices.changed</c> (spec 0120, FR-039): a device was created or refused a chip, or changed its name,
/// kind, state, presence, versions or status, its configuration was applied or failed, or a command of it was sent or changed
/// its state (spec 0121, FR-041). A page that shows the device reads it again; one that lists devices reads its
/// list again.
/// </summary>
/// <remarks>
/// <para>
/// <b>Who receives it.</b> The topic is per tenant and requires the permission of <c>devices.get</c>: a subscriber in a tenant
/// receives the changes of that tenant's devices, a subscriber in no tenant those of every device. A device receives none,
/// whatever it is granted.
/// </para>
/// <para>
/// <b>What it carries.</b> The device's id, its state and its presence, nothing the device reported. That a device made
/// contact again and nothing else changed is no event.
/// </para>
/// <para>
/// <b>Read again.</b> Each node keeps the last change of each device for a quarter of a second and sends one event per
/// device. When more than 50 devices of one tenant, or of no tenant, changed in that time it sends one event with
/// <see cref="ReadAgain"/> set and no device instead. Like every client event it is a hint that may be lost: a subscriber
/// reads again when it reconnects.
/// </para>
/// </remarks>
[ClientEvent("devices.changed")]
[PerTenant]
[RequirePermission(DevicesModule.Resource, "get")]
[RequirePolicy(DevicesModule.PeoplePolicy)]
public sealed record DeviceChanged : IClientEvent {
    /// <summary>The device's id; <see langword="null"/> on an event that tells to read again.</summary>
    public string? Id { get; init; }

    /// <summary>Its state now; <see langword="null"/> when its configuration or a command changed, or to read again.</summary>
    public DeviceState? State { get; init; }

    /// <summary>Its presence now; <see langword="null"/> when its configuration or a command changed, or to read again.</summary>
    public DevicePresence? Presence { get; init; }

    /// <summary>
    /// Whether more devices changed than one event each would tell: the event names no device, and a subscriber reads again
    /// what it shows.
    /// </summary>
    public bool ReadAgain { get; init; }
}
