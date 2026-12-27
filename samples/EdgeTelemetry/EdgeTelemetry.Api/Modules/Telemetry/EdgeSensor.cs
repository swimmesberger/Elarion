using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Devices;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry;

/// <summary>
/// The devices of this node: what one reports, what it is set to and how long it may be silent before it is offline. The
/// folder <c>firmware</c> of the sample is one of them.
/// </summary>
[DeviceKind(Name, OfflineAfter = "15m")]
public sealed class EdgeSensor : IDeviceKind<SensorStatus>, IConfiguredBy<SensorSettingsSource> {
    /// <summary>The name of the kind, as a release of the firmware names it as well.</summary>
    public const string Name = "edge.sensor";
}

/// <summary>How a device is, as it last said.</summary>
/// <param name="Signal">The strength of its WLAN in dBm.</param>
/// <param name="FreeMemory">In bytes.</param>
public sealed record SensorStatus(int Signal, long FreeMemory);

/// <summary>What a device is told to do all the time.</summary>
/// <param name="IntervalSeconds">The time between two measurements.</param>
public sealed record SensorSettings(int IntervalSeconds);

/// <summary>
/// Answers the settings of a device from the application's own row. Elarion keeps the number of the version a device has, and
/// asks here for the content when the device needs it.
/// </summary>
public sealed class SensorSettingsSource(ISqlSession db) : IDeviceConfigurationSource<SensorSettings> {
    public async ValueTask<Result<SensorSettings>> GetAsync(DeviceIdentity device, CancellationToken ct) {
        var installation = await db.FindAsync(InstallationRow.ByKey(device.Id), ct);
        return installation is null
            ? AppError.NotFound($"Device '{device.Id}' has no installation.")
            : new SensorSettings(installation.IntervalSeconds);
    }
}

/// <summary>Something a device does once: it blinks, so that somebody on a ladder finds it. Of several that wait only the newest counts.</summary>
[DeviceCommand("identify", Expires = "1m", RunsFor = "10m", Replace = true)]
public sealed record Identify([property: Range(1, 300)] int Seconds) : IDeviceCommand<EdgeSensor>;

/// <summary>
/// Asks a device what it measures now, for somebody who waits. Unlike a command it is not stored: a device that is not
/// connected is not asked.
/// </summary>
[ClientCall("sensor.read", Timeout = "5s")]
public sealed record ReadSensor : IClientCall<SensorStatus>;
