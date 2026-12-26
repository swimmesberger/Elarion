using Elarion.Abstractions.Messaging;

namespace Elarion.Devices;

/// <summary>
/// A device has been silent for longer than its kind allows (ADR-0270). Published once per silence, in the transaction that
/// marks the device, and consumed in the tenant of the device.
/// </summary>
/// <remarks>
/// It is not published for a device whose kind has no <see cref="DeviceKindAttribute.OfflineAfter"/>, nor because the server
/// itself was away. On a host with a store per tenant a crash can publish it twice.
/// </remarks>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public async ValueTask HandleAsync(DeviceWentOffline e, CancellationToken ct) { … }
/// </code>
/// </example>
public sealed record DeviceWentOffline : IIntegrationEvent {
    /// <summary>The device.</summary>
    public required string DeviceId { get; init; }

    /// <summary>Its kind.</summary>
    public required string Kind { get; init; }

    /// <summary>Its name at that time.</summary>
    public required string Name { get; init; }

    /// <summary>When it was last heard from.</summary>
    public required DateTimeOffset LastSeenAt { get; init; }
}

/// <summary>A device that was offline made contact again (ADR-0270).</summary>
public sealed record DeviceCameBack : IIntegrationEvent {
    /// <summary>The device.</summary>
    public required string DeviceId { get; init; }

    /// <summary>Its kind.</summary>
    public required string Kind { get; init; }

    /// <summary>Its name at that time.</summary>
    public required string Name { get; init; }

    /// <summary>When it made contact.</summary>
    public required DateTimeOffset LastSeenAt { get; init; }

    /// <summary>Since when it was offline: when <see cref="DeviceWentOffline"/> was published.</summary>
    public required DateTimeOffset OfflineSince { get; init; }
}
