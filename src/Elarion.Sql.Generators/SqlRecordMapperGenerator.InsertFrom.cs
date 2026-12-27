using System.Text;
using Elarion.Generators;

namespace Elarion.Sql.Generators;

// The insert from a query (ADR-0250): the texts around the caller's query. Every column an insert of one row writes takes
// the query's output column of the same name; the conflict clauses exist where the key statements allow them, as contracts
// of the record, so a call the record cannot make does not build.
public sealed partial class SqlRecordMapperGenerator {
    // SqlInsertFromTexts.Suffix, which this must match byte for byte: a test holds both in step.
    private const string InsertFromSuffix = "\n) AS src WHERE true";

    /// <summary>
    /// The text before the query. The tenant column of a tenant-scoped record is not read from the query: its place holds
    /// <paramref name="tenant"/>, the placeholder the current tenant is bound to.
    /// </summary>
    private static string InsertFromPrefix(SqlRecordModel model, string tenant = "@" + TenantParameter) {
        var written = model.Columns.Where(static column => !column.IsGenerated).ToList();
        // PostgreSQL inserts rows of defaults only; an empty column list has no syntax.
        if (written.Count == 0) return $"INSERT INTO {model.TableName} SELECT FROM (\n";

        return $"INSERT INTO {model.TableName} ({string.Join(", ", written.Select(static column => column.SqlName))}) SELECT "
               + string.Join(", ", written.Select(column => IsTenantColumn(model, column) ? tenant : "src." + column.SqlName))
               + " FROM (\n";
    }

    private static string InsertMissingFromSuffix(KeyShape shape) {
        return InsertFromSuffix + $" ON CONFLICT ({shape.ConflictTarget}) DO NOTHING";
    }

    private static string UpsertFromSuffix(SqlRecordModel model, KeyShape shape) {
        return InsertFromSuffix + $" ON CONFLICT ({shape.ConflictTarget}) " + UpsertAction(model, shape);
    }

    /// <summary>The contracts of the conflict calls the record can make, for its base list.</summary>
    private static string ConflictInterfaces(SqlRecordModel model, KeyShape shape) {
        return (shape.HasInsertOrGet ? $", global::Elarion.Sql.ISqlKeyConflictRecord<{model.TypeName}>" : "")
               + (shape.HasUpsert ? $", global::Elarion.Sql.ISqlUpsertableRecord<{model.TypeName}>" : "");
    }

    private static void EmitInsertFromMapperMembers(StringBuilder builder, SqlRecordModel model) {
        Constant("The insert from a query up to the query: each column takes the query's output column of the same name (ADR-0250).",
            "InsertFromPrefix", InsertFromPrefix(model));
        Constant("The insert from a query after the query.", "InsertFromSuffix", InsertFromSuffix);
        Constant("The clause that reads the rows of an insert from a query back.", "InsertFromReturning",
            " RETURNING " + AllColumns(model));
        if (model.HasKey) {
            var shape = new KeyShape(model);
            if (shape.HasInsertOrGet)
                Constant("The insert from a query after the query, leaving a row with the same key as it is.",
                    "InsertMissingFromSuffix", InsertMissingFromSuffix(shape));
            if (shape.HasUpsert)
                Constant("The insert from a query after the query, writing to the row with the same key.",
                    "UpsertFromSuffix", UpsertFromSuffix(model, shape));
        }

        builder.AppendLine("""

                               /// <summary>The texts of the insert from a query, for <c>InsertFromAsync</c> (ADR-0250).</summary>
                               public static global::Elarion.Sql.SqlInsertFromTexts InsertFrom { get; } = new(InsertFromPrefix, InsertFromReturning);
                           """);

        void Constant(string summary, string name, string text) {
            builder.AppendLine();
            builder.AppendLine($"    /// <summary>{summary}</summary>");
            builder.AppendLine($"    public const string {name} = {SourceLiterals.String(text)};");
        }
    }

    private static void EmitInsertFromRecordMembers(StringBuilder builder, SqlRecordModel model, string mapperRef) {
        var self = model.TypeName;
        builder.AppendLine();
        builder.AppendLine($"    static global::Elarion.Sql.SqlInsertFromTexts global::Elarion.Sql.ISqlRecord<{self}>.InsertFromTexts => {mapperRef}.InsertFrom;");
        if (!model.HasKey) return;

        var shape = new KeyShape(model);
        if (shape.HasInsertOrGet) {
            builder.AppendLine();
            builder.AppendLine($"    static string global::Elarion.Sql.ISqlKeyConflictRecord<{self}>.InsertMissingFromSuffix => {mapperRef}.InsertMissingFromSuffix;");
        }

        if (shape.HasUpsert) {
            builder.AppendLine();
            builder.AppendLine($"    static string global::Elarion.Sql.ISqlUpsertableRecord<{self}>.UpsertFromSuffix => {mapperRef}.UpsertFromSuffix;");
        }
    }
}
