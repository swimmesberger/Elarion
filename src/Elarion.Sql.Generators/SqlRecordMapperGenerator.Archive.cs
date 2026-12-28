using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Sql.Generators;

// The archive table of a record with [SqlArchive] (ADR-0155): the statement texts on the mapper, the explicit
// ISqlArchivableRecord implementation, the archive statements on ISqlStatementSession, the {Type}Archived record that reads the
// archive, and the drift check of the archive table against its live table in the schema snapshot.
public sealed partial class SqlRecordMapperGenerator {
    private const string ArchivedAtColumn = "archived_at";
    private const string ArchivedByColumn = "archived_by";

    // PostgreSQL's system columns: a record may map one (xmin as its version), and no table can have one of its own,
    // so a move does not copy them. A read of the archive selects them all the same, from the archive's own row.
    private static readonly string[] SystemColumns = ["xmin", "xmax", "cmin", "cmax", "ctid", "tableoid"];

    private static readonly DiagnosticDescriptor ArchiveInvalid = new(
        "ELSQL031",
        "Invalid [SqlArchive]",
        "[SqlArchive] on '{0}' is not allowed: {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ArchiveTableNotInSnapshot = new(
        "ELSQL032",
        "Archive table is not in the schema snapshot",
        "The archive table '{1}' of '{0}' is not in the schema snapshot; write the script that creates it (on PostgreSQL "
        + "'CREATE TABLE {1} (LIKE {2}, archived_at timestamptz NOT NULL, archived_by text NULL)') and run 'db snapshot'",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ArchiveTableMismatch = new(
        "ELSQL033",
        "Archive table does not match its live table",
        "The archive table '{1}' of '{0}' {2}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ArchiveLosesColumn = new(
        "ELSQL034",
        "Archiving would lose a column",
        "'{0}' has an archive and does not map the column '{1}' of '{2}', which archiving would lose; map it, or leave it "
        + "out with Omit on a record from the schema",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    /// <summary>The archive table and the retention of a type's <c>[SqlArchive]</c>; no table without one.</summary>
    private static (string? Table, int RetentionDays) ReadArchive(INamedTypeSymbol type, string table) {
        foreach (var attribute in type.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != SqlArchiveAttributeName) continue;

            var archiveTable = attribute.ConstructorArguments.Length > 0
                ? attribute.ConstructorArguments[0].Value as string
                : null;
            var retentionDays = 0;
            foreach (var argument in attribute.NamedArguments)
                if (argument.Key == "RetentionDays" && argument.Value.Value is int days)
                    retentionDays = days;

            return (SqlNames.Relation(archiveTable ?? ArchiveTableOf(table)), retentionDays);
        }

        return (null, 0);
    }

    /// <summary><c>orders</c> → <c>orders_archive</c>, <c>sales.orders</c> → <c>sales.orders_archive</c>, a quoted name inside its quotes.</summary>
    private static string ArchiveTableOf(string table) {
        return table.Length > 1 && table[table.Length - 1] == '"'
            ? table.Substring(0, table.Length - 1) + "_archive\""
            : table + "_archive";
    }

    /// <summary>
    /// A record's archive once its columns are final: the rules of <c>[SqlArchive]</c> (ELSQL031), and with a current
    /// snapshot the archive table against its live table (ELSQL032, ELSQL033) and the live columns the record does not
    /// move (ELSQL034).
    /// </summary>
    private static SqlRecordModel CompleteArchive(SqlRecordModel model, SchemaInput input) {
        if (model.ArchiveTable is not { } archiveTable || !model.Emit) return model;

        var reasons = new List<string>();
        if (!model.Columns.Any(static column => column.IsKey))
            reasons.Add("the record has no [SqlKey]; a row is archived and restored by its key");

        foreach (var column in model.Columns)
            if (SameName(column.ColumnName, ArchivedAtColumn) || SameName(column.ColumnName, ArchivedByColumn))
                reasons.Add("the record maps the column '" + column.ColumnName + "', which the archive table adds");

        if (SameName(archiveTable, model.TableName)) reasons.Add("the archive table is the record's own table");
        if (model.ArchiveRetentionDays < 0) reasons.Add("RetentionDays is negative");

        var diagnostics = model.Diagnostics.ToList();
        foreach (var reason in reasons)
            diagnostics.Add(DiagnosticInfo.Create(ArchiveInvalid, model.Location, model.TypeFqn, reason));

        // A key or a partial the record lacks is reported where it is declared; the archive needs both.
        if (reasons.Count > 0 || !model.HasKey || !model.EmitSelfMapping)
            return model with { ArchiveTable = null, Diagnostics = diagnostics.ToEquatableArray() };

        if (input.Schema is { Stale: false } schema && schema.FindTable(model.TableName) is { IsView: false } live) {
            CheckArchive(model, schema, live, archiveTable, diagnostics);
            // The archive table in the snapshot's spelling, as the live table is (ADR-0185).
            if (schema.FindTable(archiveTable) is { } archive) archiveTable = SpelledAs(archiveTable, archive);
        }

        return model with { ArchiveTable = archiveTable, Diagnostics = diagnostics.ToEquatableArray() };
    }

    /// <summary>The drift check of an archive table (ADR-0155): the pair of tables, and what the record moves.</summary>
    private static void CheckArchive(
        SqlRecordModel model, SchemaModel schema, SchemaTableModel live, string archiveTable,
        List<DiagnosticInfo> diagnostics) {
        var archive = schema.FindTable(archiveTable);
        if (archive is null) {
            diagnostics.Add(DiagnosticInfo.Create(ArchiveTableNotInSnapshot, model.Location, model.TypeFqn,
                archiveTable, model.TableName));
        }
        else {
            var name = archive.QualifiedName;
            if (archive.IsView) Mismatch("is a view; an archive is a table");

            foreach (var column in live.Columns) {
                var copy = archive.FindColumn(column.Name);
                if (copy is null) {
                    Mismatch("has no column '" + column.Name + "', which '" + live.QualifiedName + "' has");
                    continue;
                }

                if (!SameName(copy.Type, column.Type))
                    Mismatch("has the column '" + column.Name + "' of type '" + copy.Type + "', and '" + live.QualifiedName
                             + "' has it of type '" + column.Type + "'");

                // A key column never changes nullability later, and SQLite reports a key column of a type other than
                // INTEGER as nullable; any other column has to match, so that an archived row can be read and restored.
                var inKey = live.PrimaryKey.Any(key => SameName(key, column.Name));
                if (!inKey && copy.Nullable != column.Nullable)
                    Mismatch("has the column '" + column.Name + "' " + (copy.Nullable ? "nullable" : "NOT NULL")
                             + ", and '" + live.QualifiedName + "' has it " + (column.Nullable ? "nullable" : "NOT NULL"));
                else if (inKey && !copy.Nullable && column.Nullable)
                    Mismatch("has the column '" + column.Name + "' NOT NULL, and '" + live.QualifiedName + "' allows NULL in it");

                if (copy.Identity || copy.Generated)
                    Mismatch("has the column '" + column.Name + "' as an identity or computed column; an archive column "
                             + "takes the value a move gives it");
            }

            var archivedAt = archive.FindColumn(ArchivedAtColumn);
            if (archivedAt is null)
                Mismatch("has no column 'archived_at' for the instant of the archiving (timestamptz NOT NULL on PostgreSQL)");
            else if (!HoldsInstant(schema, archivedAt.Type))
                Mismatch("has the column 'archived_at' of type '" + archivedAt.Type + "', which does not hold an instant");
            else if (archivedAt.Nullable)
                Mismatch("allows NULL in 'archived_at'; every archived row has the instant of its archiving");

            var archivedBy = archive.FindColumn(ArchivedByColumn);
            if (archivedBy is null)
                Mismatch("has no column 'archived_by' for the caller of the archiving (text NULL)");
            else if (!HoldsText(schema, archivedBy.Type))
                Mismatch("has the column 'archived_by' of type '" + archivedBy.Type + "', which does not hold text");

            foreach (var column in archive.Columns)
                if (live.FindColumn(column.Name) is null && !SameName(column.Name, ArchivedAtColumn)
                                                         && !SameName(column.Name, ArchivedByColumn)
                                                         && !column.Nullable && !column.HasDefault && !column.Identity
                                                         && !column.Generated)
                    Mismatch("has the column '" + column.Name + "', which '" + live.QualifiedName
                             + "' does not have, NOT NULL and without a default; a move cannot fill it");

            if (archive.PrimaryKey.Count > 0 || archive.UniqueKeys.Count > 0)
                Mismatch("has a primary key or a unique key, on which archiving can fail; an archive table has none "
                         + "(an index that is not unique serves a lookup by key)");

            void Mismatch(string reason) {
                diagnostics.Add(DiagnosticInfo.Create(ArchiveTableMismatch, model.Location, model.TypeFqn, name, reason));
            }
        }

        foreach (var column in live.Columns)
            if (!model.Columns.Any(c => c.ColumnName == column.Name) && !IsOmitted(model, live, column))
                diagnostics.Add(DiagnosticInfo.Create(ArchiveLosesColumn, model.Location, model.TypeFqn, column.Name,
                    live.QualifiedName));
    }

    private static bool HoldsInstant(SchemaModel schema, string type) {
        if (schema.IsPostgreSql) return PostgreSqlHolds("global::System.DateTimeOffset", type);

        return SqliteAffinity(type) is null or "TEXT" or "NUMERIC";
    }

    private static bool HoldsText(SchemaModel schema, string type) {
        if (schema.IsPostgreSql) return IsPostgreSqlText(type);

        return SqliteAffinity(type) is null or "TEXT" or "NUMERIC";
    }

    private static bool IsSystemColumn(ColumnModel column) {
        return SystemColumns.Any(system => SameName(system, column.ColumnName));
    }

    /// <summary>The archived record's names: <c>OrderArchived</c> and its mapper.</summary>
    private static (string TypeName, string TypeFqn, string MapperName, string MapperFqn) ArchivedNames(SqlRecordModel model) {
        var typeName = model.TypeName + "Archived";
        var mapperName = typeName + "SqlMapper";
        var prefix = model.Namespace.Length == 0 ? "global::" : "global::" + model.Namespace + ".";
        return (typeName, prefix + typeName, mapperName, prefix + mapperName);
    }

    /// <summary>The archive's members of the record's mapper: the table, the statement texts and the binder of a move.</summary>
    private static void EmitArchiveMapperMembers(StringBuilder builder, SqlRecordModel model, SqlProviderKind provider) {
        var shape = new KeyShape(model);
        var moved = model.Columns.Where(static column => !IsSystemColumn(column)).ToList();
        var restored = moved.Where(static column => !column.IsGenerated || column.IsKey).ToList();
        var overrides = moved.Any(static column => column is { IsKey: true, IsGenerated: true });
        var retention = model.ArchiveRetentionDays > 0
            ? $"global::System.TimeSpan.FromDays({model.ArchiveRetentionDays})"
            : "null";

        builder.AppendLine($$"""

                                 /// <summary>The archive table of the record (ADR-0155).</summary>
                                 public const string ArchiveTableName = {{SourceLiterals.String(model.ArchiveTable!)}};

                                 /// <summary>
                                 /// The statements that move a row between the table and its archive table: a move copies every column
                                 /// but PostgreSQL's system columns, and a restore writes back every one but those the database assigns
                                 /// outside the key.
                                 /// </summary>
                                 public static readonly global::Elarion.Sql.SqlArchiveTexts Archive = new(
                                     {{SourceLiterals.String(model.TableName)}},
                                     {{SourceLiterals.String(model.ArchiveTable!)}},
                                     {{SourceLiterals.String(AllColumns(model))}},
                                     {{SourceLiterals.String(string.Join(", ", moved.Select(static column => column.SqlName)))}},
                                     {{SourceLiterals.String(string.Join(", ", restored.Select(static column => column.SqlName)))}},
                                     {{(overrides ? "true" : "false")}},
                                     {{SourceLiterals.String(shape.KeyPredicate)}},
                                     {{(shape.VersionPredicate is null ? "null" : SourceLiterals.String(shape.VersionPredicate))}},
                                     {{retention}});

                                 /// <summary>Binds the columns a move copies: an insert into the archive table, without its stamp.</summary>
                                 public void BindArchiveParameters(global::System.Data.Common.DbCommand command, {{model.TypeFqn}} row) {
                             """);
        EmitBindBody(builder, moved, provider, "row");
        builder.AppendLine("    }");
    }

    /// <summary>The archive statements on the session, the archived record and its mapper.</summary>
    private static void EmitArchive(SourceProductionContext context, SqlRecordModel model) {
        var shape = new KeyShape(model);
        var (archivedName, archivedFqn, archivedMapperName, _) = ArchivedNames(model);
        var type = model.TypeFqn;
        var key = shape.KeyTypeFqn;
        var mapperRef = model.Namespace.Length == 0
            ? "global::" + model.MapperName
            : "global::" + model.Namespace + "." + model.MapperName;
        const string helper = "global::Elarion.Sql.SqlArchiveStatements";
        const string stamp = "global::Elarion.Sql.SqlArchiveStamp";
        const string reader = "global::System.Data.Common.DbDataReader";
        string ValueTask(string t) => $"global::System.Threading.Tasks.ValueTask<{t}>";

        var builder = new StringBuilder();
        builder.AppendLine("// <auto-generated/>");
        builder.AppendLine("#nullable enable");
        builder.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        builder.AppendLine();
        if (model.Namespace.Length > 0) {
            builder.Append("namespace ").Append(model.Namespace).AppendLine(";");
            builder.AppendLine();
        }

        builder.AppendLine($$"""
                             /// <summary>
                             /// The archive statements of <see cref="{{type}}"/> on <see cref="global::Elarion.Sql.ISqlStatementSession"/> (ADR-0155): a row moves
                             /// into the archive table "{{model.ArchiveTable}}" and back by its key, in the session's transaction. Its child rows
                             /// move with <c>ArchiveWhereAsync&lt;T&gt;</c>, which the handler calls for them.
                             /// </summary>
                             {{model.Accessibility}} static class {{model.TypeName}}SqlArchiveStatements {
                                 /// <summary>
                                 /// Moves the row with <paramref name="key"/> into the archive table with <paramref name="stamp"/>, whatever its
                                 /// version, and answers whether a row was moved. A missing row is not an error.
                                 /// </summary>
                                 public static {{ValueTask("bool")}} ArchiveAsync(this {{Session}} session, {{key}} key, {{stamp}} stamp, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.ArchiveAsync<{{type}}, {{key}}>(session, key, stamp, cancellationToken);
                             """);

        if (shape.Version is { } version)
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Moves the stored row into the archive table when it is at the version of <paramref name="row"/>: a conflict
                                     /// error with the code <c>concurrency.conflict</c> when it has another, a not-found error when no row has the key.
                                     /// </summary>
                                     public static {{ValueTask("global::Elarion.Abstractions.Result")}} ArchiveAsync(this {{Session}} session, {{type}} row, {{stamp}} stamp, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.ArchiveAsync<{{type}}, {{key}}, {{version.PropertyTypeFqn}}>(session, row, stamp, cancellationToken);
                                 """);

        builder.AppendLine($$"""

                                 /// <summary>
                                 /// Moves the archived row with <paramref name="key"/> back into the table and answers whether one was moved. A key
                                 /// that a live row has again, or that was archived more than once, fails with the database's unique violation.
                                 /// </summary>
                                 public static {{ValueTask("bool")}} RestoreAsync(this {{Session}} session, {{key}} key, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.RestoreAsync<{{type}}, {{key}}>(session, key, cancellationToken);

                                 /// <summary>The archived rows with <paramref name="key"/>, the newest first; empty when none has it.</summary>
                                 public static {{ValueTask($"global::System.Collections.Generic.IReadOnlyList<{archivedFqn}>")}} FindArchivedAsync(this {{Session}} session, {{key}} key, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.FindArchivedAsync<{{type}}, {{key}}, {{archivedFqn}}>(session, key, cancellationToken);
                             }

                             /// <summary>
                             /// A row of the archive table "{{model.ArchiveTable}}" of <see cref="{{type}}"/> (ADR-0155): the row as it was archived, and when
                             /// and by whom. Read it with <c>FindArchivedAsync</c>, or query <see cref="Table"/> with <see cref="Select"/>.
                             /// </summary>
                             /// <param name="{{model.TypeName}}">The row as it was archived.</param>
                             /// <param name="ArchivedAt">The instant of the archiving.</param>
                             /// <param name="ArchivedBy">The caller of the archiving, or <see langword="null"/>.</param>
                             {{model.Accessibility}} sealed partial record {{archivedName}}({{type}} {{model.TypeName}}, global::System.DateTimeOffset ArchivedAt, string? ArchivedBy)
                                 : global::Elarion.Sql.ISqlRecord<{{archivedName}}> {
                                 /// <summary>The archived row's generated mapper.</summary>
                                 public static global::Elarion.Sql.ISqlRowMapper<{{archivedName}}> SqlMapper => {{archivedMapperName}}.Instance;

                                 /// <summary>The insert of an archived row with its stamp.</summary>
                                 public static string InsertCommandText => {{mapperRef}}.Archive.InsertArchived;

                                 static string? global::Elarion.Sql.ISqlRecord<{{archivedName}}>.InsertReturningCommandText => null;

                                 static void global::Elarion.Sql.ISqlRecord<{{archivedName}}>.BindInsertParameters(global::System.Data.Common.DbCommand command, {{archivedName}} row) =>
                                     {{archivedMapperName}}.Instance.BindParameters(command, row);

                                 /// <summary>The archive table as a trusted SQL fragment, for composing hand-written SQL.</summary>
                                 public static global::Elarion.Sql.SqlStatement Table { get; } =
                                     global::Elarion.Sql.SqlStatement.Verbatim({{mapperRef}}.ArchiveTableName);

                                 /// <summary>The <c>SELECT</c>-list prefix over every archived column, as a trusted SQL fragment.</summary>
                                 public static global::Elarion.Sql.SqlStatement Select { get; } =
                                     global::Elarion.Sql.SqlStatement.Verbatim({{mapperRef}}.Archive.SelectArchived);
                             """);

        // An archived row is written once with every value it had: nothing in it is generated, counted or a key.
        EmitMappedColumns(builder, archivedName, model.Columns
            .Select(static column => (column.SqlName, false, false, false))
            .Concat([(ArchivedAtColumn, false, false, false), (ArchivedByColumn, false, false, false)]));

        if (model.ArchiveRetentionDays > 0)
            builder.AppendLine($$"""

                                     /// <summary>How long an archived row is kept: {{model.ArchiveRetentionDays}} days from its <c>archived_at</c>.</summary>
                                     public static global::System.TimeSpan Retention { get; } = global::System.TimeSpan.FromDays({{model.ArchiveRetentionDays}});

                                     /// <summary>
                                     /// Deletes the archived rows whose retention ended before <paramref name="now"/> and answers how many; run it from
                                     /// a job on a schedule with the time of <c>TimeProvider</c>.
                                     /// </summary>
                                     public static {{ValueTask("int")}} PurgeExpiredAsync({{Session}} session, global::System.DateTimeOffset now, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.PurgeAsync<{{type}}>(session, now - Retention, cancellationToken);
                                 """);

        builder.AppendLine($$"""
                             }

                             /// <summary>Generated SQL row mapper for <see cref="{{archivedFqn}}"/> (table "{{model.ArchiveTable}}").</summary>
                             {{model.Accessibility}} sealed class {{archivedMapperName}} : global::Elarion.Sql.ISqlRowMapper<{{archivedName}}> {
                                 /// <summary>The shared stateless instance.</summary>
                                 public static {{archivedMapperName}} Instance { get; } = new {{archivedMapperName}}();

                                 /// <summary>The columns of the stamp.</summary>
                                 public static class Columns {
                                     public const string ArchivedAt = {{SourceLiterals.String(ArchivedAtColumn)}};
                                     public const string ArchivedBy = {{SourceLiterals.String(ArchivedByColumn)}};
                                 }

                                 /// <summary>Column ordinals resolved once per result set.</summary>
                                 public readonly struct Ordinals {
                                     public readonly {{mapperRef}}.Ordinals Row;
                                     public readonly int ArchivedAt;
                                     public readonly int ArchivedBy;

                                     public Ordinals({{reader}} reader) {
                                         Row = new {{mapperRef}}.Ordinals(reader);
                                         ArchivedAt = reader.GetOrdinal(Columns.ArchivedAt);
                                         ArchivedBy = reader.GetOrdinal(Columns.ArchivedBy);
                                     }
                                 }

                                 /// <inheritdoc />
                                 public {{archivedName}} Read({{reader}} reader) => Read(reader, new Ordinals(reader));

                                 /// <summary>Reads the current row with pre-resolved ordinals.</summary>
                                 public {{archivedName}} Read({{reader}} reader, in Ordinals ordinals) =>
                                     new(
                                         {{mapperRef}}.Instance.Read(reader, in ordinals.Row),
                                         reader.GetFieldValue<global::System.DateTimeOffset>(ordinals.ArchivedAt),
                                         reader.IsDBNull(ordinals.ArchivedBy) ? null : reader.GetFieldValue<string>(ordinals.ArchivedBy));

                                 /// <inheritdoc />
                                 public global::System.Collections.Generic.List<{{archivedName}}> ReadAll({{reader}} reader) {
                                     var ordinals = new Ordinals(reader);
                                     var rows = new global::System.Collections.Generic.List<{{archivedName}}>();
                                     while (reader.Read()) {
                                         rows.Add(Read(reader, in ordinals));
                                     }

                                     return rows;
                                 }

                                 /// <inheritdoc />
                                 public async global::System.Threading.Tasks.Task<global::System.Collections.Generic.List<{{archivedName}}>> ReadAllAsync(
                                     {{reader}} reader, {{Ct}} cancellationToken = default) {
                                     var ordinals = new Ordinals(reader);
                                     var rows = new global::System.Collections.Generic.List<{{archivedName}}>();
                                     while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                                         rows.Add(Read(reader, in ordinals));
                                     }

                                     return rows;
                                 }

                                 /// <inheritdoc />
                                 public async global::System.Collections.Generic.IAsyncEnumerable<{{archivedName}}> ReadAllStreamAsync(
                                     {{reader}} reader,
                                     [global::System.Runtime.CompilerServices.EnumeratorCancellation] {{Ct}} cancellationToken = default) {
                                     var ordinals = new Ordinals(reader);
                                     while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                                         yield return Read(reader, in ordinals);
                                     }
                                 }

                                 /// <summary>Binds the columns a move copies and the stamp: the parameters of <c>InsertCommandText</c>.</summary>
                                 public void BindParameters(global::System.Data.Common.DbCommand command, {{archivedName}} row) {
                                     {{mapperRef}}.Instance.BindArchiveParameters(command, row.{{model.TypeName}});
                                     {{helper}}.BindStamp(command, new {{stamp}}(row.ArchivedAt, row.ArchivedBy));
                                 }
                             }
                             """);

        context.AddSource($"{model.HintName}.SqlArchive.g.cs", SourceText.From(builder.ToString(), Encoding.UTF8));
    }
}
