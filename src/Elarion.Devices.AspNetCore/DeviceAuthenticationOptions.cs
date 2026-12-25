using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Elarion.Devices.AspNetCore;

/// <summary>The defaults of the device authentication scheme.</summary>
public static class DeviceAuthenticationDefaults {
    /// <summary>The default scheme name: <c>ElarionDevice</c>.</summary>
    public const string AuthenticationScheme = "ElarionDevice";

    /// <summary>The default display name: <c>Device</c>.</summary>
    public const string DisplayName = "Device";
}

/// <summary>The options of the device authentication scheme.</summary>
public sealed class DeviceAuthenticationOptions : AuthenticationSchemeOptions {
    /// <summary>
    /// The scheme that gets every request without a device's credential, or null (the default) to answer such a request
    /// itself. Name the scheme of people or of API tokens, and make this one the default: both then serve the same routes.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.Services.AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme)
    ///     .AddCookie()
    ///     .AddElarionDevices(o =&gt; o.ForwardWithoutCredentialTo = CookieAuthenticationDefaults.AuthenticationScheme);
    /// </code>
    /// </example>
    public string? ForwardWithoutCredentialTo { get; set; }

    /// <summary>What the application adds to the scheme.</summary>
    public new DeviceAuthenticationEvents Events {
        get => (DeviceAuthenticationEvents)base.Events!;
        set => base.Events = value;
    }

    /// <summary>Creates the options with the default events.</summary>
    public DeviceAuthenticationOptions() {
        Events = new DeviceAuthenticationEvents();
    }
}

/// <summary>
/// What an application adds to the device authentication scheme. Set the delegate where the scheme is added, or subclass
/// this type and name it in <see cref="AuthenticationSchemeOptions.EventsType"/>.
/// </summary>
public class DeviceAuthenticationEvents {
    /// <summary>
    /// Returns the principal of a device whose token was right, or null to refuse the request as a wrong token is refused.
    /// The default returns <see cref="DevicePrincipalContext.Principal"/>, which Elarion made; add claims to it or return
    /// another.
    /// </summary>
    public Func<DevicePrincipalContext, ValueTask<ClaimsPrincipal?>> OnCreatePrincipal { get; set; } =
        static context => ValueTask.FromResult<ClaimsPrincipal?>(context.Principal);

    /// <summary>Invokes <see cref="OnCreatePrincipal"/>.</summary>
    public virtual ValueTask<ClaimsPrincipal?> CreatePrincipal(DevicePrincipalContext context) {
        return OnCreatePrincipal(context);
    }
}

/// <summary>The context of <see cref="DeviceAuthenticationEvents.OnCreatePrincipal"/>.</summary>
public sealed class DevicePrincipalContext : BaseContext<DeviceAuthenticationOptions> {
    /// <summary>Creates the context.</summary>
    public DevicePrincipalContext(HttpContext context, AuthenticationScheme scheme, DeviceAuthenticationOptions options,
        DeviceIdentity device, ClaimsPrincipal principal)
        : base(context, scheme, options) {
        Device = device;
        Principal = principal;
    }

    /// <summary>The device.</summary>
    public DeviceIdentity Device { get; }

    /// <summary>The principal Elarion made of it (<see cref="DevicePrincipal.Create"/>).</summary>
    public ClaimsPrincipal Principal { get; }

    /// <summary>The request scope's services.</summary>
    public IServiceProvider Services => HttpContext.RequestServices;

    /// <summary>The request's cancellation token (<see cref="HttpContext.RequestAborted"/>).</summary>
    public CancellationToken CancellationToken => HttpContext.RequestAborted;
}
