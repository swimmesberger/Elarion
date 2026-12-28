using Elarion.Abstractions.Authorization;

namespace Elarion.Sql;

/// <summary>
/// The point check of one record type by its resource filter (ADR-0287): authorized is a row with the request's id among
/// the rows <see cref="SqlResourceRule{TRecord}.Allows"/> lets the caller access, one <c>EXISTS</c> on the scope's session
/// over the predicate the list splices, so the two cannot disagree.
/// </summary>
/// <remarks>
/// A row that does not exist is denied like a hidden one, for a caller nothing restricts too, which is what makes
/// <c>DenyAs = ResourceDenial.NotFound</c> indistinguishable from a missing record. A
/// <see cref="SqlTenantScopedAttribute">[SqlTenantScoped]</see> record is read in the session's current tenant, as every
/// statement by key is.
/// </remarks>
internal sealed class SqlFilterResourceAuthorizer<TRecord, TFilter>(ISqlSession session) : IResourceAuthorizer
    where TRecord : ISqlRecord<TRecord>
    where TFilter : ISqlResourceFilter<TRecord> {
    /// <inheritdoc />
    public async ValueTask<bool> AuthorizeResourceAsync(ResourceAuthorizationContext context, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);

        var rule = TFilter.Rule;
        // No id, or one that cannot be this record's, names no row: deny rather than guess.
        if (rule.Id is not { } id || context.ResourceId is null || !id.TryConvert(context.ResourceId, out var key))
            return false;

        var allowed = rule.Allows(context.User, context.Operation);
        if (ReferenceEquals(allowed, SqlRows.None)) return false;

        var tenant = SqlTenantRows.For<TRecord>(session) is { IsSystemScope: false } scope
            ? new SqlStatement($" AND {SqlStatement.Verbatim(id.Column.Table + "." + scope.Column.Column)} = {scope.Tenant}")
            : SqlStatement.Empty;
        return await session.QueryValueAsync<bool>(
                $"""
                 SELECT EXISTS (
                     SELECT 1 FROM {SqlStatement.Verbatim(id.Column.Table)}
                     WHERE {id.Column.Qualified} = {key} AND {allowed}{tenant})
                 """,
                ct)
            .ConfigureAwait(false);
    }
}
