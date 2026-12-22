using Microsoft.EntityFrameworkCore.Metadata;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// The resolved write shape for one entity type: the target table and the ordered list of columns a
/// bulk write sends. Produced by <see cref="BulkInsertTargetResolver"/>; the column order here is the
/// column order on the wire.
/// </summary>
internal sealed class BulkInsertTarget {
    /// <summary>The entity type the target was resolved for.</summary>
    public required IEntityType EntityType { get; init; }

    /// <summary>The table the entity type maps to.</summary>
    public required StoreObjectIdentifier StoreObject { get; init; }

    /// <summary>The written columns, in the order they must be written.</summary>
    public required IReadOnlyList<BulkInsertColumn> Columns { get; init; }

    /// <summary>
    /// The columns the insert leaves to the database (identity and serial, a column default, computed, a row
    /// version, a property the model never saves), in model order, each with its CLR member path; what read-back
    /// returns besides the primary key. A shadow property is not among them: no instance holds it.
    /// </summary>
    public IReadOnlyList<BulkInsertColumn> GeneratedColumns { get; init; } = [];

    /// <summary>
    /// <see langword="true"/> when the entity type has derived types in the model, in which case every
    /// instance's runtime type must equal the target type — a derived instance carries columns the
    /// resolved column list does not cover, so writing it would silently drop data.
    /// </summary>
    public required bool RequiresExactRuntimeType { get; init; }
}
