using System.Security.Claims;
using Elarion.Abstractions.Hosting;

namespace Elarion.AppPasswords;

/// <summary>
/// Makes the principal of a service account (ADR-0328): the one place that says which claims an account signs in with, whether
/// a request brought one of its app passwords or code of the host acts as it.
/// </summary>
/// <remarks>
/// The claims are the account's id, name, roles and permissions, under the claim types the host's current user and its grants
/// read, the kind <see cref="AppPasswordClaimTypes.ServiceAccountKind"/>, and what each registered
/// <see cref="IServiceAccountClaims"/> adds. It needs no store: the caller brings the account.
/// </remarks>
[UsesCapability(ElarionCapability.AppPasswords)]
public interface IServiceAccountPrincipals {
    /// <summary>The principal of <paramref name="account"/>, or null when the account is disabled.</summary>
    /// <param name="account">The account as it is stored now.</param>
    /// <param name="authenticationType">
    /// How it was signed in, the <see cref="ClaimsIdentity.AuthenticationType"/>: the name of the scheme, for a request.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    ValueTask<ClaimsPrincipal?> CreateAsync(ServiceAccount account, string authenticationType,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Adds claims of the application to the principal of a service account, however the account acts. Register it with
/// <c>services.AddScoped&lt;IServiceAccountClaims, …&gt;()</c>; several add theirs in the order of their registration.
/// </summary>
/// <remarks>
/// It gets the account and no request. What depends on the request or on the app password belongs into the event
/// <c>OnCreateServiceAccountPrincipal</c> of the authentication scheme. The account's roles and permissions are in the principal
/// already.
/// </remarks>
/// <example>
/// <code>
/// public sealed class CostCenterClaims(CostCenters centers) : IServiceAccountClaims {
///     public async ValueTask&lt;IReadOnlyList&lt;Claim&gt;&gt; GetAsync(ServiceAccount account, CancellationToken ct) {
///         return [new Claim("cost_center", await centers.OfAsync(account.Id, ct))];
///     }
/// }
/// </code>
/// </example>
public interface IServiceAccountClaims {
    /// <summary>The claims to add for <paramref name="account"/>; empty for none.</summary>
    /// <param name="account">The account, which is enabled.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    ValueTask<IReadOnlyList<Claim>> GetAsync(ServiceAccount account, CancellationToken cancellationToken = default);
}
