using Elarion.Abstractions.Authorization;
using Elarion.Modules;
using Microsoft.Extensions.Configuration;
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
/// <para>
/// It also refuses to start when a grant names a permission set no composed module declares (ADR-0217), listing the
/// declared sets: a stale or misspelt set id would grant nothing. A set whose module configuration switches off
/// (<c>Modules:{module}:Enabled</c>) is not an error, so switching a module off does not break the grants.
/// </para>
internal sealed class PermissionGrantStartupCheck(
    AuthorizationOptions options,
    bool hasCustomPermissionChecker,
    IPermissionCatalog catalog,
    IPermissionGrants grants,
    IConfiguration? configuration,
    ILogger<PermissionGrantStartupCheck> logger) : IHostedService {
    public Task StartAsync(CancellationToken cancellationToken) {
        if (grants is HostPermissionGrants host) EnsureSetsDeclared(host);

        if (!options.HasGrants && !hasCustomPermissionChecker && catalog.Permissions.Count > 0)
            logger.LogWarning(
                "No permission is granted: every operation that requires its permission refuses callers without a "
                + "'{ClaimType}' claim naming it. Grant permissions in AddElarionAuthorization, for example "
                + "AddElarionAuthorization(grants => grants.GrantAll(\"admin\")), or call GrantFromClaims() when the "
                + "identity provider issues them.",
                options.PermissionClaimType);

        return Task.CompletedTask;
    }

    private void EnsureSetsDeclared(HostPermissionGrants host) {
        var missing = host.UnknownSets
            .Where(id => configuration is null || ModuleSwitches.IsEnabled(configuration, ModuleOf(id)))
            .ToArray();
        if (missing.Length == 0) return;

        var declared = host.DeclaredSets.Count == 0
            ? "no module declares a permission set"
            : "the declared sets are " + string.Join(", ", host.DeclaredSets.Select(static id => $"\"{id}\""));
        throw new InvalidOperationException(
            $"The permission grants name {string.Join(", ", missing.Select(static id => $"\"{id}\""))}, which no "
            + $"composed module declares; {declared}. Grant a set through ElarionPermissionSets, or remove the grant.");
    }

    // timeTracking:bookTime → TimeTracking, the module name Modules:{module}:Enabled is keyed by.
    private static string ModuleOf(string setId) {
        var module = setId[..setId.IndexOf(PermissionSetAttribute.Separator)];
        return module.Length == 0 ? module : char.ToUpperInvariant(module[0]) + module[1..];
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
