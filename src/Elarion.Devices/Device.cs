namespace Elarion.Devices;

/// <summary>A device Elarion knows (<see cref="IDevices"/>).</summary>
public sealed record Device {
    /// <summary>
    /// The kind of a device that a version before spec 0111 paired, until <see cref="IDevices.AssignKindAsync"/> sets it.
    /// </summary>
    public const string UnassignedKind = "device";

    /// <summary>The device's id: its user id when it calls, and its principal id on a connection.</summary>
    public required string Id { get; init; }

    /// <summary>What it is, for example <c>greenhouse.valve</c>. It never changes.</summary>
    public required string Kind { get; init; }

    /// <summary>What people call it.</summary>
    public required string Name { get; init; }

    /// <summary>Whether it may sign in.</summary>
    public required DeviceState State { get; init; }

    /// <summary>What the chip says it is, usually its MAC address; a claim of the device, no proof.</summary>
    public string? HardwareId { get; init; }

    /// <summary>The tenant it belongs to, or null.</summary>
    public string? TenantId { get; init; }

    /// <summary>Whether its kind is still to be set with <see cref="IDevices.AssignKindAsync"/>.</summary>
    public bool NeedsKind { get; init; }

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it was last paired; null while it never was.</summary>
    public DateTimeOffset? PairedAt { get; init; }

    /// <summary>
    /// Set when a chip that is another device tried to pair with a code of this one; null again after the next pairing.
    /// </summary>
    public DeviceRefusal? Refusal { get; init; }
}

/// <summary>Why a chip was refused as this device (<see cref="Device.Refusal"/>).</summary>
public sealed record DeviceRefusal {
    /// <summary>When it last happened.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The device the chip already is.</summary>
    public required string KnownDeviceId { get; init; }
}

/// <summary>What a device may do. The numbers are stored.</summary>
public enum DeviceState {
    /// <summary>Created and never paired.</summary>
    Pending = 0,

    /// <summary>Paired or imported; it signs in.</summary>
    Active = 1,

    /// <summary>Kept out by an operator; it keeps its credential.</summary>
    Blocked = 2,

    /// <summary>Out of service for good.</summary>
    Retired = 3
}

/// <summary>One page of <see cref="IDevices.ListAsync"/>.</summary>
public sealed record DevicePage {
    /// <summary>The devices, in the order of their ids.</summary>
    public required IReadOnlyList<Device> Items { get; init; }

    /// <summary>The <see cref="DeviceQuery.After"/> of the next page; null on the last one.</summary>
    public string? Next { get; init; }
}
