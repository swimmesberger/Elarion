using Elarion.Sql;

namespace Elarion.Actors.PostgreSql;

/// <summary>
/// The persisted row backing <see cref="IActorSnapshotStore"/>: one snapshot per actor activation identity, a row of
/// <c>elarion_actor_snapshots</c>, the table the package's migration stream creates (ADR-0047, ADR-0145). The payload
/// is canonical-JSON text stored as <c>jsonb</c>, so operators can inspect actor state with plain SQL.
/// </summary>
[SqlRecord("elarion_actor_snapshots")]
internal sealed partial record ActorSnapshotRow {
    /// <summary>The actor's logical name (the facade name, e.g. <c>OrderFulfillment</c>).</summary>
    [SqlKey]
    public required string ActorName { get; init; }

    /// <summary>The activation key's canonical text (<c>"singleton"</c> for singleton actors).</summary>
    [SqlKey]
    public required string ActorKey { get; init; }

    /// <summary>The snapshot payload — canonical-JSON text of the actor's state type.</summary>
    public required string State { get; init; }

    /// <summary>When the snapshot was last written.</summary>
    public DateTimeOffset UpdatedOnUtc { get; init; }

    /// <summary>
    /// The optimistic-concurrency version; minted lineage-unique (random) at create and incremented on every write, so
    /// a version from a cleared lineage never matches a re-created one (the ABA guard).
    /// </summary>
    public long Version { get; init; }
}
