using Elarion.Abstractions.Hosting;

namespace Elarion.Devices;

/// <summary>
/// The connections over which this node reaches devices. <c>MapElarionDeviceProtocol</c> uses it; an application with a
/// protocol of its own opens a link for each device that connects, and Elarion hands it what the device is to know, when a
/// change commits on any node (spec 0121, FR-049).
/// </summary>
/// <example>
/// <code>
/// await using var link = await links.OpenAsync(device, target, ct);
/// // Once the device said which configuration it has.
/// await devices.ReportAsync(device.Id, new DeviceReport { Configuration = new() { Applied = version }, Link = link.Number }, ct);
/// link.Start(version);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Devices)]
public interface IDeviceLinks {
    /// <summary>
    /// Makes this the one link of the device: an older one, on whichever node, is told through
    /// <see cref="IDeviceLinkTarget.ReplacedAsync"/>. Nothing is sent before <see cref="IDeviceLink.Start"/>.
    /// </summary>
    ValueTask<IDeviceLink> OpenAsync(DeviceIdentity device, IDeviceLinkTarget target,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the device can be served now. Under a store per tenant its tenant can be suspended or the store behind: tell the
    /// device to come back, not that something it did failed.
    /// </summary>
    ValueTask<bool> CanServeAsync(DeviceIdentity device, CancellationToken cancellationToken = default);
}

/// <summary>The open link of a device. Dispose it when the connection ends.</summary>
public interface IDeviceLink : IAsyncDisposable {
    /// <summary>
    /// Counts the links of the device. A report that carries it (<see cref="DeviceReport.Link"/>) changes nothing once the
    /// device has a newer link.
    /// </summary>
    long Number { get; }

    /// <summary>
    /// Begins to send, or begins anew: the device said hello, and this is the configuration version it has.
    /// </summary>
    /// <param name="appliedConfiguration">The version it has; null or 0 for none.</param>
    void Start(long? appliedConfiguration);
}

/// <summary>What a link calls, one call at a time.</summary>
public interface IDeviceLinkTarget {
    /// <summary>
    /// Sends the device what is open. A failure ends the sending on this link; what was not reported back is sent again when
    /// the device says hello.
    /// </summary>
    ValueTask SendAsync(DeviceOpenWork work, CancellationToken cancellationToken);

    /// <summary>
    /// The device has a newer link, so this connection is to be closed. It must not wait for the link's disposal; after it the
    /// link sends nothing.
    /// </summary>
    ValueTask ReplacedAsync(CancellationToken cancellationToken);
}
