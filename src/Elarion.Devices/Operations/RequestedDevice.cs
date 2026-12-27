namespace Elarion.Devices.Operations;

/// <summary>The device a request names. A text that can be no id names none, where <see cref="IDevices"/> would throw.</summary>
internal static class RequestedDevice {
    public static bool IsMissing(string? deviceId) {
        return string.IsNullOrEmpty(deviceId) || deviceId.Contains('\0');
    }

    public static async ValueTask<Device?> FindAsync(IDevices devices, string? deviceId, CancellationToken ct) {
        return IsMissing(deviceId) ? null : await devices.FindAsync(deviceId!, ct).ConfigureAwait(false);
    }
}
