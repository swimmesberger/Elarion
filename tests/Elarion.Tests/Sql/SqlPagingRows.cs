using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

// The rows of spec 0031 (paging on the SQL session): a record whose columns cover every kind of sortable column — text,
// a number, an instant, an enum stored by name, an enum stored by number, a Boolean and a typed key with a converter —
// and one that is not sortable (a nullable column).

/// <summary>An order's state, stored by its name.</summary>
public enum PagingStatus {
    Open = 0,
    Shipped = 1,
    Closed = 2
}

/// <summary>An order's priority, stored by its number, so it sorts by the number and not by the name.</summary>
[SqlEnum(SqlEnumStorage.Number)]
public enum PagingPriority {
    Low = 3,
    Normal = 2,
    High = 1
}

/// <summary>A typed key over a <see cref="Guid"/>, which sorts and seeks by the value its converter stores.</summary>
public readonly record struct PagingOrderId(Guid Value) : ISqlConverter<PagingOrderId, Guid> {
    public static Guid ToProvider(PagingOrderId value) {
        return value.Value;
    }

    public static PagingOrderId FromProvider(Guid value) {
        return new PagingOrderId(value);
    }
}

/// <summary>
/// An order of a test batch: <see cref="Batch"/> keeps the rows of one test apart from another's in a shared database.
/// </summary>
[SqlRecord("paging_orders")]
public sealed partial record PagingOrder {
    [SqlKey] public required PagingOrderId Id { get; init; }

    public required string Batch { get; init; }

    public required string Customer { get; init; }

    public required int Amount { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public PagingStatus Status { get; init; }

    public PagingPriority Priority { get; init; }

    public bool Rush { get; init; }

    public string? Note { get; init; }
}

/// <summary>Another record with the same column names, whose cursors an order's list must refuse.</summary>
[SqlRecord("paging_orders")]
public sealed partial record PagingOrderCopy {
    [SqlKey] public required PagingOrderId Id { get; init; }

    public required string Batch { get; init; }

    public required string Customer { get; init; }

    public required int Amount { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public PagingStatus Status { get; init; }

    public PagingPriority Priority { get; init; }

    public bool Rush { get; init; }

    public string? Note { get; init; }
}
