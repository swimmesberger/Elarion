using Elarion.Sql;

namespace Elarion.Authorization.PostgreSql;

/// <summary>
/// One share of a resource with a principal for an operation, a row of <c>elarion_resource_grants</c>, the table the
/// package's migration stream creates (ADR-0145). The five columns together are the key, so a share is recorded at most
/// once.
/// </summary>
[SqlRecord("elarion_resource_grants")]
internal sealed partial record ResourceGrantRow {
    /// <summary>The resource type discriminator, e.g. <c>"Contact"</c>.</summary>
    public required string ResourceType { get; init; }

    /// <summary>The resource identifier as invariant text.</summary>
    public required string ResourceId { get; init; }

    /// <summary>The principal kind, <c>"user"</c> or <c>"role"</c>.</summary>
    public required string PrincipalKind { get; init; }

    /// <summary>The principal identifier: a user id or a role name.</summary>
    public required string PrincipalId { get; init; }

    /// <summary>The operation the share authorizes, e.g. <c>"read"</c>.</summary>
    public required string Operation { get; init; }
}
