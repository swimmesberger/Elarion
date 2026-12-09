using Elarion.Abstractions.Authorization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Authorization;

/// <summary>
/// Logs a warning at start when the application has a permission to grant and the host grants none: no role grant, no
/// grant to every authenticated caller, no statement that the identity provider issues permission claims, and no
/// permission checker of its own. Every operation requires its permission unless it declares otherwise (ADR-0141), so
/// such a host refuses every call that needs one, and the warning names the one line that changes it. It warns instead
/// of refusing to start, because a host whose callers carry permission claims works without any grant.
/// </summary>
/// <remarks>
/// The permission catalog decides whether there is anything to grant. It holds the implicit permission of every
/// operation that takes one, every <c>[RequirePermission]</c> and every <c>[DeclarePermission]</c>; an application
/// whose operations are all <c>[AllowAnonymous]</c>, or guarded only by <c>[RequireAuthenticated]</c>,
/// <c>[RequireRole]</c>, <c>[RequireClaim]</c> or <c>[RequirePolicy]</c>, has an empty catalog and nothing a grant
/// would change, so it gets no warning. A <c>[RequirePermissionFor]</c> permission joins the catalog only when it is
/// declared, as that attribute documents.
/// </remarks>
internal sealed class PermissionGrantStartupCheck(
    AuthorizationOptions options,
    bool hasCustomPermissionChecker,
    IPermissionCatalog catalog,
    ILogger<PermissionGrantStartupCheck> logger) : IHostedService {
    public Task StartAsync(CancellationToken cancellationToken) {
        if (!options.HasGrants && !hasCustomPermissionChecker && catalog.Permissions.Count > 0)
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
