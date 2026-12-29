namespace Elarion.Migrations;

/// <summary>
/// A schema snapshot (ADR-0150): the checked-in description of the schema the migration plan produces, written by
/// <c>db snapshot</c> from the plan's steps and a throwaway database, never from the application's records. The SQL
/// generator reads it (<c>elarion-sql-schema.json</c>) to check every <c>[SqlRecord]</c> against the tables, and to
/// write the properties of a record from the schema; <c>db status</c> and <see cref="SchemaDrift"/> compare it with a
/// live database.
/// </summary>
/// <remarks>
/// The snapshot records, per migration stream, the steps it was written from (<see cref="Streams"/>), so that a
/// script added or changed since is noticed without a database: the build warns, and <c>db status</c> fails.
/// </remarks>
public sealed record SchemaSnapshot {
    /// <summary>The file name the generator and the commands look for: <c>elarion-sql-schema.json</c>.</summary>
    public const string FileName = "elarion-sql-schema.json";

    /// <summary>
    /// The version of the file's layout this library writes. It reads this one and format 1, which predates the derived
    /// nullability of a view's columns (ADR-0178): a view's columns read from a format 1 file have
    /// <see cref="SchemaColumn.NullabilityUnknown"/> set.
    /// </summary>
    public const int CurrentFormat = 2;

    /// <summary>The database the snapshot describes: <c>postgresql</c> or <c>sqlite</c>.</summary>
    public required string Provider { get; init; }

    /// <summary>
    /// The schema an unqualified table name resolves to (the first schema of PostgreSQL's search path);
    /// <see langword="null"/> on a database without schemas.
    /// </summary>
    public string? DefaultSchema { get; init; }

    /// <summary>The migration streams the snapshot was written from, in the order they run, the application's last.</summary>
    public IReadOnlyList<SchemaSnapshotStream> Streams { get; init; } = [];

    /// <summary>The tables and views, ordered by schema and name. History tables are not among them.</summary>
    public IReadOnlyList<SchemaTable> Tables { get; init; } = [];

    /// <summary>PostgreSQL's enum types, ordered by schema and name.</summary>
    public IReadOnlyList<SchemaEnum> Enums { get; init; } = [];

    /// <summary>
    /// The application's fixed-text statements as the throwaway database described them, ordered by text (ADR-0159);
    /// <see langword="null"/> when the snapshot's provider does not describe statements, or it was written before
    /// statements were described. The SQL generator checks each statement and the record it reads against it.
    /// </summary>
    public IReadOnlyList<SchemaStatement>? Statements { get; init; }

    /// <summary>The table or view of that name: schema-qualified, or resolved against <see cref="DefaultSchema"/>.</summary>
    /// <param name="name">The name as a statement writes it: <c>orders</c>, <c>billing.invoices</c>, <c>"Orders"</c>.</param>
    public SchemaTable? FindTable(string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var (schema, table) = SchemaNames.Split(name);
        schema ??= DefaultSchema;
        return Tables.FirstOrDefault(t => SchemaNames.Same(t.Schema, schema) && SchemaNames.Same(t.Name, table));
    }

    /// <summary>Reads a snapshot from its JSON text.</summary>
    /// <exception cref="FormatException">The text is not a snapshot this library can read.</exception>
    public static SchemaSnapshot Parse(string json) {
        ArgumentNullException.ThrowIfNull(json);
        return SchemaSnapshotJson.Read(json);
    }

    /// <summary>Reads the snapshot file at <paramref name="path"/>.</summary>
    /// <exception cref="FormatException">The file is not a snapshot this library can read.</exception>
    public static async Task<SchemaSnapshot> ReadFileAsync(string path, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Parse(await File.ReadAllTextAsync(path, cancellationToken));
    }

    /// <summary>
    /// The snapshot as the file holds it: indented JSON with LF line endings, every list in a fixed order, so that a
    /// change to the schema is a small diff.
    /// </summary>
    public string ToJson() {
        return SchemaSnapshotJson.Write(this);
    }
}

/// <summary>One migration stream of a <see cref="SchemaSnapshot"/>: where its history lives and the steps it holds.</summary>
public sealed record SchemaSnapshotStream {
    /// <summary>The stream's name; <see langword="null"/> for the application's stream.</summary>
    public string? Name { get; init; }

    /// <summary>The stream's schema; <see langword="null"/> when its history is where the connection points.</summary>
    public string? Schema { get; init; }

    /// <summary>The name of the stream's history table.</summary>
    public required string HistoryTable { get; init; }

    /// <summary>Every step of the stream the snapshot was written from, in the order of the plan.</summary>
    public IReadOnlyList<SchemaSnapshotStep> Steps { get; init; } = [];
}

/// <summary>One step a <see cref="SchemaSnapshot"/> was written from.</summary>
/// <param name="Kind">The step kind: <c>sql</c>, <c>code</c> or <c>ef</c>.</param>
/// <param name="Version">The version; <see langword="null"/> for a repeatable script.</param>
/// <param name="Name">The step name: the script's file name, the code step's type name, the EF migration id.</param>
/// <param name="Checksum">The checksum of a script; <see langword="null"/> for a step without content.</param>
public sealed record SchemaSnapshotStep(string Kind, string? Version, string Name, string? Checksum);

/// <summary>A table or view of a <see cref="SchemaSnapshot"/>.</summary>
public sealed record SchemaTable {
    /// <summary>The schema; <see langword="null"/> on a database without schemas.</summary>
    public string? Schema { get; init; }

    /// <summary>The name.</summary>
    public required string Name { get; init; }

    /// <summary><see cref="SchemaTableKind.Table"/> or <see cref="SchemaTableKind.View"/>.</summary>
    public SchemaTableKind Kind { get; init; } = SchemaTableKind.Table;

    /// <summary>
    /// The migration stream whose steps created the table; <see langword="null"/> for the application's stream. A
    /// baseline script of a stream holds its own tables only.
    /// </summary>
    public string? Stream { get; init; }

    /// <summary>The table's comment, which becomes the documentation of a record from the schema.</summary>
    public string? Comment { get; init; }

    /// <summary>The columns, in the table's order.</summary>
    public IReadOnlyList<SchemaColumn> Columns { get; init; } = [];

    /// <summary>The columns of the primary key, in the key's order; empty when there is none.</summary>
    public IReadOnlyList<string> PrimaryKey { get; init; } = [];

    /// <summary>The column sets of the unique constraints and plain unique indexes, each in its order.</summary>
    public IReadOnlyList<IReadOnlyList<string>> UniqueKeys { get; init; } = [];

    /// <summary>
    /// Every constraint and index that refuses a duplicate, by name: the primary key, the unique constraints and the
    /// unique indexes, partial and over expressions included, ordered by name. A SQL record maps a name to a declared
    /// error (<c>[SqlUnique]</c>), and the build checks that the name is a constraint of the record's table.
    /// </summary>
    public IReadOnlyList<SchemaUniqueConstraint> UniqueConstraints { get; init; } = [];

    /// <summary>
    /// In a model an <see cref="IModelSchemaDescriber"/> describes: somebody else keeps the table, and the model maps the
    /// columns it uses. A column it leaves out is then no difference. A snapshot of a database neither has nor writes it.
    /// </summary>
    public bool MappedInPart { get; init; }

    /// <summary>The name as a statement writes it: <c>schema.name</c>, or the name alone.</summary>
    public string QualifiedName => Schema is null ? Name : Schema + "." + Name;

    /// <summary>The column of that name, compared as the database compares unquoted names.</summary>
    public SchemaColumn? FindColumn(string name) {
        var (_, column) = SchemaNames.Split(name);
        return Columns.FirstOrDefault(c => SchemaNames.Same(c.Name, column));
    }
}

/// <summary>A constraint or index of a <see cref="SchemaTable"/> that refuses a duplicate.</summary>
public sealed record SchemaUniqueConstraint {
    /// <summary>The name: the constraint's, or the index's when no constraint owns it.</summary>
    public required string Name { get; init; }

    /// <summary>The columns, in the index's order; empty when a key part is an expression.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>Whether it is the primary key.</summary>
    public bool Primary { get; init; }

    /// <summary>Whether it applies to the rows of a predicate only (a partial index).</summary>
    public bool Partial { get; init; }
}

/// <summary>What a <see cref="SchemaTable"/> is.</summary>
public enum SchemaTableKind {
    /// <summary>A table (on PostgreSQL also a partitioned table).</summary>
    Table,

    /// <summary>
    /// A view or a materialized view. PostgreSQL keeps no <c>NOT NULL</c> for its columns, so <c>db snapshot</c> derives
    /// each column's nullability from the view's plan (ADR-0178); a column it cannot derive has
    /// <see cref="SchemaColumn.NullabilityUnknown"/> set.
    /// </summary>
    View
}

/// <summary>A column of a <see cref="SchemaTable"/>.</summary>
public sealed record SchemaColumn {
    /// <summary>The name.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The type: PostgreSQL's type name as its catalog spells it (<c>int4</c>, <c>timestamptz</c>, <c>_text</c> for an
    /// array of text, the name of an enum type; a domain is described by its base type), or the type SQLite's table
    /// declares, in upper case (<c>INTEGER</c>, <c>TEXT</c>, empty for none).
    /// </summary>
    public required string Type { get; init; }

    /// <summary>
    /// Whether the column can hold <c>NULL</c>. For a view's column <see langword="false"/> only when the view's
    /// definition proves it never does (ADR-0178), and <see langword="true"/> when that is not known
    /// (<see cref="NullabilityUnknown"/>), so that a reader of this property alone never takes a column that can be NULL
    /// for a non-null one.
    /// </summary>
    public bool Nullable { get; init; }

    /// <summary>
    /// Whether the column's nullability is not known: a view's column that is neither a table's column read as it is nor
    /// an expression <c>db snapshot</c> proves non-null (ADR-0178), every column of a SQLite view, and every view column
    /// of a format 1 snapshot. <see cref="Nullable"/> is then <see langword="true"/>, and a check that reports a column
    /// that can be NULL skips it. Always <see langword="false"/> for a table's column.
    /// </summary>
    public bool NullabilityUnknown { get; init; }

    /// <summary>The default expression as the database writes it back; <see langword="null"/> for none.</summary>
    public string? Default { get; init; }

    /// <summary>Whether the database numbers the column: an identity column, or SQLite's <c>INTEGER PRIMARY KEY</c>.</summary>
    public bool Identity { get; init; }

    /// <summary>Whether the database computes the column (<c>GENERATED ALWAYS AS (…)</c>).</summary>
    public bool Generated { get; init; }

    /// <summary>The column's comment, which becomes the documentation of a generated property.</summary>
    public string? Comment { get; init; }

    /// <summary>
    /// The values a single-column <c>CHECK (column IN (…))</c> allows, in the constraint's order; <see langword="null"/>
    /// when there is no such constraint. The drift check compares them with an enum stored as text.
    /// </summary>
    public IReadOnlyList<string>? Values { get; init; }
}

/// <summary>A PostgreSQL enum type of a <see cref="SchemaSnapshot"/>.</summary>
public sealed record SchemaEnum {
    /// <summary>The schema.</summary>
    public string? Schema { get; init; }

    /// <summary>The type's name.</summary>
    public required string Name { get; init; }

    /// <summary>The labels, in the type's order.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];
}

/// <summary>
/// A fixed-text statement of a <see cref="SchemaSnapshot"/> as the database described it (ADR-0159): the types of its
/// parameters and of its result's columns, or the error the database refused it with.
/// </summary>
public sealed record SchemaStatement {
    /// <summary>The statement's text, with the <c>@p0, @p1, …</c> placeholders the SQL tier binds.</summary>
    public required string Text { get; init; }

    /// <summary>The type of each parameter, in placeholder order, as <see cref="SchemaColumn.Type"/> spells a type.</summary>
    public IReadOnlyList<string> Parameters { get; init; } = [];

    /// <summary>The columns of the statement's result, in order; empty for a statement that returns no rows.</summary>
    public IReadOnlyList<SchemaStatementColumn> Columns { get; init; } = [];

    /// <summary>Why the database refused the statement (a missing table or column, a syntax error); null when it did not.</summary>
    public SchemaStatementError? Error { get; init; }
}

/// <summary>A column of a <see cref="SchemaStatement"/>'s result.</summary>
public sealed record SchemaStatementColumn {
    /// <summary>The column's name in the result: the column's own, or its alias.</summary>
    public required string Name { get; init; }

    /// <summary>The type, as <see cref="SchemaColumn.Type"/> spells a type.</summary>
    public required string Type { get; init; }

    /// <summary>
    /// Whether the column can be <c>NULL</c>, known when the result reads a column of a table or a view as it is: as the
    /// table declares it, or as <c>db snapshot</c> derives it for the view's column (ADR-0178); <see langword="null"/> for
    /// an expression, or a view's column whose nullability is not known. On PostgreSQL a column read from the nullable
    /// side of an outer join is <see langword="true"/> whatever its table or view says, as the statement's generic plan
    /// shows (ADR-0176).
    /// </summary>
    public bool? Nullable { get; init; }

    /// <summary>The table the column is read from, <c>schema.table</c>; null for an expression.</summary>
    public string? Table { get; init; }

    /// <summary>The table's column; null for an expression.</summary>
    public string? Column { get; init; }
}

/// <summary>The error a database refused a <see cref="SchemaStatement"/> with.</summary>
/// <param name="Code">The database's error code (PostgreSQL's SQLSTATE, <c>42P01</c> for a missing table).</param>
/// <param name="Message">The database's message.</param>
public sealed record SchemaStatementError(string Code, string Message);

/// <summary>Splitting and comparing names the way the databases compare unquoted identifiers.</summary>
internal static class SchemaNames {
    /// <summary>
    /// <c>schema.table</c> into its parts, quotes removed; an unquoted part is kept as written and compared without
    /// case, as both databases compare unquoted names.
    /// </summary>
    public static (string? Schema, string Name) Split(string name) {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < name.Length; i++) {
            var c = name[i];
            if (c == '"') {
                if (quoted && i + 1 < name.Length && name[i + 1] == '"') {
                    current.Append('"');
                    i++;
                    continue;
                }

                quoted = !quoted;
                continue;
            }

            if (c == '.' && !quoted) {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        parts.Add(current.ToString());
        return parts.Count >= 2 ? (parts[^2].Trim(), parts[^1].Trim()) : (null, parts[0].Trim());
    }

    /// <summary>Whether two names are the same: both null, or equal without case.</summary>
    public static bool Same(string? left, string? right) {
        return left is null || right is null
            ? left is null && right is null
            : string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }
}
