using Elarion.Abstractions.Authorization;
using Elarion.Sql;

namespace Elarion.Identity.PostgreSql;

/// <summary>
/// The <see cref="ISqlPrincipalDirectory{TKey}"/> over the Identity tables (ADR-0288): a principal's roles are its
/// <c>user_roles</c>, by role name, and its claims are its own plus those of every role it is in. That is what Identity's
/// default claims principal factory puts on a principal, so the directory agrees with the one a stock host builds.
/// </summary>
/// <typeparam name="TKey">The Identity key type.</typeparam>
internal sealed class PostgreSqlIdentityPrincipalDirectory<TKey>(IdentityTables tables, IPermissionGrants? grants = null)
    : ISqlPrincipalDirectory<TKey>
    where TKey : notnull {
    /// <inheritdoc />
    public SqlStatement Roles { get; } = new(
        $"SELECT ur.user_id AS principal_id, r.name AS role FROM {tables.UserRoles} ur JOIN {tables.Roles} r ON r.id = ur.role_id");

    /// <inheritdoc />
    public SqlStatement Claims { get; } = new(
        $"""
         SELECT uc.user_id AS principal_id, uc.claim_type AS type, uc.claim_value AS value FROM {tables.UserClaims} uc
         UNION ALL
         SELECT ur.user_id, rc.claim_type, rc.claim_value
         FROM {tables.UserRoles} ur JOIN {tables.RoleClaims} rc ON rc.role_id = ur.role_id
         """);

    /// <inheritdoc />
    public IPermissionGrants Grants => grants ?? PermissionGrants.None;
}
