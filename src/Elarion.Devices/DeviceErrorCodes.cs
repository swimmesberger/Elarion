using Elarion.Abstractions;

namespace Elarion.Devices;

/// <summary>The stable codes of the errors <see cref="IDevices"/> returns.</summary>
public static class DeviceErrorCodes {
    /// <summary>No such device, or it is another tenant's; a not-found.</summary>
    public const string NotFound = "device.not_found";

    /// <summary>The id is not of the form ids have; a validation error.</summary>
    public const string IdInvalid = "device.id_invalid";

    /// <summary>Another device has the id; a conflict.</summary>
    public const string IdTaken = "device.id_taken";

    /// <summary>
    /// The device has an id from an earlier version that a token cannot carry; a conflict. It keeps signing in with its key.
    /// </summary>
    public const string IdUnsupported = "device.id_unsupported";

    /// <summary>The kind is not of the form kinds have; a validation error.</summary>
    public const string KindInvalid = "device.kind_invalid";

    /// <summary>The device's kind is set already; a conflict.</summary>
    public const string KindAssigned = "device.kind_assigned";

    /// <summary>The name is empty or too long; a validation error.</summary>
    public const string NameInvalid = "device.name_invalid";

    /// <summary>The device's state does not allow this; a conflict.</summary>
    public const string State = "device.state";

    /// <summary>The code is unknown, expired, replaced or used; a not-found. Which of them it is, nobody is told.</summary>
    public const string CodeInvalid = "device.code_invalid";

    /// <summary>The token is not of the form tokens have; a validation error. The code still works.</summary>
    public const string TokenInvalid = "device.token_invalid";

    /// <summary>The device signs in with a device key and has no token to replace; a conflict.</summary>
    public const string NoToken = "device.no_token";

    /// <summary>The hash is not a SHA-256 as 64 lowercase hexadecimal digits; a validation error.</summary>
    public const string TokenHashInvalid = "device.token_hash_invalid";

    /// <summary>The hardware id is empty, too long or not printable ASCII; a validation error.</summary>
    public const string HardwareInvalid = "device.hardware_invalid";

    /// <summary>
    /// The chip is another device already; a conflict. The code still works. <see cref="Device.Refusal"/> of the device the
    /// code was issued for says which one; the error does not.
    /// </summary>
    public const string HardwareKnown = "device.hardware_known";

    /// <summary>The reported status is no JSON object or larger than 16 KB; a validation error.</summary>
    public const string StatusInvalid = "device.status_invalid";

    /// <summary>A text of a report is too long, or an entry is not of the form entries have; a validation error.</summary>
    public const string ReportInvalid = "device.report_invalid";
}

/// <summary>The errors behind <see cref="DeviceErrorCodes"/>, worded once.</summary>
internal static class DeviceErrors {
    public static AppError NotFound => AppError.NotFound("The device does not exist.", DeviceErrorCodes.NotFound);

    public static AppError IdInvalid => AppError.Validation(
        "A device id has 1 to 128 ASCII letters, digits, '-', '_' or ':'.", DeviceErrorCodes.IdInvalid);

    public static AppError IdTaken => AppError.Conflict("Another device has this id.", DeviceErrorCodes.IdTaken);

    public static AppError IdUnsupported => AppError.Conflict(
        "The device's id cannot be part of a device token. It can be paired with a device key only.",
        DeviceErrorCodes.IdUnsupported);

    public static AppError KindInvalid => AppError.Validation(
        "A device kind has 1 to 64 lowercase letters, digits, '-' and '.', and starts with a letter.",
        DeviceErrorCodes.KindInvalid);

    public static AppError KindAssigned => AppError.Conflict(
        "The device's kind is set and does not change.", DeviceErrorCodes.KindAssigned);

    public static AppError NameInvalid => AppError.Validation(
        "A device name has 1 to 200 characters.", DeviceErrorCodes.NameInvalid);

    public static AppError CodeInvalid => AppError.NotFound(
        "The pairing code is not valid.", DeviceErrorCodes.CodeInvalid);

    public static AppError TokenInvalid => AppError.Validation(
        "A device token has 43 to 128 characters of base64url.", DeviceErrorCodes.TokenInvalid);

    public static AppError NoToken => AppError.Conflict(
        "The device signs in with a device key and has no token to replace.", DeviceErrorCodes.NoToken);

    public static AppError TokenHashInvalid => AppError.Validation(
        "The hash of a device token is its SHA-256 as 64 lowercase hexadecimal digits.",
        DeviceErrorCodes.TokenHashInvalid);

    public static AppError HardwareInvalid => AppError.Validation(
        "A hardware id has 1 to 128 printable ASCII characters.", DeviceErrorCodes.HardwareInvalid);

    public static AppError HardwareKnown => AppError.Conflict(
        "This hardware is known already.", DeviceErrorCodes.HardwareKnown);

    public static AppError StatusInvalid => AppError.Validation(
        "A device status is a JSON object of at most 16 KB.", DeviceErrorCodes.StatusInvalid);

    public static AppError ReportInvalid(string what) {
        return AppError.Validation(what, DeviceErrorCodes.ReportInvalid);
    }

    public static AppError State(DeviceState state) {
        return AppError.Conflict($"The device's state does not allow this: it is {state}.", DeviceErrorCodes.State);
    }
}
