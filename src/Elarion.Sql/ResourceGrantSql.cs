using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

// A generated [ResourceFilter] calls it in the module's assembly, which references Elarion.Sql and no provider (ADR-0305).
// ReSharper disable once CheckNamespace
namespace Elarion.Authorization.PostgreSql;

/// <summary>
/// The recorded shares as a predicate for a statement on the SQL session (ADR-0287). A
/// <see cref="ResourceFilterAttribute{TEntity}">[ResourceFilter]</see> with <c>Shared = true</c> and the grants point
/// check both read shares through it, so a share means the same in a list and in <c>[RequireResource]</c>.
/// </summary>
public static class ResourceGrantSql {
    // The table the store's migration stream creates.
    private static readonly SqlStatement Grants = SqlStatement.Verbatim("elarion_resource_grants");
    private static readonly SqlStatement UserKind = SqlStatement.Verbatim($"'{ResourcePrincipal.UserKind}'");
    private static readonly SqlStatement RoleKind = SqlStatement.Verbatim($"'{ResourcePrincipal.RoleKind}'");

    /// <summary>
    /// Whether the resource is shared with <paramref name="user"/>, or with one of its roles, for
    /// <paramref name="operation"/>: an <c>EXISTS</c> over <c>elarion_resource_grants</c>. <see cref="SqlRows.None"/> for a
    /// caller who is not authenticated.
    /// </summary>
    /// <remarks>Type, ids, role names and the operation are compared case-sensitively, so a casing mismatch grants nothing.</remarks>
    /// <param name="user">The caller.</param>
    /// <param name="operation">The operation the share must be for.</param>
    /// <param name="resourceType">The resource type the shares are recorded under.</param>
    /// <param name="resourceId">
    /// The resource's id as SQL, compared as text: a column named with its table
    /// (<c>new($"{Contact.SqlColumns.Id.Qualified}")</c>), or a value.
    /// </param>
    public static SqlStatement SharedWith(
        ICurrentUser user, ResourceOperation operation, string resourceType, SqlStatement resourceId) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrEmpty(resourceType);
        ArgumentNullException.ThrowIfNull(resourceId);
        if (!user.IsAuthenticated) return SqlRows.None;

        return Shared(operation, resourceType, resourceId, new SqlStatement(
            $"""
             (elarion_share.principal_kind = {UserKind} AND elarion_share.principal_id = {user.UserId})
                     OR (elarion_share.principal_kind = {RoleKind}
                         AND elarion_share.principal_id = ANY({SqlArray.Of(user.Roles)}))
             """));
    }

    /// <summary>
    /// <see cref="SharedWith"/> for a principal the statement names instead of the caller (ADR-0292): whether the resource is
    /// shared with it, or with a role <paramref name="roles"/> gives it.
    /// </summary>
    /// <param name="roles">
    /// A <c>SELECT</c> with the columns <c>principal_id</c> and <c>role</c>: <see cref="ISqlPrincipalDirectory{TKey}.Roles"/>.
    /// </param>
    /// <param name="principalId">The principal's id as SQL: a column named with its table or alias.</param>
    /// <param name="operation">The operation the share must be for.</param>
    /// <param name="resourceType">The resource type the shares are recorded under.</param>
    /// <param name="resourceId">The resource's id as SQL, as for <see cref="SharedWith"/>.</param>
    public static SqlStatement SharedWithPrincipal(
        SqlStatement roles, SqlStatement principalId, ResourceOperation operation, string resourceType,
        SqlStatement resourceId) {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(principalId);
        ArgumentException.ThrowIfNullOrEmpty(resourceType);
        ArgumentNullException.ThrowIfNull(resourceId);
        return Shared(operation, resourceType, resourceId, new SqlStatement(
            $"""
             (elarion_share.principal_kind = {UserKind} AND elarion_share.principal_id = CAST({principalId} AS text))
                     OR (elarion_share.principal_kind = {RoleKind}
                         AND EXISTS (SELECT 1 FROM ({roles}) AS elarion_role
                                     WHERE elarion_role.principal_id = {principalId}
                                       AND elarion_role.role = elarion_share.principal_id))
             """));
    }

    // What a share is: of the resource, for the operation, with one of the principals.
    private static SqlStatement Shared(
        ResourceOperation operation, string resourceType, SqlStatement resourceId, SqlStatement principals) {
        return new SqlStatement(
            $"""
             EXISTS (
                 SELECT 1 FROM {Grants} AS elarion_share
                 WHERE elarion_share.resource_type = {resourceType}
                   AND elarion_share.resource_id = CAST({resourceId} AS text)
                   AND elarion_share.operation = {operation.Name}
                   AND ({principals}))
             """);
    }
}
