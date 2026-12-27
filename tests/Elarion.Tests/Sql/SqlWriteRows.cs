using Elarion.Abstractions;
using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>The declared error of a taken e-mail address (spec 0040, FR-001).</summary>
[DeclaredError("writes.email_taken", ErrorKind.Conflict, Message = "The e-mail address is taken.")]
public sealed partial record WriteClientEmailTaken(string Email);

/// <summary>The declared error of a taken handle, which the index compares without case.</summary>
[DeclaredError("writes.handle_taken", ErrorKind.Conflict)]
public sealed partial record WriteClientHandleTaken {
    public required string Handle { get; init; }
}

/// <summary>A versioned record with two unique indexes mapped to declared errors, one over an expression.</summary>
[SqlRecord("write_clients")]
[SqlUnique("ux_write_clients_email", typeof(WriteClientEmailTaken))]
[SqlUnique("ux_write_clients_handle", typeof(WriteClientHandleTaken))]
public sealed partial record WriteClient {
    [SqlKey] public required Guid Id { get; init; }

    public required string Email { get; init; }

    public required string Handle { get; init; }

    public required string Name { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>The declared error of a taken label.</summary>
[DeclaredError("writes.label_taken", ErrorKind.Conflict)]
public sealed partial record WriteTagLabelTaken(string Code, string Label);

/// <summary>A record without a version, written by upsert, overwrite and insert-or-get, with a mapped unique index.</summary>
[SqlRecord("write_tags")]
[SqlUnique("ux_write_tags_label", typeof(WriteTagLabelTaken))]
public sealed partial record WriteTag {
    [SqlKey] public required string Code { get; init; }

    public required string Label { get; init; }
}

/// <summary>A record copied in bulk, with a column the database assigns (spec 0040, FR-008).</summary>
[SqlRecord("write_copies")]
public sealed partial record WriteCopy {
    [SqlKey] public required Guid Id { get; init; }

    public required string Name { get; init; }

    [SqlGenerated] public string Source { get; init; } = "";
}

/// <summary>A record with a composite key, written many rows at a time (spec 0040, FR-011 to FR-013).</summary>
[SqlRecord("write_seats")]
public sealed partial record WriteSeat {
    [SqlKey] [SqlColumn("row_name")] public required string Row { get; init; }

    [SqlKey] public required int Number { get; init; }

    public required string Label { get; init; }
}

/// <summary>A record without a mapped constraint, for the plain insert-or-get.</summary>
[SqlRecord("write_settings")]
public sealed partial record WriteSetting {
    [SqlKey] public required string Name { get; init; }

    public required string Value { get; init; }
}

/// <summary>A record with a unique index beside its key, for an upsert with a clause of its own (spec 0140).</summary>
[SqlRecord("write_meters")]
public sealed partial record WriteMeter {
    [SqlKey] public required Guid Id { get; init; }

    public required string Label { get; init; }

    public required int Hits { get; init; }

    public string? Note { get; init; }
}

/// <summary>A record whose key the database compares without its trailing spaces, unlike .NET (spec 0140, FR-005).</summary>
[SqlRecord("write_codes")]
public sealed partial record WriteCode {
    [SqlKey] public required string Code { get; init; }

    public required string Text { get; init; }
}
