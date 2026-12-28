using System.Text.Json;
using Elarion.Abstractions.Connections;

namespace Elarion.Devices;

/// <summary>
/// What is open for a device now: a newer configuration, a command, both or neither (<see cref="IDevices.TakeOpenWorkAsync"/>,
/// <see cref="IDeviceLinks"/>).
/// </summary>
public sealed record DeviceOpenWork {
    /// <summary>Its configuration, when the device has an older one or none.</summary>
    public DeviceConfigurationContent? Configuration { get; init; }

    /// <summary>
    /// The command that is next. It is marked as sent, and is answered again, under the same id, until the device reports its
    /// outcome or it expires.
    /// </summary>
    public ClientCommandToRun? Command { get; init; }

    /// <summary>Whether nothing is open.</summary>
    public bool IsEmpty => Configuration is null && Command is null;
}

/// <summary>A version of a configuration with its content.</summary>
public sealed record DeviceConfigurationContent {
    /// <summary>The version, which the device reports back once it applied it.</summary>
    public required long Version { get; init; }

    /// <summary>The content, a JSON object. It is never older than <see cref="Version"/>.</summary>
    public required JsonElement Content { get; init; }
}
