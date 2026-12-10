using System.Globalization;
using Elarion.Abstractions.Authorization;
using Elarion.Sql;

namespace Elarion.Authorization.PostgreSql;

/// <summary>
/// The grants-backed <see cref="IResourceAuthorizer"/>, one <c>EXISTS</c> on the scope's <see cref="ISqlSession"/>
/// (ADR-0145): authorizes a point check when <c>elarion_resource_grants</c> records a share of that resource (the
/// stable <see cref="ResourceAuthorizationContext.ResourceTypeName"/> and the invariant text of the id) with the
/// caller's user id or any of their roles, for the operation. A resource type with its own registered check
/// (<c>AddElarionResourceFilterCheck</c>, which sees the owner rule and every other part of the entity's filter) is
/// answered by that check instead; the grants alone know only shares.
/// </summary>
/// <remarks>
/// The check reads on the request's session, so a share written earlier in the same unit of work is seen. The resource
/// type, principal ids and role names are matched case-sensitively (the database's default collation): a casing
/// mismatch between a stored grant and <c>ICurrentUser</c> denies, it never grants access.
/// </remarks>
internal sealed class PostgreSqlGrantResourceAuthorizer(ISqlSession session, IServiceProvider services)
    : IResourceAuthorizer {
    private static readonly SqlStatement UserKind = SqlStatement.Verbatim($"'{ResourcePrincipal.UserKind}'");
    private static readonly SqlStatement RoleKind = SqlStatement.Verbatim($"'{ResourcePrincipal.RoleKind}'");

    /// <inheritdoc />
    public async ValueTask<bool> AuthorizeResourceAsync(ResourceAuthorizationContext context, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);

        if (ResourceTypeAuthorizer.Find(services, context.ResourceType) is { } typed)
            return await typed.AuthorizeResourceAsync(context, ct).ConfigureAwait(false);

        var user = context.User;
        if (!user.IsAuthenticated || context.ResourceId is null) return false;

        var resourceType = context.ResourceTypeName;
        // Invariant, like the id the [ResourceFilter] Shared rule compares in SQL: the current culture can format a
        // number differently (another negative sign), and such an id would match no stored grant.
        var resourceId = Convert.ToString(context.ResourceId, CultureInfo.InvariantCulture);
        var operation = context.Operation.Name;
        var userId = user.UserId;
        var roles = SqlArray.Of(user.Roles);

        return await session.ExecuteScalarAsync<bool>(
                $"""
                 SELECT EXISTS (
                     SELECT 1 FROM {ResourceGrantRow.Table}
                     WHERE resource_type = {resourceType} AND resource_id = {resourceId} AND operation = {operation}
                       AND ((principal_kind = {UserKind} AND principal_id = {userId})
                         OR (principal_kind = {RoleKind} AND principal_id = ANY({roles}))))
                 """,
                ct)
            .ConfigureAwait(false);
    }
}
