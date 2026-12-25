using Elarion.Abstractions.Identity;

namespace Elarion.Devices;

/// <summary>Which device calls, for a handler that serves devices and people.</summary>
public static class DeviceCurrentUserExtensions {
    /// <summary>The id of the device that calls, or null for any other caller.</summary>
    public static string? GetDeviceId(this ICurrentUser user) {
        ArgumentNullException.ThrowIfNull(user);
        return user.GetClaimValues(DevicePrincipal.DeviceIdClaimType).FirstOrDefault();
    }

    /// <summary>The kind of the device that calls, or null for any other caller.</summary>
    public static string? GetDeviceKind(this ICurrentUser user) {
        ArgumentNullException.ThrowIfNull(user);
        return user.GetClaimValues(DevicePrincipal.DeviceKindClaimType).FirstOrDefault();
    }
}
