using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Elarion.Migrations;

/// <summary>
/// The file layout of a <see cref="SchemaSnapshot"/>, written and read without reflection. A member that holds its
/// default (no comment, not an identity, an empty list) is left out, so that the file stays short and a change to
/// the schema is a small diff. A view's column whose nullability is not known has no <c>nullable</c> member (format 2,
/// ADR-0178); format 1, which knew no view column's nullability, is still read. The SQL generator reads the same layout
/// with a reader of its own.
/// </summary>
internal static class SchemaSnapshotJson {
    private static readonly JsonWriterOptions WriterOptions = new() {
        Indented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Write(SchemaSnapshot snapshot) {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions)) {
            writer.WriteStartObject();
            writer.WriteNumber("format", SchemaSnapshot.CurrentFormat);
            writer.WriteString("provider", snapshot.Provider);
            if (snapshot.DefaultSchema is not null) writer.WriteString("defaultSchema", snapshot.DefaultSchema);

            writer.WriteStartArray("streams");
            foreach (var stream1 in snapshot.Streams) {
                writer.WriteStartObject();
                if (stream1.Name is null) writer.WriteNull("name");
                else writer.WriteString("name", stream1.Name);

                if (stream1.Schema is not null) writer.WriteString("schema", stream1.Schema);
                writer.WriteString("history", stream1.HistoryTable);
                writer.WriteStartArray("steps");
                foreach (var step in stream1.Steps) {
                    writer.WriteStartObject();
                    writer.WriteString("kind", step.Kind);
                    if (step.Version is not null) writer.WriteString("version", step.Version);
                    writer.WriteString("name", step.Name);
                    if (step.Checksum is not null) writer.WriteString("checksum", step.Checksum);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("tables");
            foreach (var table in snapshot.Tables) {
                writer.WriteStartObject();
                if (table.Schema is not null) writer.WriteString("schema", table.Schema);
                writer.WriteString("name", table.Name);
                if (table.Kind == SchemaTableKind.View) writer.WriteString("kind", "view");
                if (table.Stream is not null) writer.WriteString("stream", table.Stream);
                if (table.Comment is not null) writer.WriteString("comment", table.Comment);

                writer.WriteStartArray("columns");
                foreach (var column in table.Columns) {
                    writer.WriteStartObject();
                    writer.WriteString("name", column.Name);
                    writer.WriteString("type", column.Type);
                    if (!column.NullabilityUnknown || table.Kind == SchemaTableKind.Table)
                        writer.WriteBoolean("nullable", column.Nullable);
                    if (column.Default is not null) writer.WriteString("default", column.Default);
                    if (column.Identity) writer.WriteBoolean("identity", true);
                    if (column.Generated) writer.WriteBoolean("generated", true);
                    if (column.Comment is not null) writer.WriteString("comment", column.Comment);
                    if (column.Values is not null) WriteStrings(writer, "values", column.Values);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                if (table.PrimaryKey.Count > 0) WriteStrings(writer, "primaryKey", table.PrimaryKey);
                if (table.UniqueKeys.Count > 0) {
                    writer.WriteStartArray("uniqueKeys");
                    foreach (var key in table.UniqueKeys) {
                        writer.WriteStartArray();
                        foreach (var name in key) writer.WriteStringValue(name);
                        writer.WriteEndArray();
                    }

                    writer.WriteEndArray();
                }

                if (table.UniqueConstraints.Count > 0) {
                    writer.WriteStartArray("uniqueConstraints");
                    foreach (var constraint in table.UniqueConstraints) {
                        writer.WriteStartObject();
                        writer.WriteString("name", constraint.Name);
                        if (constraint.Columns.Count > 0) WriteStrings(writer, "columns", constraint.Columns);
                        if (constraint.Primary) writer.WriteBoolean("primary", true);
                        if (constraint.Partial) writer.WriteBoolean("partial", true);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            if (snapshot.Enums.Count > 0) {
                writer.WriteStartArray("enums");
                foreach (var type in snapshot.Enums) {
                    writer.WriteStartObject();
                    if (type.Schema is not null) writer.WriteString("schema", type.Schema);
                    writer.WriteString("name", type.Name);
                    WriteStrings(writer, "labels", type.Labels);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (snapshot.Statements is not null) {
                writer.WriteStartArray("statements");
                foreach (var statement in snapshot.Statements) {
                    writer.WriteStartObject();
                    writer.WriteString("text", statement.Text);
                    if (statement.Parameters.Count > 0) WriteStrings(writer, "parameters", statement.Parameters);
                    if (statement.Columns.Count > 0) {
                        writer.WriteStartArray("columns");
                        foreach (var column in statement.Columns) {
                            writer.WriteStartObject();
                            writer.WriteString("name", column.Name);
                            writer.WriteString("type", column.Type);
                            if (column.Nullable is { } nullable) writer.WriteBoolean("nullable", nullable);
                            if (column.Table is not null) writer.WriteString("table", column.Table);
                            if (column.Column is not null) writer.WriteString("column", column.Column);
                            writer.WriteEndObject();
                        }

                        writer.WriteEndArray();
                    }

                    if (statement.Error is { } error) {
                        writer.WriteStartObject("error");
                        writer.WriteString("code", error.Code);
                        writer.WriteString("message", error.Message);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, IEnumerable<string> values) {
        writer.WriteStartArray(name);
        foreach (var value in values) writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    public static SchemaSnapshot Read(string json) {
        JsonDocument document;
        try {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex) {
            throw new FormatException($"The schema snapshot is not valid JSON: {ex.Message}", ex);
        }

        using (document) {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("The schema snapshot is not a JSON object.");

            var format = root.TryGetProperty("format", out var formatElement) && formatElement.TryGetInt32(out var f) ? f : 0;
            if (format is < 1 or > SchemaSnapshot.CurrentFormat)
                throw new FormatException(
                    $"The schema snapshot has format {format}; this version of Elarion reads formats 1 to {SchemaSnapshot.CurrentFormat}. Write it again with 'db snapshot'.");

            return new SchemaSnapshot {
                Provider = RequiredString(root, "provider"),
                DefaultSchema = OptionalString(root, "defaultSchema"),
                Streams = Array(root, "streams").Select(stream => new SchemaSnapshotStream {
                    Name = OptionalString(stream, "name"),
                    Schema = OptionalString(stream, "schema"),
                    HistoryTable = RequiredString(stream, "history"),
                    Steps = Array(stream, "steps").Select(step => new SchemaSnapshotStep(
                        RequiredString(step, "kind"),
                        OptionalString(step, "version"),
                        RequiredString(step, "name"),
                        OptionalString(step, "checksum"))).ToList()
                }).ToList(),
                Tables = Array(root, "tables").Select(table => new SchemaTable {
                    Schema = OptionalString(table, "schema"),
                    Name = RequiredString(table, "name"),
                    Kind = OptionalString(table, "kind") == "view" ? SchemaTableKind.View : SchemaTableKind.Table,
                    Stream = OptionalString(table, "stream"),
                    Comment = OptionalString(table, "comment"),
                    Columns = Array(table, "columns").Select(column => {
                        // A view's column: format 1 knew no nullability of it; format 2 leaves 'nullable' out when it is not known.
                        var unknown = OptionalString(table, "kind") == "view"
                                      && (format == 1 || !column.TryGetProperty("nullable", out _));
                        return new SchemaColumn {
                            Name = RequiredString(column, "name"),
                            Type = RequiredString(column, "type"),
                            Nullable = unknown || Boolean(column, "nullable"),
                            NullabilityUnknown = unknown,
                            Default = OptionalString(column, "default"),
                            Identity = Boolean(column, "identity"),
                            Generated = Boolean(column, "generated"),
                            Comment = OptionalString(column, "comment"),
                            Values = column.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array
                                ? Strings(values)
                                : null
                        };
                    }).ToList(),
                    PrimaryKey = table.TryGetProperty("primaryKey", out var key) && key.ValueKind == JsonValueKind.Array
                        ? Strings(key)
                        : [],
                    UniqueKeys = Array(table, "uniqueKeys").Select(Strings).ToList<IReadOnlyList<string>>(),
                    UniqueConstraints = Array(table, "uniqueConstraints").Select(constraint => new SchemaUniqueConstraint {
                        Name = RequiredString(constraint, "name"),
                        Columns = constraint.TryGetProperty("columns", out var columns) && columns.ValueKind == JsonValueKind.Array
                            ? Strings(columns)
                            : [],
                        Primary = Boolean(constraint, "primary"),
                        Partial = Boolean(constraint, "partial")
                    }).ToList()
                }).ToList(),
                Enums = Array(root, "enums").Select(type => new SchemaEnum {
                    Schema = OptionalString(type, "schema"),
                    Name = RequiredString(type, "name"),
                    Labels = type.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                        ? Strings(labels)
                        : []
                }).ToList(),
                Statements = root.TryGetProperty("statements", out var statements) && statements.ValueKind == JsonValueKind.Array
                    ? statements.EnumerateArray().Select(statement => new SchemaStatement {
                        Text = RequiredString(statement, "text"),
                        Parameters = statement.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Array
                            ? Strings(parameters)
                            : [],
                        Columns = Array(statement, "columns").Select(column => new SchemaStatementColumn {
                            Name = RequiredString(column, "name"),
                            Type = RequiredString(column, "type"),
                            Nullable = column.TryGetProperty("nullable", out var nullable)
                                       && nullable.ValueKind is JsonValueKind.True or JsonValueKind.False
                                ? nullable.ValueKind == JsonValueKind.True
                                : null,
                            Table = OptionalString(column, "table"),
                            Column = OptionalString(column, "column")
                        }).ToList(),
                        Error = statement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                            ? new SchemaStatementError(RequiredString(error, "code"), RequiredString(error, "message"))
                            : null
                    }).ToList()
                    : null
            };
        }
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) {
        return element.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().ToList()
            : [];
    }

    private static List<string> Strings(JsonElement array) {
        return array.EnumerateArray().Select(item => item.GetString() ?? "").ToList();
    }

    private static string RequiredString(JsonElement element, string name) {
        return OptionalString(element, name)
               ?? throw new FormatException($"The schema snapshot lacks '{name}' where it is required.");
    }

    private static string? OptionalString(JsonElement element, string name) {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool Boolean(JsonElement element, string name) {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }
}
