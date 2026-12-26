using Elarion.Abstractions.Authorization;
using Elarion.Devices.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds the device authentication scheme (ADR-0269).</summary>
public static class DeviceAuthenticationExtensions {
    /// <summary>
    /// Adds the device scheme under <see cref="DeviceAuthenticationDefaults.AuthenticationScheme"/>. The devices come from
    /// the store the host registered, such as <c>AddElarionPostgreSqlDevices()</c>.
    /// </summary>
    /// <remarks>
    /// A refused credential is answered <c>401</c> with <c>WWW-Authenticate: Bearer error="invalid_token"</c>, whatever is
    /// wrong with it, and the right token of a blocked device <c>403</c>, on every route that requires authorization.
    /// </remarks>
    /// <param name="builder">The authentication builder.</param>
    /// <param name="configure">Configures the options and the events.</param>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionPostgreSqlDevices();
    /// builder.Services.AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme)
    ///     .AddCookie()
    ///     .AddElarionDevices(o =&gt; o.ForwardWithoutCredentialTo = CookieAuthenticationDefaults.AuthenticationScheme);
    /// </code>
    /// </example>
    public static AuthenticationBuilder AddElarionDevices(this AuthenticationBuilder builder,
        Action<DeviceAuthenticationOptions>? configure = null) {
        return builder.AddElarionDevices(DeviceAuthenticationDefaults.AuthenticationScheme, configure);
    }

    /// <summary>Adds the device scheme under <paramref name="authenticationScheme"/>.</summary>
    /// <param name="builder">The authentication builder.</param>
    /// <param name="authenticationScheme">The scheme name.</param>
    /// <param name="configure">Configures the options and the events.</param>
    public static AuthenticationBuilder AddElarionDevices(this AuthenticationBuilder builder, string authenticationScheme,
        Action<DeviceAuthenticationOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(authenticationScheme);
        builder.Services.AddOptions<DeviceAuthenticationOptions>(authenticationScheme)
            .PostConfigure(ForwardWithoutCredential);
        // What MapElarionDeviceProtocol needs; without it nothing of this is ever created.
        builder.Services.AddElarionConnections();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<DeviceProtocolAuthentication>();
        builder.Services.TryAddSingleton<DeviceProtocolDispatcher>();
        builder.Services.TryAddSingleton<DeviceLinkHandler>();
        builder.Services.TryAddScoped<DeviceProtocolCallSlot>();
        // How a client sends it, for the OpenAPI document (ADR-0238).
        builder.Services.AddSingleton(AuthenticationSchemeDescription.Bearer(authenticationScheme) with {
            Description = "A device token: {deviceId}.{token}, sent as a bearer token."
        });
        return builder.AddScheme<DeviceAuthenticationOptions, DeviceAuthenticationHandler>(
            authenticationScheme, DeviceAuthenticationDefaults.DisplayName, configure);
    }

    // Through ASP.NET's own forwarding, so authenticate, challenge and forbid all go to the named scheme. A selector the
    // host set itself is kept.
    private static void ForwardWithoutCredential(DeviceAuthenticationOptions options) {
        if (options.ForwardWithoutCredentialTo is not { } target || options.ForwardDefaultSelector is not null) return;
        options.ForwardDefaultSelector = context =>
            DeviceBearer.TryRead(context.Request, out _, out _) ? null : target;
    }
}
