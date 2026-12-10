using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>A record with a key, a version and an archive table (spec 0028).</summary>
[SqlRecord("archive_orders")]
[SqlArchive]
public sealed partial record ArchiveOrder {
    [SqlKey] public required Guid Id { get; init; }

    public required string Customer { get; init; }

    public KeyOrderStatus Status { get; init; }

    public DateTimeOffset? ShippedAt { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>The child rows of <see cref="ArchiveOrder"/>, archived by the handler with their order.</summary>
[SqlRecord("archive_order_lines")]
[SqlArchive]
public sealed partial record ArchiveOrderLine {
    [SqlKey] public required Guid OrderId { get; init; }

    [SqlKey] public required int Line { get; init; }

    public required string Sku { get; init; }
}

/// <summary>A record whose key, a default and a computed column the database assigns, with a retention period.</summary>
[SqlRecord("archive_events")]
[SqlArchive("archive_events_history", RetentionDays = 30)]
public sealed partial record ArchiveEvent {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string Name { get; init; }

    [SqlGenerated] public string Source { get; init; } = "";

    [SqlGenerated] public int NameLength { get; init; }
}

/// <summary>A record whose version is PostgreSQL's <c>xmin</c>, which an archive table cannot have as a column.</summary>
[SqlRecord("archive_documents")]
[SqlArchive]
public sealed partial record ArchiveDocument {
    [SqlKey] public required Guid Id { get; init; }

    public required string Title { get; init; }

    [SqlColumn("xmin")] [SqlVersion] [SqlGenerated] public uint Version { get; init; }
}
