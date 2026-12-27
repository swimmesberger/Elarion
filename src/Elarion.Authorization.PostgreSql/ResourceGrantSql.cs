using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Elarion.Authorization.PostgreSql;

/// <summary>
/// The recorded shares as a predicate for a statement on the SQL session (ADR-0287). A
/// <see cref="SqlResourceFilterAttribute{TRecord}">[SqlResourceFilter]</see> with <c>Shared = true</c> and the grants point
/// check both read shares through it, so a share means the same in a list and in <c>[RequireResource]</c>.
/// </summary>
public static class ResourceGrantSql {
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

        return new SqlStatement(
            $"""
             EXISTS (
                 SELECT 1 FROM {ResourceGrantRow.Table} AS elarion_share
                 WHERE elarion_share.resource_type = {resourceType}
                   AND elarion_share.resource_id = CAST({resourceId} AS text)
                   AND elarion_share.operation = {operation.Name}
                   AND ((elarion_share.principal_kind = {UserKind} AND elarion_share.principal_id = {user.UserId})
                     OR (elarion_share.principal_kind = {RoleKind}
                         AND elarion_share.principal_id = ANY({SqlArray.Of(user.Roles)}))))
             """);
    }
}
