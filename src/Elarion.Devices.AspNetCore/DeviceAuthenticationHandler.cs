using System.Globalization;
using System.Text.Encodings.Web;
using Elarion.Abstractions.Stores;
using Elarion.Identity;
using Elarion.MultiTenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Elarion.Devices.AspNetCore;

/// <summary>
/// Signs in the device of <c>Authorization: Bearer {deviceId}.{token}</c>. Hand-written over
/// <see cref="AuthenticationHandler{TOptions}"/> with no reflection, so it is NativeAOT-safe.
/// </summary>
internal sealed class DeviceAuthenticationHandler(
    IOptionsMonitor<DeviceAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDeviceCredentials credentials)
    : AuthenticationHandler<DeviceAuthenticationOptions>(options, logger, encoder) {
    /// <summary>The property of the ticket that holds the <see cref="DeviceIdentity"/>, whatever claims the host kept.</summary>
    internal const string DeviceParameter = "elarion.device";

    /// <summary>When a device is to come back whose store is not served.</summary>
    internal static readonly TimeSpan StoreRetry = TimeSpan.FromSeconds(30);

    // One text for all of them: it reaches a log, and never which device it was.
    private static readonly AuthenticateResult Refused = AuthenticateResult.Fail("The device token is not valid.");

    internal static readonly AuthenticateResult Blocked = AuthenticateResult.Fail("The device is blocked.");

    internal static readonly AuthenticateResult Closed = AuthenticateResult.Fail("The store of the device is not served now.");

    private new DeviceAuthenticationEvents Events => (DeviceAuthenticationEvents)base.Events!;

    protected override Task<object> CreateEventsAsync() {
        return Task.FromResult<object>(new DeviceAuthenticationEvents());
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync() {
        if (!DeviceBearer.TryRead(Request, out var deviceId, out var token)) return AuthenticateResult.NoResult();

        DeviceTokenMatch? match;
        try {
            match = await credentials.VerifyTokenAsync(deviceId, token, Context.RequestAborted).ConfigureAwait(false);
        }
        catch (StoreClosedException) {
            // Nobody can tell whether the token is right, so the device keeps it and comes back: the challenge answers 503.
            return Closed;
        }

        if (match is null) return Refused;
        // It proved who it is, so it may learn that it is blocked: the challenge answers 403.
        if (match.IsBlocked) return Blocked;

        var made = DevicePrincipal.Create(match.Device, null,
            Context.RequestServices.GetService<ClaimsCurrentUserOptions>(),
            Context.RequestServices.GetService<StoreClaim>());
        var principal = await Events
            .CreatePrincipal(new DevicePrincipalContext(Context, Scheme, Options, match.Device, made))
            .ConfigureAwait(false);
        if (principal is null) return Refused;
        var properties = new AuthenticationProperties();
        properties.SetParameter(DeviceParameter, match.Device);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, properties, Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties) {
        var result = await HandleAuthenticateOnceSafeAsync().ConfigureAwait(false);
        if (ReferenceEquals(result, Blocked)) {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (ReferenceEquals(result, Closed)) {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            Response.Headers.RetryAfter = StoreRetry.TotalSeconds.ToString(CultureInfo.InvariantCulture);
            return;
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.Append(HeaderNames.WWWAuthenticate,
            result.Failure is null ? "Bearer" : "Bearer error=\"invalid_token\"");
    }
}
