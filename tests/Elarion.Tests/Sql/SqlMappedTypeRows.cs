using System.Net;
using System.Text.Json.Serialization;
using Elarion.Sql;
using Elarion.Tests.SqlMapping;
using NpgsqlTypes;

[assembly: SqlConverter(typeof(CustomerCodeConverter))]

namespace Elarion.Tests.SqlMapping;

// The mapped types of spec 0017. TypedOrder runs on PostgreSQL and SQLite; TypedPostgresRow holds the types only
// PostgreSQL has.

public enum TypedOrderStatus {
    Open = 0,
    Shipped = 1,
    Cancelled = 2,

    // An alias: the first declared name of a value is the one written.
    Canceled = Cancelled
}

[Flags]
public enum TypedOrderFlags {
    None = 0,
    Gift = 1,
    Express = 2
}

/// <summary>An enum whose type declares that it is stored as its number, everywhere.</summary>
[SqlEnum(SqlEnumStorage.Number)]
public enum TypedPriority {
    Low = 1,
    High = 2
}

/// <summary>An enum no record maps: its declaration registers it for hand-written statements.</summary>
[SqlEnum(SqlEnumStorage.Text)]
public enum TypedChannel {
    Web,
    Phone
}

/// <summary>A PostgreSQL enum type (<c>CREATE TYPE typed_mood AS ENUM</c>), stored by name.</summary>
public enum TypedMood {
    Calm,
    Busy
}

/// <summary>A strongly typed id that converts itself: no declaration needed.</summary>
public readonly record struct TypedOrderId(Guid Value) : ISqlConverter<TypedOrderId, Guid> {
    public static Guid ToProvider(TypedOrderId value) {
        return value.Value;
    }

    public static TypedOrderId FromProvider(Guid value) {
        return new TypedOrderId(value);
    }

    public static TypedOrderId New() {
        return new TypedOrderId(Guid.CreateVersion7());
    }
}

/// <summary>A value object over a string, converted by a converter the assembly declares.</summary>
public sealed record CustomerCode(string Value);

public sealed class CustomerCodeConverter : ISqlConverter<CustomerCode, string> {
    public static string ToProvider(CustomerCode value) {
        return value.Value;
    }

    public static CustomerCode FromProvider(string value) {
        return new CustomerCode(value);
    }
}

/// <summary>A converter declared on one property only: a number stored as text in reverse.</summary>
public sealed class ReversedConverter : ISqlConverter<int, string> {
    public static string ToProvider(int value) {
        return new string([.. value.ToString(System.Globalization.CultureInfo.InvariantCulture).Reverse()]);
    }

    public static int FromProvider(string value) {
        return int.Parse(new string([.. value.Reverse()]), System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>A positional value object, flattened into two columns.</summary>
public readonly record struct Money(decimal Amount, string Currency);

/// <summary>A nominal value object with an optional member, flattened with a prefix of its own.</summary>
public sealed record TypedAddress {
    public required string Street { get; init; }

    public required string City { get; init; }

    [SqlColumn("postcode")] public string? Zip { get; init; }
}

public sealed record TypedOrderNote {
    public required string Text { get; init; }

    public int Priority { get; init; }
}

[JsonSerializable(typeof(TypedOrderNote))]
public sealed partial class SqlMappedTypesJsonContext : JsonSerializerContext;

/// <summary>Every mapped type that both databases have, on a record with a key and a version.</summary>
[SqlRecord("typed_orders")]
public sealed partial record TypedOrder {
    [SqlKey] public required TypedOrderId Id { get; init; }

    public required CustomerCode Customer { get; init; }

    public CustomerCode? ReferredBy { get; init; }

    public TypedOrderStatus Status { get; init; }

    public TypedOrderStatus? PreviousStatus { get; init; }

    public TypedOrderFlags Flags { get; init; }

    public TypedPriority Priority { get; init; }

    /// <summary>A column that stores an enum other than its type does.</summary>
    [SqlEnum(SqlEnumStorage.Text)] public TypedPriority? Escalation { get; init; }

    [SqlConverter(typeof(ReversedConverter))] public int Code { get; init; }

    [SqlEmbedded] public required Money Total { get; init; }

    [SqlEmbedded] public Money? Discount { get; init; }

    [SqlEmbedded(Prefix = "ship_")] public TypedAddress? ShipTo { get; init; }

    public DateOnly DueOn { get; init; }

    public DateOnly? DeliveredOn { get; init; }

    public TimeOnly CutOff { get; init; }

    public TimeOnly? PickedAt { get; init; }

    public DateTimeOffset PlacedAt { get; init; }

    public DateTimeOffset? PaidAt { get; init; }

    [SqlJson] public TypedOrderNote? Note { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>A positional record whose key is an enum stored as text and whose other column is a typed id.</summary>
[SqlRecord("typed_status_owners")]
public sealed partial record TypedStatusOwner([property: SqlKey] TypedOrderStatus Status, TypedOrderId Owner);

/// <summary>The types only PostgreSQL has: arrays, a data type name, network addresses and ranges.</summary>
[SqlRecord("typed_postgres_rows")]
public sealed partial record TypedPostgresRow {
    [SqlKey] public required TypedOrderId Id { get; init; }

    public required string[] Tags { get; init; }

    public List<int>? Scores { get; init; }

    public IReadOnlyList<TypedOrderStatus> Statuses { get; init; } = [];

    public TypedOrderId[]? Related { get; init; }

    public List<CustomerCode> Codes { get; init; } = [];

    public DateTimeOffset[] Instants { get; init; } = [];

    [SqlColumn(TypeName = "typed_mood")] public TypedMood Mood { get; init; }

    public IPAddress? Address { get; init; }

    public IPNetwork? Network { get; init; }

    public NpgsqlRange<int> Seats { get; init; }

    public NpgsqlRange<DateOnly>? Stay { get; init; }
}

/// <summary>A key compared without regard to case: the parameters are sent as <c>citext</c>.</summary>
[SqlRecord("typed_logins")]
public sealed partial record TypedLogin {
    [SqlKey] [SqlColumn(TypeName = "citext")] public required string Email { get; init; }

    public required string Name { get; init; }
}
