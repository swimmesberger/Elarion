using System.Text.Json.Serialization;

namespace Elarion.Devices;

/// <summary>A device to create (<see cref="IDevices.CreateAsync"/>).</summary>
public sealed record DeviceCreateOptions {
    /// <summary>The kind: 1 to 64 lowercase letters, digits, <c>-</c> and <c>.</c>, starting with a letter.</summary>
    public required string Kind { get; init; }

    /// <summary>The name: 1 to 200 characters.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The id, for an application with ids of its own: 1 to 128 ASCII letters, digits, <c>-</c>, <c>_</c> or <c>:</c>.
    /// Elarion makes one when it is null.
    /// </summary>
    public string? Id { get; init; }
}

/// <summary>Which devices <see cref="IDevices.ListAsync"/> answers.</summary>
public sealed record DeviceQuery {
    /// <summary>The most devices one page can have.</summary>
    public const int MaxLimit = 500;

    /// <summary>Only devices of this kind.</summary>
    public string? Kind { get; init; }

    /// <summary>Only devices in this state.</summary>
    public DeviceState? State { get; init; }

    /// <summary>Only devices with this presence.</summary>
    public DevicePresence? Presence { get; init; }

    /// <summary>Only devices that run this software version.</summary>
    public string? SoftwareVersion { get; init; }

    /// <summary>Only devices whose name, id or hardware id contains this text, whatever its case.</summary>
    public string? Search { get; init; }

    /// <summary>The <see cref="DevicePage.Next"/> of the page before; null for the first one.</summary>
    public string? After { get; init; }

    /// <summary>How many devices a page has, 1 to <see cref="MaxLimit"/>.</summary>
    public int Limit { get; init; } = 100;
}

/// <summary>How a pairing code is issued (<see cref="IDevices.IssueCodeAsync"/>).</summary>
public sealed record DeviceCodeOptions {
    /// <summary>How long the code works; <see cref="DeviceOptions.CodeTimeToLive"/> when null.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>
    /// Lets a chip that is already a device of the same kind use this code to be that device again: the device the code was
    /// issued for is removed if it was never paired. Without it such a chip is refused.
    /// </summary>
    public bool AdoptKnownHardware { get; init; }
}

/// <summary>What a device sends to be paired (<see cref="IDevices.PairAsync"/>).</summary>
public sealed record DevicePairingRequest {
    /// <summary>The code, as a person typed it: case, spaces, dashes and dots do not matter.</summary>
    public required string Code { get; init; }

    /// <summary>
    /// The token the device made from its random generator, 43 to 128 characters of base64url. With it the device may repeat
    /// the request when the answer was lost. Elarion makes one when it is null.
    /// </summary>
    public string? Token { get; init; }

    /// <summary>What the chip says it is: 1 to 128 printable ASCII characters. Null keeps the id the device has.</summary>
    public string? HardwareId { get; init; }

    /// <summary>
    /// Which credential the device gets. The application decides; do not take it from the device's request unchecked.
    /// </summary>
    public DeviceCredentialKind Credential { get; init; }

    /// <summary>Names the request without its secrets.</summary>
    public override string ToString() {
        return $"{nameof(DevicePairingRequest)} {{ HardwareId = {HardwareId}, Credential = {Credential} }}";
    }
}

/// <summary>What a device signs in with. A device has one credential.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceCredentialKind>))]
public enum DeviceCredentialKind {
    /// <summary>A device token, sent over TLS and stored as its SHA-256.</summary>
    Token,

    /// <summary>
    /// A symmetric key for <see cref="HmacChallengeVerifier"/>, for connections without TLS. The host allows it with
    /// <see cref="DeviceOptions.AllowDeviceKeys"/>.
    /// </summary>
    Key
}

/// <summary>A device to import (<see cref="IDevices.ImportAsync"/>).</summary>
public sealed record DeviceImport {
    /// <summary>The device's id, of the form of <see cref="DeviceCreateOptions.Id"/>.</summary>
    public required string Id { get; init; }

    /// <summary>The kind, of the form of <see cref="DeviceCreateOptions.Kind"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The name: 1 to 200 characters.</summary>
    public required string Name { get; init; }

    /// <summary>The SHA-256 of the text of the token the device has, as 64 lowercase hexadecimal digits.</summary>
    public required string TokenHash { get; init; }

    /// <summary>What the chip says it is, when it is known.</summary>
    public string? HardwareId { get; init; }
}
