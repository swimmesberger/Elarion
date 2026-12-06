using Elarion.Abstractions.Authorization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Authorization;

/// <summary>
/// Logs a warning at start when the host grants no permission: no role grant, no grant to every authenticated caller,
/// no statement that the identity provider issues permission claims, and no permission checker of its own. Every
/// operation requires its permission unless it declares otherwise (ADR-0141), so such a host refuses every call it
/// does not serve anonymously, and the warning names the one line that changes it. It warns instead of refusing to
/// start, because a host whose callers carry permission claims works without any grant.
/// </summary>
internal sealed class PermissionGrantStartupCheck(
    AuthorizationOptions options,
    bool hasCustomPermissionChecker,
    ILogger<PermissionGrantStartupCheck> logger) : IHostedService {
    public Task StartAsync(CancellationToken cancellationToken) {
        if (!options.HasGrants && !hasCustomPermissionChecker)
            logger.LogWarning(
                "No permission is granted: every operation that requires its permission refuses callers without a "
                + "'{ClaimType}' claim naming it. Grant permissions in AddElarionAuthorization, for example "
                + "AddElarionAuthorization(grants => grants.GrantAll(\"admin\")), or call GrantFromClaims() when the "
                + "identity provider issues them.",
                options.PermissionClaimType);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
