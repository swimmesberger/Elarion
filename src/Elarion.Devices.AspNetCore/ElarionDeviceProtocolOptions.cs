using Elarion.DeviceProtocol;

namespace Elarion.Devices.AspNetCore;

/// <summary>What a host can set for the device protocol (<c>MapElarionDeviceProtocol</c>).</summary>
public sealed class ElarionDeviceProtocolOptions {
    /// <summary>
    /// The largest message in either way of calling, 64 KB unless set. A device is told it in the answer of its hello. A
    /// configuration can be 48 KB, so a host that lowers it below that must keep its configurations smaller as well.
    /// </summary>
    public int MaxMessageBytes { get; set; } = DeviceProtocolNames.MaxMessageBytes;

    /// <summary>
    /// The time over which devices spread their return after their link ended, 30 seconds unless set, so that a whole fleet does
    /// not sign in within one second after a restart. Raise it for thousands of devices on a node.
    /// </summary>
    public TimeSpan ReconnectSpread { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often a device whose kind has no <c>OfflineAfter</c> is asked to report, five minutes unless set. One whose kind has a
    /// limit is asked to report three times within it.
    /// </summary>
    public TimeSpan ReportInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often a linked device is pinged, 30 seconds unless set. One that does not answer within 15 seconds has lost its link.
    /// </summary>
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(30);

    internal void Validate() {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxMessageBytes, 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(ReconnectSpread, TimeSpan.FromSeconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(ReportInterval, TimeSpan.FromSeconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(PingInterval, TimeSpan.FromSeconds(1));
    }
}
