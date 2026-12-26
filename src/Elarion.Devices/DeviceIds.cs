using System.Buffers;

namespace Elarion.Devices;

/// <summary>The form of a device id, which is a part of the device's bearer credential.</summary>
public static class DeviceIds {
    /// <summary>The most characters an id has.</summary>
    public const int MaxLength = 128;

    private static readonly SearchValues<char> Allowed =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_:");

    /// <summary>
    /// Whether <paramref name="deviceId"/> has 1 to <see cref="MaxLength"/> ASCII letters, digits, <c>-</c>, <c>_</c> or
    /// <c>:</c>. A device from a version before spec 0111 may have another id; it signs in with its key only.
    /// </summary>
    public static bool IsWellFormed(ReadOnlySpan<char> deviceId) {
        return deviceId.Length is > 0 and <= MaxLength && !deviceId.ContainsAnyExcept(Allowed);
    }
}
