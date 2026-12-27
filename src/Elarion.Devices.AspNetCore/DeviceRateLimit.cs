using Elarion.Abstractions.Dispatch;
using Microsoft.AspNetCore.Http;

namespace Elarion.Devices.AspNetCore;

/// <summary>By what a host counts the requests of devices: the devices of one site often share one address.</summary>
public static class DeviceRateLimit {
    /// <summary>
    /// The key of the device that signed in, and otherwise of the address the request came from. An IPv6 address counts by
    /// its first 64 bits, because whoever has one has the whole network behind it.
    /// </summary>
    /// <remarks>
    /// Call <c>UseRateLimiter()</c> after <c>UseAuthentication()</c>, or every request counts by its address. Behind a proxy
    /// the address is the proxy's until the host uses forwarded headers.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddRateLimiter(limiter =&gt; limiter.AddPolicy("devices", context =&gt;
    ///     RateLimitPartition.GetTokenBucketLimiter(DeviceRateLimit.PartitionKey(context), _ =&gt;
    ///         new TokenBucketRateLimiterOptions {
    ///             TokenLimit = 60, TokensPerPeriod = 1, ReplenishmentPeriod = TimeSpan.FromSeconds(1)
    ///         })));
    /// </code>
    /// </example>
    public static string PartitionKey(HttpContext context) {
        ArgumentNullException.ThrowIfNull(context);
        return DevicePrincipal.GetDeviceId(context.User) is { } deviceId
            ? "device:" + deviceId
            : "address:" + CallerAddress.NetworkKey(context.Connection.RemoteIpAddress);
    }
}
