using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Sql.Generators;

/// <summary>
/// The schema snapshot in the build (ADR-0150): the generator reads <c>elarion-sql-schema.json</c> and the project's
/// migration scripts as additional files, checks every record against its table (the drift check), and writes the
/// properties of a record from the schema. A snapshot older than the scripts switches the drift check off with a
/// warning and never fails the build, because the command that writes it again needs the build.
/// </summary>
public sealed partial class SqlRecordMapperGenerator {
    private const string SnapshotFileName = "elarion-sql-schema.json";
    // The newest format the generator reads; it reads every earlier one (format 2: a view's derived nullability, ADR-0178).
    private const int SnapshotFormat = 2;

    private static readonly DiagnosticDescriptor TableNotInSnapshot = new(
        "ELSQL021",
        "Table is not in the schema snapshot",
        "[SqlRecord] type '{0}' maps the table '{1}', which the schema snapshot does not have; correct the name, "
        + "or write the script that creates it and run 'db snapshot'",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ColumnNotInSnapshot = new(
        "ELSQL022",
        "Column is not in the schema snapshot",
        "Property '{0}.{1}' maps the column '{2}', which '{3}' does not have in the schema snapshot; correct the name "
        + "([SqlColumn]), exclude the property ([SqlIgnore]), or write the script that adds the column and run 'db snapshot'",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ColumnTypeMismatch = new(
        "ELSQL023",
        "Property type does not match the column",
        "Property '{0}.{1}' of type '{2}' maps the column '{3}.{4}' of type '{5}', which does not hold that type",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor NullabilityMismatch = new(
        "ELSQL024",
        "Property nullability does not match the column",
        "Property '{0}.{1}' {2}, and the column '{3}.{4}' {5}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor KeyNotUnique = new(
        "ELSQL025",
        "Key is not a key of the table",
        "The key of '{0}' ({1}) is neither the primary key nor a unique key of '{2}' in the schema snapshot",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor EnumValuesMismatch = new(
        "ELSQL026",
        "Enum names do not match the column",
        "Property '{0}.{1}' stores '{2}' by name in '{3}.{4}', which {5}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor SnapshotStale = new(
        "ELSQL027",
        "The schema snapshot is older than the migration scripts",
        "The schema snapshot '{0}' was written before {1}; the drift check is off until 'db snapshot' writes it again",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor SnapshotUnreadable = new(
        "ELSQL028",
        "The schema snapshot cannot be read",
        "The schema snapshot '{0}' cannot be read ({1}); the drift check is off. Write it again with 'db snapshot'; "
        + "after a merge conflict, take either side first.",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor RecordFromSchemaInvalid = new(
        "ELSQL029",
        "A record from the schema cannot be generated",
        "[SqlRecord] type '{0}' is a record from the schema, and {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor RecordFromSchemaWaiting = new(
        "ELSQL030",
        "A record from the schema waits for the schema snapshot",
        "[SqlRecord] type '{0}' is a record from the schema, and {1}; it has only the properties it declares until "
        + "'db snapshot' writes the snapshot",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    private static readonly Regex MigrationScriptName = new(@"^(?:[VB][0-9][0-9._]*|R)__.+\.sql$", RegexOptions.CultureInvariant);

    private sealed record SchemaInput(SchemaModel? Schema, EquatableArray<DiagnosticInfo> Diagnostics) {
        // Whether the project holds a snapshot file at all, readable or not: a read of another module's read surface then
        // needs the snapshot to check it (ADR-0171).
        public bool Present { get; init; }
    }

    private sealed record SchemaModel(
        string Provider,
        string? DefaultSchema,
        EquatableArray<SchemaTableModel> Tables,
        EquatableArray<SchemaEnumModel> Enums,
        bool Stale) {
        public bool IsPostgreSql => Provider == "postgresql";

        public SchemaTableModel? FindTable(string name) {
            var (schema, table) = SplitName(name);
            schema ??= DefaultSchema;
            return Tables.FirstOrDefault(t => SameName(t.Schema, schema) && SameName(t.Name, table));
        }

        public SchemaEnumModel? FindEnum(string name) {
            var (schema, type) = SplitName(name);
            return Enums.FirstOrDefault(e => SameName(e.Name, type) && (schema is null || SameName(e.Schema, schema)));
        }
    }

    private sealed record SchemaTableModel(
        string? Schema,
        string Name,
        bool IsView,
        EquatableArray<SchemaColumnModel> Columns,
        EquatableArray<string> PrimaryKey,
        // Each unique key as its columns joined by commas.
        EquatableArray<string> UniqueKeys) {
        public string QualifiedName => Schema is null ? Name : Schema + "." + Name;

        public SchemaColumnModel? FindColumn(string name) {
            var (_, column) = SplitName(name);
            return Columns.FirstOrDefault(c => SameName(c.Name, column));
        }

        // The unique constraints and unique indexes by name (ADR-0173); empty in a snapshot written before they were recorded.
        public EquatableArray<SchemaUniqueModel> UniqueConstraints { get; init; } = EquatableArray<SchemaUniqueModel>.Empty;
    }

    /// <summary>A unique constraint or unique index of a table, by name; its columns joined by commas, empty over an expression.</summary>
    private sealed record SchemaUniqueModel(string Name, string Columns, bool Primary, bool Partial);

    private sealed record SchemaColumnModel(
        string Name,
        string Type,
        bool Nullable,
        bool Identity,
        bool Generated,
        string? Comment,
        bool HasValues,
        EquatableArray<string> Values) {
        // Whether the column has a default: an archive table's column of its own may be NOT NULL with one (ADR-0155).
        public bool HasDefault { get; init; }

        // Whether the column's nullability is not known: a view's column 'db snapshot' could not derive (ADR-0178), or any
        // view column of a format 1 snapshot. Nullable is then true, and the nullability check skips the column.
        public bool NullabilityUnknown { get; init; }
    }

    private sealed record SchemaEnumModel(string? Schema, string Name, EquatableArray<string> Labels);

    private sealed record ScriptFile(string Name, string Checksum);

    /// <summary>A property the generator writes for a column of a record from the schema.</summary>
    private sealed record GeneratedPropertyModel(string Name, string TypeFqn, bool Required, bool DefaultBang, string? Comment);

    private static bool IsSnapshotFile(AdditionalText file) {
        return string.Equals(Path.GetFileName(file.Path), SnapshotFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMigrationScript(AdditionalText file) {
        return MigrationScriptName.IsMatch(Path.GetFileName(file.Path));
    }

    private static ScriptFile ReadScript(AdditionalText file, CancellationToken cancellationToken) {
        var text = file.GetText(cancellationToken)?.ToString() ?? "";
        if (text.Length > 0 && text[0] == '﻿') text = text.Substring(1);
        text = text.Replace("\r\n", "\n");
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
        var builder = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return new ScriptFile(Path.GetFileName(file.Path), builder.ToString());
    }

    /// <summary>The snapshot read once: the schema the records are checked against, and the statements it describes.</summary>
    private sealed record SnapshotInput(SchemaInput Schema, StatementsInput Statements);

    private static SnapshotInput ReadSnapshot(
        ImmutableArray<(string Path, string? Text)> files, ImmutableArray<ScriptFile> scripts) {
        var schema = ReadSchema(files, scripts, out var document);
        // A project with a snapshot registers its statements for 'db snapshot' to describe (ADR-0159), unless the snapshot
        // says SQLite, which describes none; an unreadable snapshot still registers them, so that writing it again does.
        var emit = files.Length > 0 && schema.Schema is not { Provider: "sqlite" };
        var check = schema.Schema is { IsPostgreSql: true, Stale: false } && document is not null
                                                                       && document.ContainsKey("statements");
        // A statement that reads another module's read surface must be described by a snapshot that can describe it: an
        // unreadable one, or a current PostgreSQL one; a stale one waits for 'db snapshot', which needs the build.
        var required = files.Length > 0 && schema.Schema is null or { IsPostgreSql: true, Stale: false };
        return new SnapshotInput(schema with { Present = files.Length > 0 },
            new StatementsInput(emit, check, check ? ReadStatements(document!) : EquatableArray<StatementDescriptionModel>.Empty) {
                Required = required,
                Unreadable = files.Length > 0 && schema.Schema is null
            });
    }

    private static SchemaInput ReadSchema(
        ImmutableArray<(string Path, string? Text)> files, ImmutableArray<ScriptFile> scripts,
        out Dictionary<string, object?>? snapshotDocument) {
        snapshotDocument = null;
        if (files.Length == 0) return new SchemaInput(null, EquatableArray<DiagnosticInfo>.Empty);

        var path = files[0].Path;
        var location = new LocationInfo(path, default, default);
        if (files.Length > 1)
            return Unreadable("the project holds " + files.Length + " files named " + SnapshotFileName);

        object? root;
        try {
            root = SnapshotJson.Parse(files[0].Text ?? "");
        }
        catch (FormatException ex) {
            return Unreadable(ex.Message);
        }

        if (root is not Dictionary<string, object?> document) return Unreadable("it is not a JSON object");

        var format = document.TryGetValue("format", out var formatValue) && formatValue is double number ? (int)number : 0;
        if (format is < 1 or > SnapshotFormat)
            return Unreadable("it has format " + format + ", this version of Elarion reads formats 1 to " + SnapshotFormat);

        snapshotDocument = document;
        var provider = Text(document, "provider") ?? "";
        var tables = Objects(document, "tables").Select(table => new SchemaTableModel(
            Text(table, "schema"),
            Text(table, "name") ?? "",
            Text(table, "kind") == "view",
            Objects(table, "columns").Select(column => new SchemaColumnModel(
                Text(column, "name") ?? "",
                Text(column, "type") ?? "",
                Flag(column, "nullable") || UnknownNullability(table, column),
                Flag(column, "identity"),
                Flag(column, "generated"),
                Text(column, "comment"),
                column.TryGetValue("values", out var values) && values is List<object?>,
                Strings(column, "values").ToEquatableArray()) {
                HasDefault = Text(column, "default") is not null,
                NullabilityUnknown = UnknownNullability(table, column)
            }).ToImmutableArray().ToEquatableArray(),
            Strings(table, "primaryKey").ToEquatableArray(),
            (table.TryGetValue("uniqueKeys", out var keys) && keys is List<object?> keyList
                ? keyList.OfType<List<object?>>().Select(key => string.Join(",", key.OfType<string>())).ToImmutableArray()
                : ImmutableArray<string>.Empty).ToEquatableArray()) {
            UniqueConstraints = Objects(table, "uniqueConstraints").Select(constraint => new SchemaUniqueModel(
                Text(constraint, "name") ?? "",
                string.Join(",", Strings(constraint, "columns")),
                Flag(constraint, "primary"),
                Flag(constraint, "partial"))).ToImmutableArray().ToEquatableArray()
        }).ToImmutableArray();
        var enums = Objects(document, "enums").Select(type => new SchemaEnumModel(
            Text(type, "schema"), Text(type, "name") ?? "", Strings(type, "labels").ToEquatableArray())).ToImmutableArray();

        // A script the project holds that the snapshot does not record with the same checksum: added or changed since.
        var recorded = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        foreach (var stream in Objects(document, "streams"))
        foreach (var step in Objects(stream, "steps")) {
            if (Text(step, "kind") != "sql" || Text(step, "name") is not { } name) continue;

            if (!recorded.TryGetValue(name, out var checksums)) recorded[name] = checksums = [];
            checksums.Add(Text(step, "checksum"));
        }

        var stale = scripts
            .Where(script => !recorded.TryGetValue(script.Name, out var checksums) || !checksums.Contains(script.Checksum))
            .Select(script => script.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToList();
        var diagnostics = ImmutableArray<DiagnosticInfo>.Empty;
        if (stale.Count > 0) {
            var named = string.Join(", ", stale.Take(3).Select(static name => "'" + name + "'"))
                        + (stale.Count > 3 ? " and " + (stale.Count - 3) + " more" : "")
                        + (stale.Count == 1 ? " was added or changed" : " were added or changed");
            diagnostics = [DiagnosticInfo.Create(SnapshotStale, location, Path.GetFileName(path), named)];
        }

        return new SchemaInput(
            new SchemaModel(provider, Text(document, "defaultSchema"), tables.ToEquatableArray(), enums.ToEquatableArray(), stale.Count > 0),
            diagnostics.ToEquatableArray());

        // A view's column whose nullability the snapshot does not know: format 1 knew none, format 2 leaves 'nullable' out
        // where 'db snapshot' could not derive it (ADR-0178).
        bool UnknownNullability(Dictionary<string, object?> table, Dictionary<string, object?> column) {
            return Text(table, "kind") == "view" && (format == 1 || !column.ContainsKey("nullable"));
        }

        SchemaInput Unreadable(string reason) {
            return new SchemaInput(null,
                ImmutableArray.Create(DiagnosticInfo.Create(SnapshotUnreadable, location, Path.GetFileName(path), reason)).ToEquatableArray());
        }

        static string? Text(Dictionary<string, object?> element, string name) {
            return element.TryGetValue(name, out var value) ? value as string : null;
        }

        static bool Flag(Dictionary<string, object?> element, string name) {
            return element.TryGetValue(name, out var value) && value is true;
        }

        static IEnumerable<Dictionary<string, object?>> Objects(Dictionary<string, object?> element, string name) {
            return element.TryGetValue(name, out var value) && value is List<object?> list
                ? list.OfType<Dictionary<string, object?>>()
                : [];
        }

        static ImmutableArray<string> Strings(Dictionary<string, object?> element, string name) {
            return element.TryGetValue(name, out var value) && value is List<object?> list
                ? list.OfType<string>().ToImmutableArray()
                : ImmutableArray<string>.Empty;
        }
    }

    /// <summary>
    /// A record with the schema applied: the properties of a record from the schema written, its key, generated
    /// columns and version taken from the table, and every declared column checked against it.
    /// </summary>
    private static SqlRecordModel Complete(SqlRecordModel model, SchemaInput input, SqlProviderKind provider, bool strict) {
        if (!model.Emit) return model;

        var schema = input.Schema;
        // A record over another module's read surface is checked or fails (ADR-0171): an unreadable snapshot, or none for
        // a record from the schema, is ELSQL044. A stale snapshot stays a warning, and a project without a snapshot whose
        // records name their own columns gets ELSQL045 once.
        var notChecked = strict && model.ReadSurface is { } surface && schema is null && (input.Present || model.FromSchema)
            ? DiagnosticInfo.Create(SurfaceRecordNotChecked, model.Location, model.TypeFqn, surface.Relation, surface.Owner,
                input.Present
                    ? "the schema snapshot cannot be read"
                    : "the project has no schema snapshot (" + SnapshotFileName + "); write the application's with 'dotnet run "
                      + "-p:ElarionSqlSnapshotBuild=true -- db snapshot', and point ElarionSqlSchemaSnapshot at it from a library")
            : null;
        if (schema is null && !model.FromSchema)
            return notChecked is null ? model : model with { Diagnostics = model.Diagnostics.Append(notChecked).ToEquatableArray() };

        var diagnostics = model.Diagnostics.ToList();
        var table = schema?.FindTable(model.TableName);
        var columns = model.Columns.ToList();
        var properties = new List<GeneratedPropertyModel>();
        var checking = schema is { Stale: false };

        if (model.FromSchema) {
            if (schema is { Stale: false } && table is null) {
                diagnostics.Add(DiagnosticInfo.Create(TableNotInSnapshot, model.Location, model.TypeFqn, model.TableName));
                return model with { Emit = false, EmitSelfMapping = false, Diagnostics = diagnostics.ToEquatableArray() };
            }

            // No snapshot, an unreadable one, or one older than the script that creates the table: a warning, and the
            // record keeps the properties it declares, so that the build that 'db snapshot' needs succeeds. Over another
            // module's read surface, no readable snapshot is ELSQL044 instead.
            if (schema is null || table is null) {
                diagnostics.Add(notChecked ?? DiagnosticInfo.Create(RecordFromSchemaWaiting, model.Location, model.TypeFqn,
                    schema is null
                        ? "the project has no readable schema snapshot (" + SnapshotFileName + ")"
                        : "the schema snapshot, older than the scripts, has no table '" + model.TableName + "'"));
                return columns.Count == 0
                    ? model with { Emit = false, EmitSelfMapping = false, Diagnostics = diagnostics.ToEquatableArray() }
                    : model with { Diagnostics = diagnostics.ToEquatableArray() };
            }

            // The properties go into a partial of the record; ELSQL010 says what to do.
            if (!model.IsPartial) return model with { Emit = false, EmitSelfMapping = false };

            var reported = diagnostics.Count;
            Generate(model, schema, table, provider, columns, properties, diagnostics);
            if (diagnostics.Count > reported)
                return model with { Emit = false, EmitSelfMapping = false, Diagnostics = diagnostics.ToEquatableArray() };
        }

        if (checking && table is null && (model.TableExplicit || model.HasKey))
            diagnostics.Add(DiagnosticInfo.Create(TableNotInSnapshot, model.Location, model.TypeFqn, model.TableName));

        if (checking && table is not null) Check(model, schema!, table, diagnostics);

        if (checking && table is not null) CheckUnique(model, schema!, table, diagnostics);

        if (table is not null) columns = WithSnapshotTypes(columns, schema!, table, provider);

        if (columns.Count == 0) {
            diagnostics.Add(DiagnosticInfo.Create(NoMappedColumns, model.Location, model.TypeFqn));
            return model with { Emit = false, EmitSelfMapping = false, Diagnostics = diagnostics.ToEquatableArray() };
        }

        var hasKey = model.HasKey || (model.FromSchema && columns.Any(static column => column.IsKey)
                                                       && !model.Columns.Any(static column => column.IsKey));
        return model with {
            Columns = columns.ToEquatableArray(),
            GeneratedProperties = properties.ToEquatableArray(),
            SelectSql = "SELECT " + string.Join(", ", columns.Select(static c => c.ColumnName)) + " FROM " + model.TableName,
            HasKey = hasKey,
            Diagnostics = diagnostics.ToEquatableArray()
        };
    }

    /// <summary>The properties of a record from the schema: one per column the record does not declare or omit.</summary>
    private static void Generate(
        SqlRecordModel model, SchemaModel schema, SchemaTableModel table, SqlProviderKind provider,
        List<ColumnModel> columns, List<GeneratedPropertyModel> properties, List<DiagnosticInfo> diagnostics) {
        var declaredKey = columns.Any(static column => column.IsKey);
        var declaredVersion = columns.Any(static column => column.IsVersion);
        var taken = new HashSet<string>(model.MemberNames, StringComparer.Ordinal) { model.TypeName };
        foreach (var reserved in ReservedMemberNames) taken.Add(reserved);
        taken.Add("InsertCommandText");

        foreach (var column in table.Columns) {
            if (columns.Any(c => SameName(c.ColumnName, column.Name))) continue;
            if (model.Omit.Any(o => SameName(o, column.Name))) continue;

            var mapped = MapSchemaType(schema, column.Type, provider);
            if (mapped is null) {
                diagnostics.Add(DiagnosticInfo.Create(RecordFromSchemaInvalid, model.Location, model.TypeFqn,
                    "the column '" + column.Name + "' has the type '" + column.Type + "', which it does not map; declare "
                    + "the property with the type it holds, or leave the column out (Omit)"));
                continue;
            }

            var name = PropertyName(column.Name);
            if (name.Length == 0 || !taken.Add(name)) {
                diagnostics.Add(DiagnosticInfo.Create(RecordFromSchemaInvalid, model.Location, model.TypeFqn,
                    "the property '" + name + "' for the column '" + column.Name + "' collides with a member; declare the "
                    + "property for the column under another name ([SqlColumn(\"" + column.Name + "\")])"));
                continue;
            }

            var (read, isValueType, element) = mapped.Value;
            var nullable = column.Nullable;
            var generated = column.Identity || column.Generated;
            var version = !declaredVersion && SameName(column.Name, "version") && !nullable && read is "int" or "long";
            var propertyType = read + (nullable ? "?" : "");
            var baseColumn = new ColumnModel(
                name, name, column.Name, ColumnKind.Scalar, read, read, nullable, isValueType, -1, propertyType,
                false, generated, version) {
                Location = model.Location,
                IsDeclaredNullable = nullable,
                NpgsqlDbType = read == "uint" ? "Xid" : null
            };
            columns.Add(element is null
                ? baseColumn
                : baseColumn with {
                    Kind = ColumnKind.Array,
                    Shape = CollectionShape.Array,
                    ElementKind = ColumnKind.Scalar,
                    ElementReadFqn = element,
                    ElementValueFqn = element,
                    NpgsqlDbType = null
                });
            properties.Add(new GeneratedPropertyModel(
                name, propertyType, !nullable && !generated && !version, !nullable && !isValueType && (generated || version),
                column.Comment));
        }

        // The primary key is the key, unless the record declares one.
        if (!declaredKey && table.PrimaryKey.Count > 0) {
            var keyColumns = table.PrimaryKey
                .Select(key => columns.FindIndex(c => SameName(c.ColumnName, key)))
                .ToList();
            if (keyColumns.All(index => index >= 0 && columns[index] is { IsNullable: false, Kind: not (ColumnKind.Json or ColumnKind.Array) }))
                foreach (var index in keyColumns)
                    columns[index] = columns[index] with { IsKey = true };
        }

        // A version needs a key.
        if (!columns.Any(static column => column.IsKey))
            for (var i = 0; i < columns.Count; i++)
                if (columns[i].IsVersion && !model.Columns.Any(c => c.ColumnName == columns[i].ColumnName))
                    columns[i] = columns[i] with { IsVersion = false };
    }

    /// <summary>The drift check of one record against its table (ADR-0150).</summary>
    private static void Check(SqlRecordModel model, SchemaModel schema, SchemaTableModel table, List<DiagnosticInfo> diagnostics) {
        foreach (var column in model.Columns) {
            var label = column.MemberName is null ? column.PropertyName : column.PropertyName + "." + column.MemberName;
            var target = table.FindColumn(column.ColumnName);
            if (target is null) {
                diagnostics.Add(DiagnosticInfo.Create(ColumnNotInSnapshot, column.Location, model.TypeFqn, label,
                    column.ColumnName, table.QualifiedName));
                continue;
            }

            if (!Holds(schema, column, target.Type))
                diagnostics.Add(DiagnosticInfo.Create(ColumnTypeMismatch, column.Location, model.TypeFqn, label,
                    Show(column), table.QualifiedName, target.Name, target.Type.Length == 0 ? "(none)" : target.Type));

            // A view's column is checked one way only, and only where 'db snapshot' derived its nullability (ADR-0178): a
            // non-null property over a column that can be NULL fails on read; a nullable property over a column the view
            // proves non-null reads correctly, and a view is not written.
            if (table.IsView) {
                if (!column.IsNullable && target.Nullable && !target.NullabilityUnknown)
                    diagnostics.Add(DiagnosticInfo.Create(NullabilityMismatch, column.Location, model.TypeFqn, label,
                        "is not nullable", table.QualifiedName, target.Name, "can be NULL; make the property nullable"));
            }
            else {
                var inKey = table.PrimaryKey.Any(key => SameName(key, target.Name));
                // A column of a nullable value object holds NULL whenever the value object is null (spec 0017).
                if (!column.IsNullable && !column.GroupIsNullable && target.Nullable && !inKey && !target.Identity)
                    diagnostics.Add(DiagnosticInfo.Create(NullabilityMismatch, column.Location, model.TypeFqn, label,
                        "is not nullable", table.QualifiedName, target.Name, "allows NULL; make the property nullable"));
                else if (column.IsDeclaredNullable && !target.Nullable && !column.IsGenerated && !column.IsKey
                         && !target.Identity && !target.Generated)
                    diagnostics.Add(DiagnosticInfo.Create(NullabilityMismatch, column.Location, model.TypeFqn, label,
                        "is nullable", table.QualifiedName, target.Name,
                        "is NOT NULL; make the property non-nullable, or mark it [SqlGenerated] if the database fills it"));
            }

            if (column.Kind == ColumnKind.EnumText
                && model.TextEnums.FirstOrDefault(e => e.TypeFqn == column.ValueTypeFqn) is { } textEnum) {
                IReadOnlyList<string>? allowed = target.HasValues ? target.Values : null;
                var source = "allows";
                if (schema.IsPostgreSql && schema.FindEnum(target.Type) is { } databaseEnum) {
                    allowed = databaseEnum.Labels;
                    source = "has the labels";
                }

                if (allowed is not null) {
                    var refused = textEnum.WrittenNames.Where(name => !allowed.Contains(name)).ToList();
                    var unread = allowed.Where(value => !textEnum.Names.Contains(value)).ToList();
                    if (refused.Count > 0 || unread.Count > 0)
                        diagnostics.Add(DiagnosticInfo.Create(EnumValuesMismatch, column.Location, model.TypeFqn, label,
                            column.ValueTypeFqn.Replace("global::", ""), table.QualifiedName, target.Name,
                            source + " (" + string.Join(", ", allowed) + ")"
                            + (refused.Count > 0 ? "; it refuses " + string.Join(", ", refused) : "")
                            + (unread.Count > 0 ? "; the enum cannot read " + string.Join(", ", unread) : "")));
                }
            }
        }

        var key = model.Columns.Where(static column => column.IsKey).Select(static column => column.ColumnName).ToList();
        if (key.Count > 0 && !table.IsView) {
            var keys = new List<IEnumerable<string>> { table.PrimaryKey };
            keys.AddRange(table.UniqueKeys.Select(static unique => unique.Split(',')));
            if (!keys.Any(candidate => SameSet(candidate.ToList(), key)))
                diagnostics.Add(DiagnosticInfo.Create(KeyNotUnique, model.Location, model.TypeFqn,
                    string.Join(", ", key), table.QualifiedName));
        }

        static string Show(ColumnModel column) {
            var type = column.PropertyTypeFqn.Length > 0 ? column.PropertyTypeFqn : column.ValueTypeFqn;
            return type.Replace("global::", "");
        }

        static bool SameSet(List<string> left, List<string> right) {
            return left.Count == right.Count && left.All(name => right.Any(other => SameName(name, other)));
        }
    }

    /// <summary>Whether a column of <paramref name="type"/> holds what the property reads and writes.</summary>
    private static bool Holds(SchemaModel schema, ColumnModel column, string type) {
        if (column.DataTypeName is { } dataTypeName) {
            var (_, name) = SplitName(dataTypeName.EndsWith("[]", StringComparison.Ordinal)
                ? "_" + dataTypeName.Substring(0, dataTypeName.Length - 2)
                : dataTypeName);
            return SameName(name, type) || SameName(name.TrimStart('_'), type.TrimStart('_'));
        }

        if (schema.IsPostgreSql) {
            return column.Kind switch {
                ColumnKind.Json => type is "json" or "jsonb" or "text" or "varchar",
                // An enum type takes the name only as a parameter of that type: [SqlColumn(TypeName = "…")] (above).
                ColumnKind.EnumText => IsPostgreSqlText(type),
                ColumnKind.Array => type.StartsWith("_", StringComparison.Ordinal)
                                    && (column.ElementKind == ColumnKind.EnumText
                                        ? IsPostgreSqlText(type.Substring(1))
                                        : PostgreSqlHolds(column.ElementReadFqn ?? "", type.Substring(1))),
                _ => PostgreSqlHolds(column.ReadTypeFqn, type)
            };
        }

        var affinity = SqliteAffinity(type);
        if (affinity is null) return true;

        var read = column.Kind switch {
            ColumnKind.Json or ColumnKind.EnumText => "string",
            ColumnKind.Array => "",
            _ => column.ReadTypeFqn
        };
        return read switch {
            "bool" or "byte" or "short" or "int" or "long" or "uint" => affinity is "INTEGER" or "NUMERIC",
            "float" or "double" => affinity is "REAL" or "NUMERIC" or "INTEGER",
            "byte[]" => affinity is "BLOB",
            "string" or "char" or "global::System.Guid" or "global::System.DateTime" or "global::System.DateTimeOffset"
                or "global::System.DateOnly" or "global::System.TimeOnly" or "global::System.TimeSpan"
                => affinity is "TEXT" or "NUMERIC" || (read == "global::System.Guid" && affinity == "BLOB"),
            "decimal" => affinity is "TEXT" or "NUMERIC",
            _ => true
        };
    }

    private static bool IsPostgreSqlText(string type) {
        return type is "text" or "varchar" or "bpchar" or "citext" or "name";
    }

    private static bool PostgreSqlHolds(string read, string type) {
        return read switch {
            "string" => IsPostgreSqlText(type) || type is "json" or "jsonb" or "xml",
            "bool" => type == "bool",
            "byte" or "short" => type == "int2",
            "int" => type is "int4" or "int2",
            "long" => type is "int8" or "int4" or "int2",
            "uint" => type is "xid" or "oid",
            "float" => type == "float4",
            "double" => type is "float8" or "float4",
            "decimal" => type is "numeric" or "money",
            "char" => type is "bpchar" or "char" or "text",
            "global::System.DateTime" => type is "timestamp" or "timestamptz" or "date",
            "global::System.DateTimeOffset" => type == "timestamptz",
            "global::System.DateOnly" => type == "date",
            "global::System.TimeOnly" => type == "time",
            "global::System.TimeSpan" => type is "interval" or "time",
            "global::System.Guid" => type == "uuid",
            "byte[]" => type == "bytea",
            _ => true
        };
    }

    /// <summary>SQLite's affinity of a declared type (its rules in order); null for none declared.</summary>
    private static string? SqliteAffinity(string type) {
        if (type.Length == 0) return null;

        var upper = type.ToUpperInvariant();
        if (upper.Contains("INT")) return "INTEGER";
        if (upper.Contains("CHAR") || upper.Contains("CLOB") || upper.Contains("TEXT")) return "TEXT";
        if (upper.Contains("BLOB")) return "BLOB";
        if (upper.Contains("REAL") || upper.Contains("FLOA") || upper.Contains("DOUB")) return "REAL";
        return "NUMERIC";
    }

    /// <summary>
    /// The C# type of a generated property for a column type: what it reads, whether it is a value type, and for a
    /// PostgreSQL array its element. Null when the column type has no obvious one (JSON, an enum type, a range).
    /// </summary>
    private static (string Read, bool IsValueType, string? Element)? MapSchemaType(SchemaModel schema, string type,
        SqlProviderKind provider) {
        if (schema.IsPostgreSql) {
            if (type.StartsWith("_", StringComparison.Ordinal)) {
                if (provider != SqlProviderKind.Npgsql) return null;

                var element = PostgreSqlScalar(type.Substring(1));
                return element is null || element.Value.Read is "byte[]" or "char" or "uint"
                    ? null
                    : (element.Value.Read + "[]", false, element.Value.Read);
            }

            return PostgreSqlScalar(type) is { } scalar ? (scalar.Read, scalar.IsValueType, null) : null;
        }

        var upper = type.ToUpperInvariant();
        var paren = upper.IndexOf('(');
        if (paren >= 0) upper = upper.Substring(0, paren).Trim();

        (string, bool)? sqlite = upper switch {
            "BOOLEAN" or "BOOL" => ("bool", true),
            "DATE" => ("global::System.DateOnly", true),
            "TIME" => ("global::System.TimeOnly", true),
            "DATETIME" or "TIMESTAMP" => ("global::System.DateTimeOffset", true),
            "UUID" or "GUID" => ("global::System.Guid", true),
            "DECIMAL" or "NUMERIC" or "NUMBER" or "MONEY" => ("decimal", true),
            _ when upper.Contains("INT") => ("long", true),
            _ when upper.Contains("CHAR") || upper.Contains("CLOB") || upper.Contains("TEXT") => ("string", false),
            _ when upper == "BLOB" => ("byte[]", false),
            _ when upper.Contains("REAL") || upper.Contains("FLOA") || upper.Contains("DOUB") => ("double", true),
            _ => null
        };
        return sqlite is { } value ? (value.Item1, value.Item2, null) : null;
    }

    private static (string Read, bool IsValueType)? PostgreSqlScalar(string type) {
        return type switch {
            "bool" => ("bool", true),
            "int2" => ("short", true),
            "int4" => ("int", true),
            "int8" => ("long", true),
            "float4" => ("float", true),
            "float8" => ("double", true),
            "numeric" => ("decimal", true),
            "text" or "varchar" or "bpchar" or "citext" or "name" => ("string", false),
            "char" => ("char", true),
            "uuid" => ("global::System.Guid", true),
            "timestamptz" => ("global::System.DateTimeOffset", true),
            "timestamp" => ("global::System.DateTime", true),
            "date" => ("global::System.DateOnly", true),
            "time" => ("global::System.TimeOnly", true),
            "interval" => ("global::System.TimeSpan", true),
            "bytea" => ("byte[]", false),
            "xid" => ("uint", true),
            _ => null
        };
    }

    /// <summary>snake_case or any other column name → PascalCase: <c>device_id</c> → <c>DeviceId</c>.</summary>
    private static string PropertyName(string column) {
        var builder = new StringBuilder(column.Length);
        var upper = true;
        foreach (var c in column) {
            if (!char.IsLetterOrDigit(c)) {
                upper = true;
                continue;
            }

            builder.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }

        if (builder.Length > 0 && char.IsDigit(builder[0])) builder.Insert(0, '_');
        return builder.ToString();
    }

    private static (string? Schema, string Name) SplitName(string name) {
        var parts = new List<string>();
        var current = new StringBuilder();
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
        return parts.Count >= 2 ? (parts[parts.Count - 2].Trim(), parts[parts.Count - 1].Trim()) : (null, parts[0].Trim());
    }

    private static bool SameName(string? left, string? right) {
        return left is null || right is null
            ? left is null && right is null
            : string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The properties of a record from the schema, in a partial of the record.</summary>
    private static void EmitSchemaProperties(SourceProductionContext context, SqlRecordModel model) {
        var builder = new StringBuilder();
        builder.AppendLine("// <auto-generated/>");
        builder.AppendLine("#nullable enable");
        builder.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        builder.AppendLine();
        if (model.Namespace.Length > 0) {
            builder.Append("namespace ").Append(model.Namespace).AppendLine(";");
            builder.AppendLine();
        }

        builder.Append("partial ").Append(model.TypeKeyword).Append(' ').Append(model.TypeName).AppendLine(" {");
        var first = true;
        foreach (var property in model.GeneratedProperties) {
            if (!first) builder.AppendLine();
            first = false;
            if (property.Comment is { Length: > 0 } comment) {
                builder.AppendLine("    /// <summary>");
                foreach (var line in comment.Replace("\r\n", "\n").Split('\n'))
                    builder.Append("    /// ").AppendLine(Xml(line));
                builder.AppendLine("    /// </summary>");
            }

            builder.Append("    public ").Append(property.Required ? "required " : "").Append(property.TypeFqn)
                .Append(' ').Append(property.Name).Append(" { get; init; }")
                .AppendLine(property.DefaultBang ? " = default!;" : "");
        }

        builder.AppendLine("}");
        context.AddSource($"{model.HintName}.SqlSchema.g.cs", SourceText.From(builder.ToString(), Encoding.UTF8));

        static string Xml(string text) {
            return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }
    }

    /// <summary>A reader of the snapshot's JSON: objects, arrays, strings, numbers, booleans and null, nothing more.</summary>
    private sealed class SnapshotJson {
        private readonly string _text;
        private int _position;

        private SnapshotJson(string text) {
            _text = text;
        }

        public static object? Parse(string text) {
            var reader = new SnapshotJson(text);
            var value = reader.Value();
            reader.Whitespace();
            if (reader._position != text.Length) throw reader.Error("text after the end of the document");

            return value;
        }

        private object? Value() {
            Whitespace();
            if (_position >= _text.Length) throw Error("the document ends early");

            var c = _text[_position];
            switch (c) {
                case '{':
                    return Object();
                case '[':
                    return Array();
                case '"':
                    return String();
                case 't':
                    Literal("true");
                    return true;
                case 'f':
                    Literal("false");
                    return false;
                case 'n':
                    Literal("null");
                    return null;
                default:
                    if (c == '-' || char.IsDigit(c)) return Number();

                    throw Error("unexpected '" + c + "'");
            }
        }

        private Dictionary<string, object?> Object() {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            _position++;
            Whitespace();
            if (Peek() == '}') {
                _position++;
                return result;
            }

            while (true) {
                Whitespace();
                if (Peek() != '"') throw Error("expected a property name");

                var name = String();
                Whitespace();
                Expect(':');
                result[name] = Value();
                Whitespace();
                if (Peek() == ',') {
                    _position++;
                    continue;
                }

                Expect('}');
                return result;
            }
        }

        private List<object?> Array() {
            var result = new List<object?>();
            _position++;
            Whitespace();
            if (Peek() == ']') {
                _position++;
                return result;
            }

            while (true) {
                result.Add(Value());
                Whitespace();
                if (Peek() == ',') {
                    _position++;
                    continue;
                }

                Expect(']');
                return result;
            }
        }

        private string String() {
            _position++;
            var builder = new StringBuilder();
            while (true) {
                if (_position >= _text.Length) throw Error("a string does not end");

                var c = _text[_position++];
                if (c == '"') return builder.ToString();

                if (c != '\\') {
                    builder.Append(c);
                    continue;
                }

                if (_position >= _text.Length) throw Error("a string does not end");

                var escape = _text[_position++];
                switch (escape) {
                    case '"': builder.Append('"'); break;
                    case '\\': builder.Append('\\'); break;
                    case '/': builder.Append('/'); break;
                    case 'b': builder.Append('\b'); break;
                    case 'f': builder.Append('\f'); break;
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case 'u':
                        if (_position + 4 > _text.Length
                            || !int.TryParse(_text.Substring(_position, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                            throw Error("a \\u escape is malformed");
                        builder.Append((char)code);
                        _position += 4;
                        break;
                    default:
                        throw Error("unknown escape '\\" + escape + "'");
                }
            }
        }

        private double Number() {
            var start = _position;
            while (_position < _text.Length && "+-0123456789.eE".IndexOf(_text[_position]) >= 0) _position++;
            if (!double.TryParse(_text.Substring(start, _position - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw Error("a number is malformed");

            return value;
        }

        private void Literal(string literal) {
            if (string.CompareOrdinal(_text, _position, literal, 0, literal.Length) != 0) throw Error("unexpected text");

            _position += literal.Length;
        }

        private void Expect(char c) {
            if (Peek() != c) throw Error("expected '" + c + "'");

            _position++;
        }

        private char Peek() => _position < _text.Length ? _text[_position] : '\0';

        public void Whitespace() {
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position])) _position++;
        }

        private FormatException Error(string reason) {
            var line = 1;
            for (var i = 0; i < _position && i < _text.Length; i++)
                if (_text[i] == '\n')
                    line++;

            return new FormatException("invalid JSON at line " + line + ": " + reason);
        }
    }
}
