using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace EdgeTelemetry.Api;

/// <summary>
/// How the person who runs the edge node signs in: with one key in the <c>X-Operator-Key</c> header, for the <c>operator</c>
/// role, which the host grants its permissions (ADR-0141). A host without a configured key signs no operator in. An
/// application with several operators has accounts instead; one key keeps the sample short. Devices do not come here: each has
/// a credential of its own.
/// </summary>
public sealed class OperatorKeyAuthenticationHandler(
    IOptionsMonitor<OperatorKeyAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<OperatorKeyAuthenticationOptions>(options, logger, encoder) {
    /// <summary>The authentication scheme's name.</summary>
    public const string SchemeName = "OperatorKey";

    /// <summary>The request header that carries the key.</summary>
    public const string HeaderName = "X-Operator-Key";

    /// <summary>The role an operator is signed in with.</summary>
    public const string OperatorRole = "operator";

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
        if (!Request.Headers.TryGetValue(HeaderName, out var presented) || presented.Count != 1)
            return Task.FromResult(AuthenticateResult.NoResult());

        if (string.IsNullOrEmpty(Options.Key) ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(presented[0] ?? string.Empty), Encoding.UTF8.GetBytes(Options.Key)))
            return Task.FromResult(AuthenticateResult.Fail("The operator key is not valid."));

        var identity = new ClaimsIdentity(
            [new Claim("sub", "operator"), new Claim(ClaimTypes.Role, OperatorRole)], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

/// <summary>Options of <see cref="OperatorKeyAuthenticationHandler"/>.</summary>
public sealed class OperatorKeyAuthenticationOptions : AuthenticationSchemeOptions {
    /// <summary>The operator key, from the <c>Telemetry:OperatorKey</c> setting.</summary>
    public string? Key { get; set; }
}
