using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

public enum KeyOrderStatus {
    Open = 0,
    Shipped = 1
}

/// <summary>A record with a key and a numeric version (spec 0010).</summary>
[SqlRecord("key_orders")]
public sealed partial record KeyOrder {
    [SqlKey] public required Guid Id { get; init; }

    public required string Customer { get; init; }

    public KeyOrderStatus Status { get; init; }

    public DateTimeOffset? ShippedAt { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>A record whose key is two properties, without a version; a child of its order (spec 0030).</summary>
[SqlRecord("key_order_lines")]
public sealed partial record KeyOrderLine {
    [SqlKey] [SqlForeignKey(typeof(KeyOrder))] public required Guid OrderId { get; init; }

    [SqlKey] public required int Line { get; init; }

    public required string Sku { get; init; }

    public int Quantity { get; init; }
}

/// <summary>A lookup record with a key assigned in code and no version: written by upsert and overwrite.</summary>
[SqlRecord("key_countries")]
public sealed partial record KeyCountry {
    [SqlKey] public required string Code { get; init; }

    public required string Name { get; init; }
}

/// <summary>A record whose key, a default and a computed column are assigned by the database.</summary>
[SqlRecord("key_events")]
public sealed partial record KeyEvent {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string Name { get; init; }

    [SqlGenerated] public string Source { get; init; } = "";

    [SqlGenerated] public int NameLength { get; init; }
}

/// <summary>A record whose version is PostgreSQL's system column <c>xmin</c>.</summary>
[SqlRecord("key_documents")]
public sealed partial record KeyDocument {
    [SqlKey] public required Guid Id { get; init; }

    public required string Title { get; init; }

    [SqlColumn("xmin")] [SqlVersion] [SqlGenerated] public uint Version { get; init; }
}

/// <summary>A counter with a key and no version: written read-modify-write under a lock (spec 0024).</summary>
[SqlRecord("key_counters")]
public sealed partial record KeyCounter {
    [SqlKey] public required string Name { get; init; }

    public int Value { get; init; }
}
