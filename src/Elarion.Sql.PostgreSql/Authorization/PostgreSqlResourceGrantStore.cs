using Elarion.Abstractions.Authorization;
using Elarion.Sql;

namespace Elarion.Authorization.PostgreSql;

/// <summary>
/// The durable <see cref="IResourceGrantStore"/>, written once against the scope's <see cref="ISqlSession"/>
/// (ADR-0145): a grant or a revocation joins the unit of work's transaction, so a share commits or rolls back with the
/// business write that made it, whether the host's contexts are EF Core or none.
/// </summary>
/// <remarks>
/// A grant is <c>INSERT … ON CONFLICT DO NOTHING</c>, so a concurrent duplicate never raises a unique violation that
/// would abort the caller's transaction; zero rows affected means the share already exists. Values are stored and
/// matched exactly as given (case-sensitive), so a casing mismatch fails closed.
/// </remarks>
internal sealed class PostgreSqlResourceGrantStore(ISqlSession session) : IResourceGrantStore {
    /// <inheritdoc />
    public async ValueTask GrantAsync(ResourceGrant grant, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(grant);
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {ResourceGrantRow.Table} (resource_type, resource_id, principal_kind, principal_id, operation)
                 VALUES ({grant.ResourceType}, {grant.ResourceId}, {grant.Principal.Kind}, {grant.Principal.Id},
                         {grant.Operation.Name})
                 ON CONFLICT (resource_type, resource_id, principal_kind, principal_id, operation) DO NOTHING
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RevokeAsync(ResourceGrant grant, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(grant);
        await session.ExecuteAsync(
                $"""
                 DELETE FROM {ResourceGrantRow.Table}
                 WHERE resource_type = {grant.ResourceType} AND resource_id = {grant.ResourceId}
                   AND principal_kind = {grant.Principal.Kind} AND principal_id = {grant.Principal.Id}
                   AND operation = {grant.Operation.Name}
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ResourceGrant>> GetGrantsAsync(
        string resourceType, string resourceId, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(resourceType);
        ArgumentNullException.ThrowIfNull(resourceId);
        var rows = await session.QueryAsync<ResourceGrantRow>(
                $"{ResourceGrantRow.Select} WHERE resource_type = {resourceType} AND resource_id = {resourceId}", ct)
            .ConfigureAwait(false);
        return rows.ConvertAll(static row => new ResourceGrant(
            row.ResourceType,
            row.ResourceId,
            new ResourcePrincipal(row.PrincipalKind, row.PrincipalId),
            new ResourceOperation(row.Operation)));
    }
}
