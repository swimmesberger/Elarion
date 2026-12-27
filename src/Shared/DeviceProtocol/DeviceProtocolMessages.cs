using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.DeviceProtocol;

/// <summary>
/// The names and numbers of the device protocol (spec 0121, <c>docs/reference/device-protocol.mdx</c>), compiled into the
/// server and into the client. What is here is in firmware for years: within <c>v1</c> a field is added, never removed or
/// given another meaning.
/// </summary>
internal static class DeviceProtocolNames {
    /// <summary>The WebSocket subprotocol. Its number changes only for a break.</summary>
    public const string Subprotocol = "elarion.device.v1";

    /// <summary>What a device's protocol version is noted as.</summary>
    public const string Version = "1";

    /// <summary>The largest message, unless the host says otherwise.</summary>
    public const int MaxMessageBytes = 64 * 1024;

    /// <summary>Device to server, without a credential, by <c>POST</c> only.</summary>
    public const string Pair = "devices.pair";

    /// <summary>Device to server: the first message on each link, and the one a device that sleeps sends.</summary>
    public const string Hello = "devices.hello";

    /// <summary>Device to server: what changed since.</summary>
    public const string Report = "devices.report";

    /// <summary>Device to server: a new token.</summary>
    public const string ReplaceToken = "devices.replaceToken";

    /// <summary>Server to device, a notification: <see cref="DeviceConfigurationMessage"/>.</summary>
    public const string Configure = "device.configure";

    /// <summary>Server to device, a notification: <see cref="DeviceCommandMessage"/>.</summary>
    public const string Command = "device.command";

    /// <summary>The command began and will end later.</summary>
    public const string Running = "running";

    /// <summary>The command did what it says.</summary>
    public const string Succeeded = "succeeded";

    /// <summary>The command did not.</summary>
    public const string Failed = "failed";
}

/// <summary>What <c>devices.hello</c> and <c>devices.report</c> take. Everything is optional; times are Unix milliseconds.</summary>
internal sealed record DeviceReportMessage {
    public string? SoftwareVersion { get; init; }

    public string? HardwareModel { get; init; }

    public long? UptimeSeconds { get; init; }

    public string? RestartReason { get; init; }

    public JsonElement? Status { get; init; }

    public IReadOnlyList<DeviceEntryMessage>? Entries { get; init; }

    /// <summary>The version applied; in a hello, left out by a device that has none.</summary>
    public DeviceAppliedMessage? Configuration { get; init; }

    public DeviceOutcomeMessage? Command { get; init; }

    /// <summary>Why it could not install a release it was offered.</summary>
    public DeviceUpdateFailureMessage? Update { get; init; }
}

/// <summary>One history entry.</summary>
internal sealed record DeviceEntryMessage {
    public required string Kind { get; init; }

    public string? Message { get; init; }

    public JsonElement? Data { get; init; }

    public long? At { get; init; }

    public string? Key { get; init; }
}

/// <summary>A configuration version the device applied, or could not apply when it has an error.</summary>
internal sealed record DeviceAppliedMessage {
    public required long Version { get; init; }

    public string? Error { get; init; }
}

/// <summary>What became of a command.</summary>
internal sealed record DeviceOutcomeMessage {
    public required string Id { get; init; }

    public required string State { get; init; }

    public JsonElement? Result { get; init; }

    public string? Error { get; init; }
}

/// <summary>The answer of <c>devices.hello</c>.</summary>
internal sealed record DeviceHelloAnswer {
    public required long Time { get; init; }

    public required int ReportSeconds { get; init; }

    public required int ReconnectSeconds { get; init; }

    public required int MaxMessageBytes { get; init; }

    /// <summary>Over HTTP only: the configuration, if it is newer than the one the device has.</summary>
    public DeviceConfigurationMessage? Configuration { get; init; }

    /// <summary>Over HTTP only: the command that is next.</summary>
    public DeviceCommandMessage? Command { get; init; }

    /// <summary>The release the device is to install, on a link too.</summary>
    public DeviceUpdateMessage? Update { get; init; }
}

/// <summary>The answer of <c>devices.report</c>.</summary>
internal sealed record DeviceReportAnswer {
    public required long Time { get; init; }

    public int DroppedEntries { get; init; }

    public DeviceConfigurationMessage? Configuration { get; init; }

    public DeviceCommandMessage? Command { get; init; }

    /// <summary>The release the device is to install, on a link too.</summary>
    public DeviceUpdateMessage? Update { get; init; }
}

/// <summary>A configuration on its way to the device.</summary>
internal sealed record DeviceConfigurationMessage {
    public required long Version { get; init; }

    public required JsonElement Content { get; init; }
}

/// <summary>A command on its way to the device.</summary>
internal sealed record DeviceCommandMessage {
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required JsonElement Arguments { get; init; }

    /// <summary>The device must not begin it later than this many seconds from now.</summary>
    public required int ExpiresInSeconds { get; init; }

    /// <summary>How long it may take once the device said it is running.</summary>
    public required int RunsForSeconds { get; init; }
}

/// <summary>A release; its image is at <c>updates/{id}</c> under the address of the protocol.</summary>
internal sealed record DeviceUpdateMessage {
    public required string Id { get; init; }

    /// <summary>The text that was signed.</summary>
    public required string Manifest { get; init; }

    /// <summary>The signature in DER, as base64.</summary>
    public required string Signature { get; init; }
}

internal sealed record DeviceUpdateFailureMessage {
    public required string Id { get; init; }

    public required string Error { get; init; }
}

/// <summary>What <c>devices.pair</c> takes.</summary>
internal sealed record DevicePairMessage {
    public required string Code { get; init; }

    public string? Token { get; init; }

    public string? HardwareId { get; init; }
}

/// <summary>The answer of <c>devices.pair</c> and <c>devices.replaceToken</c>.</summary>
internal sealed record DeviceCredentialAnswer {
    public required string DeviceId { get; init; }

    /// <summary>The token the server made; left out when the device sent its own.</summary>
    public string? Token { get; init; }
}

/// <summary>What <c>devices.replaceToken</c> takes.</summary>
internal sealed record DeviceReplaceTokenMessage {
    public string? Token { get; init; }
}

/// <summary>A notification: a request without an <c>id</c>, which nobody answers.</summary>
internal sealed record DeviceNotification<TParams> {
    [JsonPropertyOrder(-1)]
    public string Jsonrpc { get; init; } = "2.0";

    public required string Method { get; init; }

    public required TParams Params { get; init; }
}

/// <summary>
/// The JSON of the protocol, apart from the options of an application: they may rename members, and what firmware reads never
/// changes its names.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(DeviceReportMessage))]
[JsonSerializable(typeof(DeviceHelloAnswer))]
[JsonSerializable(typeof(DeviceReportAnswer))]
[JsonSerializable(typeof(DevicePairMessage))]
[JsonSerializable(typeof(DeviceCredentialAnswer))]
[JsonSerializable(typeof(DeviceReplaceTokenMessage))]
[JsonSerializable(typeof(DeviceNotification<DeviceConfigurationMessage>), TypeInfoPropertyName = "ConfigurationNotification")]
[JsonSerializable(typeof(DeviceNotification<DeviceCommandMessage>), TypeInfoPropertyName = "CommandNotification")]
internal sealed partial class DeviceProtocolJsonContext : JsonSerializerContext;
