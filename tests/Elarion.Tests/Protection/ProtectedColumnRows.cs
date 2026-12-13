using Elarion.Abstractions.Protection;
using Elarion.Sql;

namespace Elarion.Tests.Protection;

/// <summary>A SQL record with protected columns (spec 0056): one nullable, one not.</summary>
[SqlRecord("protected_upstreams")]
public sealed partial record ProtectedUpstream {
    [SqlKey] public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required ProtectedValue Token { get; init; }

    public ProtectedValue? Secret { get; init; }
}
