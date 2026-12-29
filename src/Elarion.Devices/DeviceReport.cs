using System.Text.Json;
using Elarion.Abstractions.Connections;

namespace Elarion.Devices;

/// <summary>
/// What a device says about itself (<see cref="IDevices.ReportAsync"/>). Everything is optional, and what is left out stays
/// as it was.
/// </summary>
public sealed record DeviceReport {
    /// <summary>The longest <see cref="SoftwareVersion"/>, <see cref="HardwareModel"/> and <see cref="ProtocolVersion"/>.</summary>
    public const int MaxVersionLength = 64;

    /// <summary>The longest <see cref="RestartReason"/>.</summary>
    public const int MaxReasonLength = 200;

    /// <summary>The largest <see cref="Status"/> as JSON, in bytes.</summary>
    public const int MaxStatusBytes = 16 * 1024;

    /// <summary>The software the device runs.</summary>
    public string? SoftwareVersion { get; init; }

    /// <summary>The model of its hardware.</summary>
    public string? HardwareModel { get; init; }

    /// <summary>The version of the protocol it speaks.</summary>
    public string? ProtocolVersion { get; init; }

    /// <summary>
    /// How long ago it started. The first report of a new start adds one entry to its history. A device that sleeps and
    /// starts anew at each contact leaves it out.
    /// </summary>
    public TimeSpan? Uptime { get; init; }

    /// <summary>Why it last restarted, in the device's words.</summary>
    public string? RestartReason { get; init; }

    /// <summary>
    /// How the device is, in the type its kind declares (<see cref="IDeviceKind{TStatus}"/>); for a kind nobody declared, any
    /// type with a JSON contract, or a <see cref="JsonElement"/>. It must be a JSON object and replaces the one before.
    /// </summary>
    public object? Status { get; init; }

    /// <summary>What happened to it.</summary>
    public IReadOnlyList<DeviceReportEntry> Entries { get; init; } = [];

    /// <summary>Which configuration it has. Ignored for a kind without one.</summary>
    public DeviceConfigurationReport? Configuration { get; init; }

    /// <summary>
    /// What became of a command. One about a command that has ended, or that is not the device's, changes nothing and does not
    /// fail the report.
    /// </summary>
    public ClientCommandReport? Command { get; init; }

    /// <summary>
    /// The number of the link it arrived over (<see cref="IDeviceLink.Number"/>). The report is refused with
    /// <c>device.link_replaced</c> when the device has a newer one.
    /// </summary>
    public long? Link { get; init; }
}

/// <summary>One thing that happened to a device, in its own report.</summary>
public sealed record DeviceReportEntry {
    /// <summary>The longest <see cref="Message"/>.</summary>
    public const int MaxMessageLength = 500;

    /// <summary>The largest <see cref="Data"/> as JSON, in bytes.</summary>
    public const int MaxDataBytes = 4 * 1024;

    /// <summary>The longest <see cref="Key"/>.</summary>
    public const int MaxKeyLength = 64;

    /// <summary>
    /// What it is, for example <c>sensor.failed</c>, in the form of a device kind. No list has to know it, so newer firmware
    /// can send one the server has never seen.
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>A text for people.</summary>
    public string? Message { get; init; }

    /// <summary>Details, a JSON object.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>When it happened by the device's clock; the entry has the server's time as well.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>
    /// Names the entry, so that a device that repeats a report whose answer was lost does not add it twice. Unique per device.
    /// </summary>
    public string? Key { get; init; }
}

/// <summary>What became of a report (<see cref="IDevices.ReportAsync"/>).</summary>
public sealed record DeviceReportReceipt {
    /// <summary>
    /// How many entries were not stored because the device sent more than <see cref="DeviceHistoryLimits.EntriesPerHour"/> in
    /// an hour.
    /// </summary>
    public int DroppedEntries { get; init; }
}

/// <summary>The newest status of a device (<see cref="IDevices.GetStatusAsync{TStatus}"/>).</summary>
/// <typeparam name="TStatus">Its type.</typeparam>
public sealed record DeviceStatus<TStatus> {
    /// <summary>What the device reported.</summary>
    public required TStatus Value { get; init; }

    /// <summary>When.</summary>
    public required DateTimeOffset ReportedAt { get; init; }
}
