using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace EdgeTelemetry.Api;

/// <summary>
/// The edge node's authentication: a device presents the shared device key in the <c>X-Device-Key</c> header and is
/// signed in with the <c>device</c> role, which the host grants every permission (ADR-0141). Every handler requires
/// a signed-in caller holding the permission named like its operation unless it is <c>[AllowAnonymous]</c>, so a
/// request without the key is refused with 401. A host without a configured key signs nobody in. A real fleet issues
/// a key or a certificate per device; one shared key keeps the sample short.
/// </summary>
public sealed class DeviceKeyAuthenticationHandler(
    IOptionsMonitor<DeviceKeyAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<DeviceKeyAuthenticationOptions>(options, logger, encoder) {
    /// <summary>The authentication scheme's name.</summary>
    public const string SchemeName = "DeviceKey";

    /// <summary>The request header that carries the key.</summary>
    public const string HeaderName = "X-Device-Key";

    /// <summary>The role a device is signed in with.</summary>
    public const string DeviceRole = "device";

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
        if (!Request.Headers.TryGetValue(HeaderName, out var presented) || presented.Count != 1)
            return Task.FromResult(AuthenticateResult.NoResult());

        if (string.IsNullOrEmpty(Options.Key) ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(presented[0] ?? string.Empty), Encoding.UTF8.GetBytes(Options.Key)))
            return Task.FromResult(AuthenticateResult.Fail("The device key is not valid."));

        var identity = new ClaimsIdentity(
            [new Claim("sub", "device"), new Claim(ClaimTypes.Role, DeviceRole)], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

/// <summary>Options of <see cref="DeviceKeyAuthenticationHandler"/>.</summary>
public sealed class DeviceKeyAuthenticationOptions : AuthenticationSchemeOptions {
    /// <summary>The shared device key, from the <c>Telemetry:DeviceKey</c> setting.</summary>
    public string? Key { get; set; }
}
