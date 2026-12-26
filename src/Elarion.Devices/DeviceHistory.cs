using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.Devices;

/// <summary>One entry of a device's history (<see cref="IDevices.ListHistoryAsync"/>). It is no audit trail.</summary>
public sealed record DeviceHistoryEntry {
    /// <summary>Its number; a later entry has a higher one.</summary>
    public required long Id { get; init; }

    /// <summary>Who wrote it.</summary>
    public required DeviceHistorySource Source { get; init; }

    /// <summary>What happened: one of <see cref="DeviceHistoryKinds"/> from Elarion, anything from the device.</summary>
    public required string Kind { get; init; }

    /// <summary>When the server noted it.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>When it happened by the device's clock.</summary>
    public DateTimeOffset? DeviceAt { get; init; }

    /// <summary>A text; what it holds for the entries of Elarion is said at <see cref="DeviceHistoryKinds"/>.</summary>
    public string? Message { get; init; }

    /// <summary>Details, a JSON object of the device.</summary>
    public JsonElement? Data { get; init; }
}

/// <summary>Who wrote a history entry. The numbers are stored.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceHistorySource>))]
public enum DeviceHistorySource {
    /// <summary>Elarion, about something it did or noticed.</summary>
    Elarion = 0,

    /// <summary>The device, in a report.</summary>
    Device = 1
}

/// <summary>The kinds of the entries Elarion writes itself (<see cref="DeviceHistorySource.Elarion"/>).</summary>
public static class DeviceHistoryKinds {
    /// <summary>The device was created or imported.</summary>
    public const string Created = "created";

    /// <summary>The device was paired.</summary>
    public const string Paired = "paired";

    /// <summary>A chip that is another device tried to pair as this one; the message is the other device's id.</summary>
    public const string Refused = "refused";

    /// <summary>The device got another name; the message is the earlier one.</summary>
    public const string Renamed = "renamed";

    /// <summary>The device was blocked.</summary>
    public const string Blocked = "blocked";

    /// <summary>The device was let in again.</summary>
    public const string Unblocked = "unblocked";

    /// <summary>The device was taken out of service.</summary>
    public const string Retired = "retired";

    /// <summary>The device was silent for too long.</summary>
    public const string WentOffline = "offline";

    /// <summary>The device made contact again.</summary>
    public const string CameBack = "online";

    /// <summary>The device reported a new start; the message is its reason.</summary>
    public const string Restarted = "restarted";

    /// <summary>
    /// The device could not apply a version of its configuration; the message is the version and the device's error.
    /// </summary>
    public const string ConfigurationFailed = "configuration.failed";

    /// <summary>The device was offered a release of its software; the message is the version (spec 0131).</summary>
    public const string UpdateOffered = "update.offered";

    /// <summary>The device returned with the release it was offered; the message is the version.</summary>
    public const string UpdateSucceeded = "update.succeeded";

    /// <summary>The device did not install the release; the message is the version and what went wrong.</summary>
    public const string UpdateFailed = "update.failed";

    /// <summary>The device sent more entries than are kept; at most once an hour.</summary>
    public const string EntriesDropped = "entries.dropped";
}

/// <summary>The bounds of a device's history.</summary>
public static class DeviceHistoryLimits {
    /// <summary>
    /// How many entries the reports of one device add per hour: its own and <see cref="DeviceHistoryKinds.Restarted"/>, so
    /// that a device in a boot loop does not fill the table.
    /// </summary>
    public const int EntriesPerHour = 100;
}

/// <summary>Which entries <see cref="IDevices.ListHistoryAsync"/> answers.</summary>
public sealed record DeviceHistoryQuery {
    /// <summary>The most entries one page can have.</summary>
    public const int MaxLimit = 200;

    /// <summary>The <see cref="DeviceHistoryPage.Next"/> of the page before; null for the newest entries.</summary>
    public long? Before { get; init; }

    /// <summary>How many entries a page has, 1 to <see cref="MaxLimit"/>.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>One page of a device's history.</summary>
public sealed record DeviceHistoryPage {
    /// <summary>The entries, the newest first.</summary>
    public required IReadOnlyList<DeviceHistoryEntry> Items { get; init; }

    /// <summary>The <see cref="DeviceHistoryQuery.Before"/> of the next page; null on the last one.</summary>
    public long? Next { get; init; }
}
