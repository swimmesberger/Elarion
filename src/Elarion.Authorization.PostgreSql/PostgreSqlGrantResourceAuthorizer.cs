using System.Globalization;
using Elarion.Abstractions.Authorization;
using Elarion.Sql;

namespace Elarion.Authorization.PostgreSql;

/// <summary>
/// The grants-backed <see cref="IResourceAuthorizer"/>, one <c>EXISTS</c> on the scope's <see cref="ISqlSession"/>
/// (ADR-0145): authorizes a point check when <c>elarion_resource_grants</c> records a share of that resource (the
/// stable <see cref="ResourceAuthorizationContext.ResourceTypeName"/> and the invariant text of the id) with the
/// caller's user id or any of their roles, for the operation. A resource type with its own registered check
/// (a registered <c>[ResourceFilter]</c> over a SQL record, or <c>AddElarionResourceFilterCheck</c> on EF Core, which see the owner rule and
/// every other part of the type's filter) is answered by that check instead; the grants alone know only shares.
/// </summary>
/// <remarks>
/// The check reads on the request's session, so a share written earlier in the same unit of work is seen. The resource
/// type, principal ids and role names are matched case-sensitively (the database's default collation): a casing
/// mismatch between a stored grant and <c>ICurrentUser</c> denies, it never grants access.
/// </remarks>
internal sealed class PostgreSqlGrantResourceAuthorizer(ISqlSession session, IServiceProvider services)
    : IResourceAuthorizer {
    /// <inheritdoc />
    public async ValueTask<bool> AuthorizeResourceAsync(ResourceAuthorizationContext context, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);

        if (ResourceTypeAuthorizer.Find(services, context.ResourceType) is { } typed)
            return await typed.AuthorizeResourceAsync(context, ct).ConfigureAwait(false);

        if (!context.User.IsAuthenticated || context.ResourceId is null) return false;

        // Invariant, like the id a filter's share rule compares in SQL: the current culture can format a number
        // differently (another negative sign), and such an id would match no stored grant.
        var resourceId = Convert.ToString(context.ResourceId, CultureInfo.InvariantCulture);
        var shared = ResourceGrantSql.SharedWith(
            context.User, context.Operation, context.ResourceTypeName, new SqlStatement($"{resourceId}"));
        return await session.QueryValueAsync<bool>($"SELECT {shared}", ct).ConfigureAwait(false);
    }
}
