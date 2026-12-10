using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>A note on an order line: a child whose foreign key is the line's composite key (spec 0030).</summary>
[SqlRecord("key_line_notes")]
public sealed partial record KeyLineNote {
    [SqlKey] public required Guid Id { get; init; }

    [SqlForeignKey(typeof(KeyOrderLine), Name = "Line")]
    public required Guid OrderId { get; init; }

    [SqlForeignKey(typeof(KeyOrderLine), Name = "Line")]
    public required int Line { get; init; }

    public required string Text { get; init; }
}

/// <summary>A category tree: a record that is its own parent, through a nullable foreign key.</summary>
[SqlRecord("key_categories")]
public sealed partial record KeyCategory {
    [SqlKey] public required Guid Id { get; init; }

    [SqlForeignKey(typeof(KeyCategory), Name = "Parent")]
    public Guid? ParentId { get; init; }

    public required string Name { get; init; }
}

/// <summary>A strongly typed id that converts itself: the key type a ticket's foreign keys share.</summary>
public readonly record struct KeyTicketId(Guid Value) : ISqlConverter<KeyTicketId, Guid> {
    public static Guid ToProvider(KeyTicketId value) {
        return value.Value;
    }

    public static KeyTicketId FromProvider(Guid value) {
        return new KeyTicketId(value);
    }
}

/// <summary>A record whose key is a converted type.</summary>
[SqlRecord("key_tickets")]
public sealed partial record KeyTicket {
    [SqlKey] public required KeyTicketId Id { get; init; }

    public required string Title { get; init; }
}

/// <summary>A child of a ticket, referencing it by the converted key type.</summary>
[SqlRecord("key_ticket_comments")]
public sealed partial record KeyTicketComment {
    [SqlKey] public required Guid Id { get; init; }

    [SqlForeignKey(typeof(KeyTicket))] public required KeyTicketId TicketId { get; init; }

    public required string Body { get; init; }
}
