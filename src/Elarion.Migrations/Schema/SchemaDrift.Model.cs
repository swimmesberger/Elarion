namespace Elarion.Migrations;

/// <summary>
/// The drift check of a model (ADR-0192): an EF Core context that still maps tables the plan's scripts create, compared
/// with the schema snapshot, which is the truth about the database. <c>db status</c> and <c>db snapshot</c> run it for every
/// context the application registers; a test calls <c>EntityFrameworkSchemaDrift.Compare</c> of
/// <c>Elarion.Migrations.EntityFrameworkCore</c>, or <see cref="CompareModel(SchemaSnapshot, SchemaSnapshot, string)"/> with a
/// model a describer wrote.
/// </summary>
public static partial class SchemaDrift {
    /// <summary>
    /// The differences between the tables <paramref name="model"/> maps and the same tables in
    /// <paramref name="snapshot"/>: a column one side lacks or spells differently, another type or nullability, another
    /// primary key, a unique key the model declares and the database lacks. A table only one side knows is not compared;
    /// the SQL tier's own tables are in the snapshot alone, and a context of another database knows none of them. The
    /// commands name such tables in notes. Of a table the model maps in part (<see cref="SchemaTable.MappedInPart"/>),
    /// only the columns it maps are compared.
    /// </summary>
    /// <remarks>
    /// Names are matched as ADR-0185 matches the SQL tier's names: exactly, then by the one name that differs only in
    /// case. On PostgreSQL such a match is itself a difference, because EF Core quotes every name and so reads a table or
    /// column that does not exist; SQLite compares names without case. Types are compared without their modifiers (a
    /// length, a precision), which the snapshot does not record.
    /// </remarks>
    /// <param name="snapshot">The schema snapshot: the database's truth.</param>
    /// <param name="model">The tables the model maps, as an <see cref="IModelSchemaDescriber"/> describes them.</param>
    /// <param name="modelName">The model's name in the messages: the context's type name.</param>
    /// <returns>Every difference, empty when the model agrees with the snapshot.</returns>
    public static IReadOnlyList<SchemaDifference> CompareModel(SchemaSnapshot snapshot, SchemaSnapshot model,
        string modelName) {
        return CompareModelWithNotes(snapshot, model, modelName, null);
    }

    /// <summary>
    /// <see cref="CompareModel(SchemaSnapshot, SchemaSnapshot, string)"/>, adding to <paramref name="notes"/> what was not
    /// compared, and to <paramref name="matched"/> the snapshot's tables that were.
    /// </summary>
    internal static IReadOnlyList<SchemaDifference> CompareModelWithNotes(SchemaSnapshot snapshot, SchemaSnapshot model,
        string modelName, List<string>? notes, List<SchemaTable>? matched = null) {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        var differences = new List<SchemaDifference>();
        if (!string.Equals(snapshot.Provider, model.Provider, StringComparison.OrdinalIgnoreCase)) {
            notes?.Add($"{modelName} maps a {model.Provider} database and the snapshot describes a {snapshot.Provider} one; "
                       + "its model is not compared.");
            return differences;
        }

        // PostgreSQL keeps a quoted name's case, and EF Core quotes every name; SQLite ignores case even when quoted.
        var exact = string.Equals(snapshot.Provider, "postgresql", StringComparison.OrdinalIgnoreCase);
        var unknown = new List<string>();
        foreach (var table in model.Tables) {
            var schema = table.Schema ?? model.DefaultSchema ?? snapshot.DefaultSchema;
            var match = FindTable(snapshot.Tables, schema, table.Name, out var tableCaseOnly);
            if (match is null) {
                unknown.Add(Spelled(schema, table.Name));
                continue;
            }

            matched?.Add(match);
            var name = match.QualifiedName;
            if (tableCaseOnly && exact)
                differences.Add(new SchemaDifference(name,
                    $"{modelName} maps the table {Spelled(schema, table.Name)}, which the snapshot spells {name}; EF Core "
                    + "quotes every name, so it reads a table that does not exist."));
            CompareModelTable(match, table, modelName, exact, differences);
        }

        if (notes is not null && unknown.Count > 0)
            notes.Add(unknown.Count == model.Tables.Count
                ? $"None of the {unknown.Count} table(s) {modelName} maps is in the snapshot, so its model is not compared: "
                  + "a context of another database, or of tables the plan does not create."
                : $"{modelName} maps {string.Join(", ", unknown)}, which the snapshot does not describe; not compared.");

        return differences;
    }

    /// <summary>
    /// The snapshot's tables no compared model maps, beside the tables they do: of a stream and a schema that holds a
    /// table in <paramref name="matched"/>. A table elsewhere (another stream's, a schema no model maps) is not the
    /// models' business, and a view is not compared as EF Core maps one.
    /// </summary>
    /// <param name="snapshot">The schema snapshot.</param>
    /// <param name="matched">The snapshot's tables the models were compared with.</param>
    internal static IReadOnlyList<SchemaTable> UnmappedTables(SchemaSnapshot snapshot, IReadOnlyCollection<SchemaTable> matched) {
        var compared = new HashSet<SchemaTable>(matched, ReferenceEqualityComparer.Instance);
        return [
            .. snapshot.Tables.Where(t => t.Kind == SchemaTableKind.Table && !compared.Contains(t)
                                          && matched.Any(m => m.Stream == t.Stream && SchemaNames.Same(m.Schema, t.Schema)))
        ];
    }

    private static void CompareModelTable(SchemaTable expected, SchemaTable model, string modelName, bool exact,
        List<SchemaDifference> differences) {
        var name = expected.QualifiedName;
        var isTable = expected.Kind == SchemaTableKind.Table;
        var matched = new HashSet<SchemaColumn>(ReferenceEqualityComparer.Instance);
        foreach (var column in model.Columns) {
            var other = FindByName(expected.Columns, c => c.Name, column.Name, out var caseOnly);
            if (other is null) {
                differences.Add(new SchemaDifference(name,
                    $"column {name}.{Spelled(null, column.Name)} of {modelName} is missing from the snapshot."));
                continue;
            }

            matched.Add(other);
            if (caseOnly && exact)
                differences.Add(new SchemaDifference(name,
                    $"{modelName} maps the column {name}.{Spelled(null, column.Name)}, which the snapshot spells "
                    + $"{other.Name}; EF Core quotes every name, so it reads a column that does not exist."));
            if (!SameType(other.Type, column.Type))
                differences.Add(new SchemaDifference(name,
                    $"column {name}.{other.Name} has the type {Show(other.Type)} in the snapshot, {Show(column.Type)} in {modelName}."));
            if (isTable && other.Nullable != column.Nullable)
                differences.Add(new SchemaDifference(name,
                    $"column {name}.{other.Name} is {Null(other.Nullable)} in the snapshot, {Null(column.Nullable)} in {modelName}."));
        }

        foreach (var column in expected.Columns)
            if (!model.MappedInPart && !matched.Contains(column))
                differences.Add(new SchemaDifference(name, $"column {name}.{column.Name} is in the snapshot but not in {modelName}."));

        if (!isTable) return;

        if (!SameNames(expected.PrimaryKey, model.PrimaryKey))
            differences.Add(new SchemaDifference(name,
                $"{name} has the primary key {Key(expected.PrimaryKey)} in the snapshot, {Key(model.PrimaryKey)} in {modelName}."));

        // A unique key the model relies on (an alternate key, a unique index) and the database lacks; one the database
        // has beyond the model refuses nothing the model writes, so it is not a difference.
        foreach (var key in model.UniqueKeys)
            if (!expected.UniqueKeys.Any(k => SameNames(k, key)) && !SameNames(expected.PrimaryKey, key))
                differences.Add(new SchemaDifference(name,
                    $"{modelName} has the unique key {Key(key)} on {name}, which the snapshot lacks."));
    }

    /// <summary>The table of that schema and name: exactly, else the one that differs only in case (ADR-0185).</summary>
    private static SchemaTable? FindTable(IReadOnlyList<SchemaTable> tables, string? schema, string name, out bool caseOnly) {
        caseOnly = false;
        var exact = tables.Where(t => t.Schema == schema && t.Name == name).ToList();
        if (exact.Count == 1) return exact[0];

        var folded = tables.Where(t => SchemaNames.Same(t.Schema, schema) && SchemaNames.Same(t.Name, name)).ToList();
        if (folded.Count != 1) return null;

        caseOnly = true;
        return folded[0];
    }

    private static T? FindByName<T>(IReadOnlyList<T> items, Func<T, string> nameOf, string name, out bool caseOnly)
        where T : class {
        caseOnly = false;
        var exact = items.Where(i => nameOf(i) == name).ToList();
        if (exact.Count == 1) return exact[0];

        var folded = items.Where(i => string.Equals(nameOf(i), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (folded.Count != 1) return null;

        caseOnly = true;
        return folded[0];
    }

    /// <summary>Two types without their modifiers (<c>varchar(200)</c> is <c>varchar</c>), compared without case.</summary>
    private static bool SameType(string left, string right) {
        return string.Equals(BaseType(left), BaseType(right), StringComparison.OrdinalIgnoreCase);

        static string BaseType(string type) {
            var builder = new System.Text.StringBuilder(type.Length);
            var depth = 0;
            foreach (var c in type)
                switch (c) {
                    case '(':
                        depth++;
                        break;
                    case ')':
                        depth = Math.Max(0, depth - 1);
                        break;
                    default:
                        if (depth == 0) builder.Append(c);
                        break;
                }

            return string.Join(' ', builder.ToString().Split((char[]) [' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        }
    }

    /// <summary>A name as the model spells it, quoted when it is not a lower-case regular identifier.</summary>
    private static string Spelled(string? schema, string name) {
        return schema is null ? Quoted(name) : Quoted(schema) + "." + Quoted(name);

        static string Quoted(string part) {
            return part.Length > 0 && (char.IsAsciiLetterLower(part[0]) || part[0] == '_')
                                   && part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '$')
                ? part
                : "\"" + part.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }
    }
}
