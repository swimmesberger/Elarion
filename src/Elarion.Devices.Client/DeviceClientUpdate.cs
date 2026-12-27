namespace Elarion.Devices.Client;

/// <summary>What a device runs, by which it judges a release it is offered (spec 0131). It is built into its software.</summary>
public sealed record DeviceClientSoftware {
    /// <summary>The kind of device it is, as the application declares it.</summary>
    public required string Kind { get; init; }

    /// <summary>The number of the release it runs. It installs a higher one and never a lower one.</summary>
    public required long Number { get; init; }

    /// <summary>
    /// The public keys of the build, in PEM. A release is installed when one of them fits its signature, whatever the server says.
    /// </summary>
    public required IReadOnlyList<string> PublicKeys { get; init; }
}

/// <summary>A release that was downloaded and checked: signature, kind, hardware model, number, size and digest.</summary>
public sealed record DeviceClientUpdate {
    /// <summary>Its version. The device reports it as its <see cref="DeviceClientOptions.SoftwareVersion"/> after the restart.</summary>
    public required string Version { get; init; }

    /// <summary>Its number.</summary>
    public required long Number { get; init; }

    /// <summary>The image.</summary>
    public required ReadOnlyMemory<byte> Image { get; init; }
}
