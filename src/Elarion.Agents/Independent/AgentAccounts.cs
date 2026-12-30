using System.Security.Claims;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Stores;
using Elarion.AppPasswords;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents.Independent;

/// <summary>
/// The service accounts behind the agents: which of them can act, the principal they act as, and what the application's
/// authorization lets that principal do.
/// </summary>
/// <remarks>
/// The answer about a permission comes from the host's own <see cref="IPermissionChecker"/> in a scope signed in as the account,
/// never from the claims alone: an application can replace the checker, and an operation is decided by it (FR-012, FR-026).
/// </remarks>
internal sealed class AgentAccounts(
    IServiceAccounts accounts,
    IServiceAccountPrincipals principals,
    IServiceProvider services,
    IConfiguration? configuration = null) {
    /// <summary>The authentication type of the principal of an agent.</summary>
    public const string AuthenticationType = "Elarion.IndependentAgent";

    /// <summary>Whether the configuration lets agents run; it does unless it says otherwise (FR-011).</summary>
    public bool Enabled =>
        !bool.TryParse(configuration?[IndependentAgentsOptions.EnabledKey], out var enabled) || enabled;

    /// <summary>
    /// The principal of an account as it stands now, or <see langword="null"/> when the account cannot act as an agent: it is
    /// gone, disabled, or accepts app passwords (FR-003).
    /// </summary>
    /// <param name="serviceAccountId">The account.</param>
    /// <param name="taskId">The task the principal acts in, or <see langword="null"/> when it is only asked for its rights.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<ClaimsPrincipal?> SignInAsync(Guid serviceAccountId, Guid? taskId, CancellationToken ct) {
        var account = await accounts.FindAsync(serviceAccountId, ct).ConfigureAwait(false);
        if (account is null or { AllowsAppPasswords: true }) return null;

        var principal = await principals.CreateAsync(account, AuthenticationType, ct).ConfigureAwait(false);
        if (principal is not null && taskId is { } id)
            ((ClaimsIdentity)principal.Identity!).AddClaim(
                new Claim(AgentTaskCurrentUserExtensions.AgentTaskClaimType, id.ToString()));
        return principal;
    }

    /// <summary>
    /// The principal of an account for the question what it may do, also while it is disabled: it acts as nobody, and enabling the account
    /// gives it the same rights.
    /// </summary>
    public async ValueTask<ClaimsPrincipal> DescribeAsync(ServiceAccount account, CancellationToken ct) {
        return (await principals.CreateAsync(account with { DisabledAt = null }, AuthenticationType, ct).ConfigureAwait(false))!;
    }

    /// <summary>Runs <paramref name="ask"/> with the permission checker of a scope of this store signed in as the principal.</summary>
    public async ValueTask<T> AskAsync<T>(ClaimsPrincipal principal, Func<IPermissionChecker, T> ask) {
        await using var scope = StoreScope.In(services).ScopesOf(services).CreateAsyncScope();
        var context = new DispatchScopeContext();
        context.Set(principal);
        scope.ServiceProvider.SeedScope(context);
        return ask(scope.ServiceProvider.GetRequiredService<IPermissionChecker>());
    }

    /// <summary>
    /// The tools whose operations let the principal in, decided by the gate each operation has for every caller (FR-026).
    /// </summary>
    public async ValueTask<IReadOnlyList<AgentTool>> OfferedAsync(ClaimsPrincipal principal, IReadOnlyList<AgentTool> tools,
        CancellationToken ct) {
        await using var scope = StoreScope.In(services).ScopesOf(services).CreateAsyncScope();
        var context = new DispatchScopeContext();
        context.Set(principal);
        scope.ServiceProvider.SeedScope(context);
        var dispatcher = scope.ServiceProvider.GetRequiredService<OperationDispatcher>();
        var offered = new List<AgentTool>(tools.Count);
        foreach (var tool in tools)
            if (dispatcher.TryGetRoute(tool.Operation, OperationTransports.Agent, out var route)
                && await route.EvaluateGateAsync(scope.ServiceProvider, ct).ConfigureAwait(false) is null)
                offered.Add(tool);
        return offered;
    }
}
