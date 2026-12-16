using Elarion.Abstractions.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.EntityFrameworkCore.Identity;

/// <summary>
/// The <see cref="IPrincipalDirectory{TKey}"/> over the ASP.NET Core Identity tables: a principal's roles are its
/// <c>user_roles</c> (by role name), and its claims are its own <c>user_claims</c> plus the <c>role_claims</c> of every
/// role it is in. That is what Identity's default claims principal factory puts on a principal, so the directory agrees
/// with the principal a stock <c>AddElarionIdentity</c> host builds.
/// </summary>
/// <remarks>
/// <para>
/// A host that changes how the principal is built — claims added at sign-in or per request, a role granted outside
/// <c>user_roles</c>, a custom claims factory — must register its own <see cref="IPrincipalDirectory{TKey}"/> that
/// adds the same facts; derive the queries from this type's (<c>Roles.Concat(…)</c>) rather than copying them.
/// </para>
/// <para>
/// A role is listed in <see cref="Roles"/> only; it is not repeated as a claim of the role claim type. Whether an
/// account is locked out or confirmed is not part of it: who is eligible is the caller's candidate set.
/// </para>
/// </remarks>
/// <typeparam name="TDbContext">The context that maps the Identity model.</typeparam>
/// <typeparam name="TRole">The role entity.</typeparam>
/// <typeparam name="TKey">The Identity key type.</typeparam>
/// <param name="dbContext">The context that maps the Identity model.</param>
/// <param name="grants">The host's permission grants; <see cref="PermissionGrants.None"/> without authorization.</param>
public sealed class IdentityPrincipalDirectory<TDbContext, TRole, TKey>(TDbContext dbContext, IPermissionGrants? grants = null)
    : IPrincipalDirectory<TKey>
    where TDbContext : DbContext
    where TRole : IdentityRole<TKey>
    where TKey : notnull, IEquatable<TKey> {
    /// <inheritdoc />
    public IQueryable<PrincipalRole<TKey>> Roles =>
        dbContext.Set<IdentityUserRole<TKey>>().Join(
            dbContext.Set<TRole>(),
            membership => membership.RoleId,
            role => role.Id,
            (membership, role) => new PrincipalRole<TKey> { PrincipalId = membership.UserId, Role = role.Name! });

    /// <inheritdoc />
    public IQueryable<PrincipalClaim<TKey>> Claims =>
        dbContext.Set<IdentityUserClaim<TKey>>()
            .Select(claim => new PrincipalClaim<TKey> {
                PrincipalId = claim.UserId, Type = claim.ClaimType!, Value = claim.ClaimValue!
            })
            .Concat(dbContext.Set<IdentityUserRole<TKey>>().Join(
                dbContext.Set<IdentityRoleClaim<TKey>>(),
                membership => membership.RoleId,
                claim => claim.RoleId,
                (membership, claim) => new PrincipalClaim<TKey> {
                    PrincipalId = membership.UserId, Type = claim.ClaimType!, Value = claim.ClaimValue!
                }));

    /// <inheritdoc />
    public IPermissionGrants Grants => grants ?? PermissionGrants.None;
}
