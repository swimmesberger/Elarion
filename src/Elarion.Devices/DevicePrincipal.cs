using System.Globalization;
using System.Security.Claims;
using Elarion.Identity;
using Elarion.MultiTenancy;

namespace Elarion.Devices;

/// <summary>
/// Who a device is to the application: a principal with its id as the user id, its name, its kind, the roles
/// <see cref="Role"/> and <c>device:{kind}</c>, and its tenant, whichever credential it used. A host grants permissions to
/// those roles as to any other.
/// </summary>
public static class DevicePrincipal {
    /// <summary>The <see cref="ClaimsIdentity.AuthenticationType"/> of a device's identity.</summary>
    public const string AuthenticationType = "ElarionDevice";

    /// <summary>The claim with the device's id.</summary>
    public const string DeviceIdClaimType = "elarion:device";

    /// <summary>The claim with the device's kind.</summary>
    public const string DeviceKindClaimType = "elarion:device_kind";

    /// <summary>The claim with the pairing the device signed in with (<see cref="DeviceIdentity.Generation"/>).</summary>
    public const string GenerationClaimType = "elarion:device_generation";

    /// <summary>The role every device has.</summary>
    public const string Role = "device";

    /// <summary>The role of the devices of one kind, <c>device:greenhouse.valve</c>.</summary>
    public static string RoleOf(string kind) {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        return Role + ":" + kind;
    }

    /// <summary>Creates the principal of a device that signed in.</summary>
    /// <param name="device">The device.</param>
    /// <param name="additionalClaims">Claims of the application.</param>
    /// <param name="user">The claim types the host's current user reads; its defaults when null.</param>
    /// <param name="tenancy">The claim type the host reads the tenant from; its default when null.</param>
    public static ClaimsPrincipal Create(DeviceIdentity device, IEnumerable<Claim>? additionalClaims = null,
        ClaimsCurrentUserOptions? user = null, TenantScopingOptions? tenancy = null) {
        ArgumentNullException.ThrowIfNull(device);
        user ??= new ClaimsCurrentUserOptions();
        var identity = new ClaimsIdentity(AuthenticationType, ClaimTypes.Name, user.RoleClaimType);
        identity.AddClaim(new Claim(DeviceIdClaimType, device.Id));
        identity.AddClaim(new Claim(DeviceKindClaimType, device.Kind));
        identity.AddClaim(new Claim(GenerationClaimType, device.Generation.ToString(CultureInfo.InvariantCulture)));
        identity.AddClaim(new Claim(user.UserIdClaimType, device.Id));
        // The claim type ASP.NET Core and libraries read a user id from, whatever the host's current user reads.
        if (user.UserIdClaimType != ClaimTypes.NameIdentifier)
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, device.Id));
        identity.AddClaim(new Claim(ClaimTypes.Name, device.Name));
        identity.AddClaim(new Claim(user.RoleClaimType, Role));
        identity.AddClaim(new Claim(user.RoleClaimType, RoleOf(device.Kind)));
        if (device.TenantId is { } tenant)
            identity.AddClaim(new Claim((tenancy ?? new TenantScopingOptions()).ClaimType, tenant));
        if (additionalClaims is not null) identity.AddClaims(additionalClaims);

        return new ClaimsPrincipal(identity);
    }

    /// <summary>Whether the principal signed in as a device.</summary>
    public static bool IsDevice(ClaimsPrincipal principal) {
        return IdentityOf(principal) is not null;
    }

    /// <summary>The device's id, or null for a principal that is no device.</summary>
    public static string? GetDeviceId(ClaimsPrincipal principal) {
        return IdentityOf(principal)?.FindFirst(DeviceIdClaimType)?.Value;
    }

    /// <summary>
    /// The pairing the device signed in with; null for a principal that is no device, or one without the claim.
    /// </summary>
    internal static int? GetGeneration(ClaimsPrincipal principal) {
        return int.TryParse(IdentityOf(principal)?.FindFirst(GenerationClaimType)?.Value, NumberStyles.None,
            CultureInfo.InvariantCulture, out var generation)
            ? generation
            : null;
    }

    private static ClaimsIdentity? IdentityOf(ClaimsPrincipal principal) {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.Identities.FirstOrDefault(static identity =>
            identity.AuthenticationType == AuthenticationType &&
            identity.HasClaim(static claim => claim.Type == DeviceIdClaimType));
    }
}
