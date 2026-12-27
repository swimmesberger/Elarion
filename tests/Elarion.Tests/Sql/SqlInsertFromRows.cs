using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>A line of an import, in the import table (spec 0091).</summary>
[SqlRecord("import_lines")]
public sealed partial record ImportLine {
    [SqlKey] public required Guid ImportId { get; init; }

    [SqlKey] public required int Line { get; init; }

    public required string Sku { get; init; }

    public required int Quantity { get; init; }

    public required int PriceCents { get; init; }
}

/// <summary>What an import is published to: a keyed record without a version.</summary>
[SqlRecord("stock_levels")]
public sealed partial record StockLevel {
    [SqlKey] public required string Sku { get; init; }

    public required int Quantity { get; init; }

    public required int PriceCents { get; init; }
}

/// <summary>One row per change of a stock level, without a key.</summary>
[SqlRecord("stock_movements")]
public sealed partial record StockMovement {
    public required string Sku { get; init; }

    public required int Change { get; init; }

    public required Guid ImportId { get; init; }
}

/// <summary>A record whose key the database assigns.</summary>
[SqlRecord("stock_notes")]
public sealed partial record StockNote {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string Sku { get; init; }

    public required string Text { get; init; }
}

/// <summary>A record with a quoted column (ADR-0185).</summary>
[SqlRecord("stock_prices")]
public sealed partial record StockPrice {
    [SqlKey] public required string Sku { get; init; }

    [SqlColumn("PriceCents")] public required int PriceCents { get; init; }
}

/// <summary>A tenant-scoped stock level, whose key every tenant shares.</summary>
[SqlRecord("tenant_stock_levels")]
[SqlTenantScoped]
public sealed partial record TenantStockLevel {
    [SqlKey] public required string Sku { get; init; }

    public Guid TenantId { get; init; }

    public required int Quantity { get; init; }
}

/// <summary>A versioned record, which has no upsert.</summary>
[SqlRecord("stock_counts")]
public sealed partial record StockCount {
    [SqlKey] public required string Sku { get; init; }

    public required int Counted { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>A record of assigned columns only.</summary>
[SqlRecord("stock_tickets")]
public sealed partial record StockTicket {
    [SqlKey] [SqlGenerated] public long Id { get; init; }
}
