using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// A record over a table as EF Core creates it on Npgsql (ADR-0185): every name PascalCase, so PostgreSQL knows it only
/// quoted. The names in the attributes are the real spelling; the generator quotes them.
/// </summary>
[SqlRecord("QuotedMembers")]
public sealed partial record QuotedMember {
    [SqlKey, SqlColumn("Id")] public required Guid Id { get; init; }

    [SqlColumn("WorkspaceId")] public required Guid WorkspaceId { get; init; }

    [SqlColumn("UserId")] public required string UserId { get; init; }

    [SqlColumn("Role")] public required string Role { get; init; }

    [SqlColumn("Rank")] public required int Rank { get; init; }
}

/// <summary>A versioned record over a quoted table, with a column named after a reserved word.</summary>
[SqlRecord("\"QuotedDocuments\"")]
public sealed partial record QuotedDocument {
    [SqlKey, SqlColumn("Id")] public required Guid Id { get; init; }

    [SqlColumn("Title")] public required string Title { get; init; }

    [SqlColumn("user")] public required string Owner { get; init; }

    [SqlVersion, SqlColumn("Version")] public int Version { get; init; }
}

/// <summary>A record over a quoted table in a quoted schema, which only PostgreSQL has.</summary>
[SqlRecord("Billing.QuotedInvoices")]
public sealed partial record QuotedInvoice {
    [SqlKey, SqlColumn("Id")] public required long Id { get; init; }

    [SqlColumn("Total")] public required decimal Total { get; init; }
}
