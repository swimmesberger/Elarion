using Elarion.Abstractions;

namespace Elarion.Devices.Updates;

/// <summary>The error codes of <see cref="IDeviceReleases"/>.</summary>
public static class DeviceUpdateErrorCodes {
    /// <summary>The manifest cannot be read, or the image is not the one it names; a validation error.</summary>
    public const string ReleaseInvalid = "device_update.release_invalid";

    /// <summary>None of the host's public keys fits the signature; a validation error.</summary>
    public const string SignatureInvalid = "device_update.signature_invalid";

    /// <summary>The kind has a release with this version or this number; a conflict.</summary>
    public const string ReleaseExists = "device_update.release_exists";

    /// <summary>The release does not exist.</summary>
    public const string ReleaseNotFound = "device_update.release_not_found";

    /// <summary>The rollout does not exist.</summary>
    public const string RolloutNotFound = "device_update.rollout_not_found";

    /// <summary>A rollout of the release runs; a conflict.</summary>
    public const string RolloutRunning = "device_update.rollout_running";

    /// <summary>An option of the rollout cannot be used; a validation error.</summary>
    public const string RolloutInvalid = "device_update.rollout_invalid";

    /// <summary>The caller works in one of several stores, and releases are the whole application's; forbidden.</summary>
    public const string ApplicationWide = "device_update.application_wide";
}

/// <summary>The errors behind <see cref="DeviceUpdateErrorCodes"/>, worded once.</summary>
internal static class DeviceUpdateErrors {
    public static AppError ReleaseNotFound => AppError.NotFound(
        "The release does not exist.", DeviceUpdateErrorCodes.ReleaseNotFound);

    public static AppError RolloutNotFound => AppError.NotFound(
        "The rollout does not exist.", DeviceUpdateErrorCodes.RolloutNotFound);

    public static AppError RolloutRunning => AppError.Conflict(
        "A rollout of this release is running.", DeviceUpdateErrorCodes.RolloutRunning);

    public static AppError ReleaseExists => AppError.Conflict(
        "The kind has a release with this version or this number.", DeviceUpdateErrorCodes.ReleaseExists);

    public static AppError SignatureInvalid => AppError.Validation(
        "None of the host's public keys fits the signature of the manifest.", DeviceUpdateErrorCodes.SignatureInvalid);

    public static AppError ApplicationWide => AppError.Forbidden(
        "Releases and rollouts are the whole application's. Repeat this in the application's own store.", DeviceUpdateErrorCodes.ApplicationWide);

    public static AppError ReleaseInvalid(string what) {
        return AppError.Validation(what, DeviceUpdateErrorCodes.ReleaseInvalid);
    }

    public static AppError RolloutInvalid(string what) {
        return AppError.Validation(what, DeviceUpdateErrorCodes.RolloutInvalid);
    }
}
