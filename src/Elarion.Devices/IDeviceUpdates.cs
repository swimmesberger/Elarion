using Elarion.Abstractions.Hosting;

namespace Elarion.Devices;

/// <summary>
/// Which software a device is to run next (spec 0131, ADR-0281). <c>Elarion.Devices.Updates</c> implements it, and
/// <c>MapElarionDeviceProtocol</c> asks it after each hello and report. An application with a protocol of its own asks it
/// itself, after <see cref="IDevices.ReportAsync"/>.
/// </summary>
[UsesCapability(ElarionCapability.DeviceUpdates)]
public interface IDeviceUpdates {
    /// <summary>
    /// Notes what became of the device's last update, by the version it reported, and answers the release it is offered now. The
    /// same release is answered until the device reports its version, or the update failed.
    /// </summary>
    /// <param name="deviceId">The device, which has reported its software version.</param>
    /// <param name="failure">What the device says went wrong with a release it was offered.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The offer, or null: the device is up to date, or it is not its turn.</returns>
    ValueTask<DeviceUpdateOffer?> NextAsync(string deviceId, DeviceUpdateFailure? failure = null,
        CancellationToken cancellationToken = default);

    /// <summary>Opens the image of a release for a device that it is offered to now.</summary>
    /// <param name="deviceId">The device.</param>
    /// <param name="releaseId">The <see cref="DeviceUpdateOffer.Id"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The image, which the caller disposes, or null when the device is not offered this release.</returns>
    ValueTask<DeviceUpdateImage?> OpenImageAsync(string deviceId, Guid releaseId, CancellationToken cancellationToken = default);
}

/// <summary>A release a device is offered. The device checks the signature and what the manifest says before it installs it.</summary>
public sealed record DeviceUpdateOffer {
    /// <summary>The release's id, under which its image is downloaded.</summary>
    public required Guid Id { get; init; }

    /// <summary>The manifest, the text that was signed. Hand it on unchanged: the signature is of its bytes in UTF-8.</summary>
    public required string Manifest { get; init; }

    /// <summary>The signature, ECDSA over P-256 with SHA-256, in DER.</summary>
    public required ReadOnlyMemory<byte> Signature { get; init; }
}

/// <summary>Why a device could not install a release.</summary>
public sealed record DeviceUpdateFailure {
    /// <summary>The most characters of an error.</summary>
    public const int MaxErrorLength = 500;

    /// <summary>The release's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>What went wrong; what is longer than <see cref="MaxErrorLength"/> is cut.</summary>
    public required string Error { get; init; }
}

/// <summary>The image of a release.</summary>
public sealed record DeviceUpdateImage : IDisposable {
    /// <summary>The image. It can seek, so a device can go on with a download that was interrupted.</summary>
    public required Stream Content { get; init; }

    /// <summary>Its SHA-256, lower-case hexadecimal.</summary>
    public required string Sha256 { get; init; }

    /// <inheritdoc />
    public void Dispose() {
        Content.Dispose();
    }
}
