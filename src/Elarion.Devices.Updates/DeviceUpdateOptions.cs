using Elarion.DeviceReleases;

namespace Elarion.Devices.Updates;

/// <summary>The options of <c>AddElarionDeviceUpdates</c>.</summary>
public sealed class DeviceUpdateOptions {
    /// <summary>The largest image, 8 MB.</summary>
    public const int MaxImageBytes = 8 * 1024 * 1024;

    /// <summary>
    /// The public keys of the build, in PEM; a release is taken when one of them fits its signature. At least one is needed. Two
    /// make it possible to change the key: the devices need both as well.
    /// </summary>
    public ICollection<string> PublicKeys { get; } = [];

    /// <summary>
    /// How long a device may take to return with a release it was offered, one hour unless set. After that it counts as failed.
    /// </summary>
    public TimeSpan ReturnsWithin { get; set; } = TimeSpan.FromHours(1);

    // What a host that offers updates lacks.
    internal string? Problem() {
        return PublicKeys.Count == 0
            ? "Device updates need the public key the build's releases are checked with: "
              + "AddElarionDeviceUpdates(options => options.PublicKeys.Add(pem))."
            : Mistake();
    }

    // What is wrong whatever else the host sets.
    internal string? Mistake() {
        if (PublicKeys.Select(DeviceReleaseKeys.ProblemOf).FirstOrDefault(static problem => problem is not null) is { } problem)
            return $"A key in DeviceUpdateOptions.PublicKeys cannot be used: {problem}.";
        return ReturnsWithin >= TimeSpan.FromMinutes(1) && ReturnsWithin <= TimeSpan.FromDays(30)
            ? null
            : "DeviceUpdateOptions.ReturnsWithin is one minute to 30 days.";
    }
}
