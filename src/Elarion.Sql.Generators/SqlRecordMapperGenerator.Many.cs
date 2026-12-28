using System.Text;
using Elarion.Generators;

namespace Elarion.Sql.Generators;

// Many rows by key (ADR-0175): the delete and the partial update of a set of keys over the rows-by-keys texts
// (ADR-0157), and the overwrite and the versioned update of many whole rows, one UPDATE … FROM unnest(…) on PostgreSQL.
public sealed partial class SqlRecordMapperGenerator {
    private const string ManyAlias = "elarion_v";

    /// <summary>Whether the record writes whole rows by key: an overwrite, or a versioned update.</summary>
    private static bool HasManyRows(KeyShape shape) {
        return shape.Version is null ? shape.Assignable.Count > 0 : shape.HasRowUpdate;
    }

    /// <summary>
    /// The one statement over arrays that writes many whole rows on PostgreSQL: the values come from
    /// <c>unnest</c> of one array per key, assigned and version column, under names of their own so that the
    /// unqualified columns of the assignments, the increment and <c>RETURNING</c> are the table's.
    /// </summary>
    private static string ManyRowsSql(SqlRecordModel model, KeyShape shape) {
        var columns = ManyRowsColumns(shape);
        string Value(ColumnModel column) => ManyAlias + ".p" + columns.IndexOf(column);

        var set = shape.Assignable.Select(column => column.SqlName + " = " + Value(column)).ToList();
        if (shape.Increment is not null) set.Add(shape.Increment);
        var where = shape.Keys.Select(key => key.SqlName + " = " + Value(key)).ToList();
        if (shape.Version is { } version) where.Add(version.SqlName + " = " + Value(version));

        return $"UPDATE {model.TableName} SET {string.Join(", ", set)} "
               + $"FROM unnest({string.Join(", ", columns.Select(static column => "@" + column.Parameter))}) "
               + $"AS {ManyAlias}({string.Join(", ", columns.Select((_, i) => "p" + i))}) "
               + $"WHERE {string.Join(" AND ", where)}{shape.TenantPredicate}"
               + (shape.Version is null ? "" : shape.Returning);
    }

    private static List<ColumnModel> ManyRowsColumns(KeyShape shape) {
        // The rows' tenants travel as an array too, so the runtime checks each before the statement is sent (ADR-0190).
        return [
            .. shape.Keys, .. shape.Assignable, .. shape.Version is null ? [] : new[] { shape.Version },
            .. shape.Tenant is null ? [] : new[] { shape.Tenant }
        ];
    }

    /// <summary>
    /// The mapper's texts and statements of many rows by key: the delete and the update by a set of keys, and the
    /// writer of many whole rows.
    /// </summary>
    private static void EmitManyMembers(StringBuilder builder, SqlRecordModel model, SqlProviderKind provider) {
        var shape = new KeyShape(model);
        var type = model.TypeFqn;
        var keyType = shape.KeyTypeFqn;
        var (deleteArray, deletePrefix, deleteSuffix) = KeysTexts("DELETE FROM " + model.TableName, shape.Keys, null,
            shape.TenantPredicate);
        builder.AppendLine($$"""

                                 /// <summary>The delete of the rows with a set of keys on PostgreSQL: one array parameter per key column (ADR-0175).</summary>
                                 public const string DeleteByKeys = {{SourceLiterals.String(deleteArray)}};

                                 /// <summary>The delete of the rows with a set of keys elsewhere, up to the expanded list of keys.</summary>
                                 public const string DeleteByKeysListPrefix = {{SourceLiterals.String(deletePrefix)}};

                                 /// <summary>The delete of the rows with a set of keys elsewhere, after the expanded list of keys.</summary>
                                 public const string DeleteByKeysListSuffix = {{SourceLiterals.String(deleteSuffix)}};

                                 /// <summary>The delete of the rows with a set of keys, for <c>DeleteManyAsync</c>.</summary>
                                 public static global::Elarion.Sql.SqlKeysStatement<{{keyType}}> DeleteKeysStatement { get; } =
                                     new RowsByKeys(DeleteByKeys, DeleteByKeysListPrefix, DeleteByKeysListSuffix);
                             """);

        if (shape.Assignable.Count > 0) {
            var (whereArray, wherePrefix, whereSuffix) = KeysTexts("", shape.Keys, null, shape.TenantPredicate);
            builder.AppendLine($$"""

                                     /// <summary>The version increment of a partial update, after its assignments; empty without a numeric version.</summary>
                                     public const string PartialUpdateIncrement = {{SourceLiterals.String(shape.Increment is null ? "" : ", " + shape.Increment)}};

                                     /// <summary>The key predicate of the partial update of the rows with a set of keys, on PostgreSQL (ADR-0175).</summary>
                                     public const string UpdateByKeysWhere = {{SourceLiterals.String(whereArray)}};

                                     /// <summary>The key predicate of the partial update of a set of keys elsewhere, up to the expanded list of keys.</summary>
                                     public const string UpdateByKeysWhereListPrefix = {{SourceLiterals.String(wherePrefix)}};

                                     /// <summary>The key predicate of the partial update of a set of keys elsewhere, after the expanded list of keys.</summary>
                                     public const string UpdateByKeysWhereListSuffix = {{SourceLiterals.String(whereSuffix)}};

                                     /// <summary>The key predicate of the partial update of a set of keys, for <c>UpdateManyAsync(keys, assignments)</c>.</summary>
                                     public static global::Elarion.Sql.SqlKeysStatement<{{keyType}}> UpdateKeysStatement { get; } =
                                         new RowsByKeys(UpdateByKeysWhere, UpdateByKeysWhereListPrefix, UpdateByKeysWhereListSuffix);
                                 """);
        }

        if (!HasManyRows(shape)) return;

        // unnest cannot take an array column apart: such a record writes row by row everywhere (FR-013).
        var arrays = provider == SqlProviderKind.Npgsql && model.Columns.All(static column => column.Kind != ColumnKind.Array);
        var rowText = shape.Version is null ? "OverwriteByKey" : "UpdateByKeyAndVersion";
        if (arrays)
            builder.AppendLine($$"""

                                     /// <summary>The write of many whole rows on PostgreSQL: one statement over one array per column (ADR-0175).</summary>
                                     public const string UpdateManyRows = {{SourceLiterals.String(ManyRowsSql(model, shape))}};
                                 """);

        builder.AppendLine($$"""

                                 /// <summary>The writer of many whole rows, for <c>{{(shape.Version is null ? "OverwriteManyAsync" : "UpdateManyAsync")}}(rows)</c>.</summary>
                                 public static global::Elarion.Sql.SqlManyRows<{{type}}> ManyRows { get; } = new ManyRowsWriter();

                                 private sealed class ManyRowsWriter : global::Elarion.Sql.SqlManyRows<{{type}}> {
                                     public ManyRowsWriter() : base({{(arrays ? "UpdateManyRows" : "null")}}, {{rowText}}) {
                                     }

                                     public override void BindArrays(global::System.Data.Common.DbCommand command, global::System.ReadOnlySpan<{{type}}> rows) =>
                                         Instance.BindManyRows(command, rows);
                                 }

                                 /// <summary>Adds one array parameter per column of <see cref="ManyRows"/>' statement, holding every row's value.</summary>
                                 public void BindManyRows(global::System.Data.Common.DbCommand command, global::System.ReadOnlySpan<{{type}}> rows) {
                             """);
        if (arrays) {
            var columns = ManyRowsColumns(shape);
            for (var c = 0; c < columns.Count; c++) EmitManyArray(builder, columns[c], c, provider);
        }
        else {
            builder.AppendLine("        throw new global::System.NotSupportedException(\"This record writes many rows one by one.\");");
        }

        builder.AppendLine("    }");
    }

    /// <summary>
    /// Whether the record inserts many rows as one statement over arrays on PostgreSQL (ADR-0179): under the Npgsql
    /// provider, with a column to write and no array column among them, which <c>unnest</c> would take apart.
    /// </summary>
    private static bool HasInsertArrays(SqlRecordModel model, SqlProviderKind provider) {
        return provider == SqlProviderKind.Npgsql
               && model.Columns.Any(static column => !column.IsGenerated)
               && model.Columns.All(static column => column.IsGenerated || column.Kind != ColumnKind.Array);
    }

    /// <summary>The insert of many rows on PostgreSQL: one array per column that is not [SqlGenerated], unnested in order.</summary>
    private static string InsertManySql(SqlRecordModel model) {
        var written = model.Columns.Where(static column => !column.IsGenerated).ToList();
        var columns = string.Join(", ", written.Select(static column => column.SqlName));
        // The rows' columns are named, so that an upsert's ORDER BY can name them (ADR-0289).
        return $"INSERT INTO {model.TableName} ({columns}) "
               + $"SELECT * FROM unnest({string.Join(", ", written.Select(static column => "@" + column.Parameter))}) AS src ({columns})";
    }

    /// <summary>The mapper's insert of many rows over arrays, for <c>InsertManyAsync</c> on PostgreSQL (ADR-0179).</summary>
    private static void EmitInsertManyMembers(StringBuilder builder, SqlRecordModel model, SqlProviderKind provider) {
        if (!HasInsertArrays(model, provider)) return;

        var type = model.TypeFqn;
        builder.AppendLine($$"""

                                 /// <summary>The insert of many rows on PostgreSQL: one statement over one array per column that is not [SqlGenerated] (ADR-0179).</summary>
                                 public const string InsertManyRows = {{SourceLiterals.String(InsertManySql(model))}};

                                 /// <summary>The writer of many new rows, for <c>InsertManyAsync</c>.</summary>
                                 public static global::Elarion.Sql.SqlManyRows<{{type}}> InsertMany { get; } = new InsertManyWriter();

                                 private sealed class InsertManyWriter : global::Elarion.Sql.SqlManyRows<{{type}}> {
                                     public InsertManyWriter() : base(InsertManyRows, Insert) {
                                     }

                                     public override void BindArrays(global::System.Data.Common.DbCommand command, global::System.ReadOnlySpan<{{type}}> rows) =>
                                         Instance.BindInsertArrays(command, rows);
                                 }

                                 /// <summary>Adds one array parameter per column of <see cref="InsertManyRows"/>, holding every row's value.</summary>
                                 public void BindInsertArrays(global::System.Data.Common.DbCommand command, global::System.ReadOnlySpan<{{type}}> rows) {
                             """);
        var written = model.Columns.Where(static column => !column.IsGenerated).ToList();
        for (var c = 0; c < written.Count; c++) EmitManyArray(builder, written[c], c, provider);
        builder.AppendLine("    }");
    }

    /// <summary>One array parameter of the write of many rows: every row's provider value of the column, NULL as null.</summary>
    private static void EmitManyArray(StringBuilder builder, ColumnModel column, int c, SqlProviderKind provider) {
        const string indent = "        ";
        var (access, nullChecks) = ValueAccess(column, "row");
        var nullable = nullChecks.Count > 0;
        var element = nullable && ProviderIsValueType(column) ? column.ReadTypeFqn + "?" : column.ReadTypeFqn;
        var value = ToProvider(column, access);
        var assign = nullable ? $"{string.Join(" || ", nullChecks)} ? {(ProviderIsValueType(column) ? $"({element})null" : "null!")} : {value}" : value;
        builder.AppendLine($"{indent}var values{c} = {NewArray(element, "rows.Length")};");
        builder.AppendLine($"{indent}for (var i = 0; i < rows.Length; i++) {{");
        builder.AppendLine($"{indent}    var row = rows[i];");
        builder.AppendLine($"{indent}    values{c}[i] = {assign};");
        builder.AppendLine($"{indent}}}");
        builder.AppendLine($"{indent}var parameter{c} = command.CreateParameter();");
        builder.AppendLine($"{indent}parameter{c}.ParameterName = {SourceLiterals.String(column.Parameter)};");
        if (NpgsqlArrayParameterType(column, provider, "npgsql" + c) is { } assignment)
            builder.AppendLine($"{indent}if (parameter{c} is global::Npgsql.NpgsqlParameter npgsql{c}) {assignment}");
        builder.AppendLine($"{indent}parameter{c}.Value = values{c};");
        builder.AppendLine($"{indent}command.Parameters.Add(parameter{c});");
    }

    /// <summary>
    /// The expression of a column's value in <paramref name="row"/>, read where none of the null checks holds: its
    /// property, or a member of a flattened value object, unwrapped from <c>Nullable</c>.
    /// </summary>
    private static (string Access, List<string> NullChecks) ValueAccess(ColumnModel column, string row) {
        var property = row + "." + column.PropertyName;
        string access;
        var nullChecks = new List<string>();
        if (column.MemberName is null) {
            access = property;
        }
        else if (column.GroupIsNullable) {
            nullChecks.Add($"{property} is null");
            access = column.GroupIsValueType ? $"{property}.Value.{column.MemberName}" : $"{property}!.{column.MemberName}";
        }
        else {
            access = $"{property}.{column.MemberName}";
        }

        if (column.IsNullable) {
            nullChecks.Add($"{access} is null");
            if (column.IsValueType) access += ".Value";
        }

        return (access, nullChecks);
    }

    /// <summary>Whether the value a column sends is a value type: the provider type, not the property's.</summary>
    private static bool ProviderIsValueType(ColumnModel column) {
        return column.Kind switch {
            ColumnKind.Enum => true,
            ColumnKind.EnumText or ColumnKind.Json or ColumnKind.Array => false,
            // A converter's provider is one of the scalar types: two of them are references.
            ColumnKind.Converted => column.ReadTypeFqn is not ("string" or "byte[]"),
            _ => column.IsValueType
        };
    }

    /// <summary>The extension methods of many rows by key: <c>DeleteManyAsync</c>, <c>UpdateManyAsync</c>, <c>OverwriteManyAsync</c>.</summary>
    private static void EmitManyStatements(StringBuilder builder, SqlRecordModel model, string mapperRef) {
        var shape = new KeyShape(model);
        var type = model.TypeFqn;
        var key = shape.KeyTypeFqn;
        var keys = $"global::System.Collections.Generic.IEnumerable<{key}>";
        var rows = $"global::System.Collections.Generic.IEnumerable<{type}>";
        var assignment = $"global::Elarion.Sql.SqlAssignment<{type}>";
        var assignments = $"global::System.Collections.Generic.IReadOnlyList<{assignment}>";
        const string helper = "global::Elarion.Sql.SqlManyStatements";
        const string count = "global::System.Threading.Tasks.ValueTask<int>";
        builder.AppendLine($$"""

                             /// <summary>The writes of many rows of <see cref="{{type}}"/> by key, each one statement (ADR-0175).</summary>
                             {{model.Accessibility}} static class {{model.TypeName}}SqlManyStatements {
                                 /// <summary>
                                 /// Deletes the rows with <paramref name="keys"/> with one statement, whatever their version, and answers how
                                 /// many it deleted; a key no row has is not an error, and no key sends no statement.
                                 /// </summary>
                                 public static {{count}} DeleteManyAsync(this {{Session}} session, {{keys}} keys, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.ExecuteByKeysAsync<{{type}}, {{key}}>(session, keys, {{mapperRef}}.DeleteKeysStatement, cancellationToken);
                             """);

        if (shape.Assignable.Count > 0)
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Assigns the values to every row with one of <paramref name="keys"/> with one statement{{(shape.Increment is null ? "" : ", increments their version")}},
                                     /// and answers how many rows it changed. Nothing is compared.
                                     /// </summary>
                                     /// <exception cref="global::System.ArgumentException">No assignment, or a column assigned twice; before any statement is sent.</exception>
                                     public static {{count}} UpdateManyAsync(this {{Session}} session, {{keys}} keys, params {{assignment}}[] assignments) =>
                                         UpdateManyAsync(session, keys, assignments, default({{Ct}}));

                                     /// <summary>The partial update of many rows by key, with a cancellation token: pass the assignments as a collection.</summary>
                                     public static {{count}} UpdateManyAsync(this {{Session}} session, {{keys}} keys, {{assignments}} assignments, {{Ct}} cancellationToken) =>
                                         {{helper}}.UpdateByKeysAsync<{{type}}, {{key}}>(session, keys, assignments, {{mapperRef}}.PartialUpdatePrefix, {{mapperRef}}.PartialUpdateIncrement, {{mapperRef}}.UpdateKeysStatement, cancellationToken);
                                 """);

        if (HasManyRows(shape) && shape.Version is null)
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Writes every column of each row that is neither part of the key nor generated to the row with its key, all
                                     /// or none, one statement on PostgreSQL; answers how many rows it wrote. A key no row has is not an error.
                                     /// </summary>
                                     /// <exception cref="global::System.ArgumentException">A key given twice; before any statement is sent.</exception>
                                     public static {{count}} OverwriteManyAsync(this {{Session}} session, {{rows}} rows, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.OverwriteManyAsync<{{type}}, {{key}}>(session, rows, {{mapperRef}}.ManyRows, cancellationToken);
                                 """);

        if (shape.HasUpsert) {
            var stream = $"global::System.Collections.Generic.IAsyncEnumerable<{type}>";
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Inserts the rows whose key is new and, for a row whose key is stored, writes every column that is not part of
                                     /// the key, as <c>UpsertAsync</c> does for one row: all or none, one statement on PostgreSQL. Answers how many rows
                                     /// it inserted and updated; no row sends no statement.
                                     /// </summary>
                                     /// <exception cref="global::System.ArgumentException">A key given twice; nothing is stored.</exception>
                                     public static {{count}} UpsertManyAsync(this {{Session}} session, {{rows}} rows, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.UpsertManyAsync<{{type}}, {{key}}>(session, rows, {{mapperRef}}.UpsertManyOrder, {{mapperRef}}.UpsertConflict, cancellationToken);

                                     /// <summary>
                                     /// Upserts a stream of rows by key without holding it: on PostgreSQL the rows are copied into a temporary table as
                                     /// they arrive and moved with one statement, all or none.
                                     /// </summary>
                                     /// <exception cref="global::System.ArgumentException">The stream yields a key twice; nothing is stored.</exception>
                                     public static {{count}} UpsertManyAsync(this {{Session}} session, {{stream}} rows, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.UpsertManyAsync<{{type}}, {{key}}>(session, rows, {{mapperRef}}.UpsertManyOrder, {{mapperRef}}.UpsertConflict, cancellationToken);
                                 """);
        }

        if (HasManyRows(shape) && shape.Version is { } version)
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Writes every row at the version it was read at, all or none, one statement on PostgreSQL: the rows as stored,
                                     /// in the order given, or the conflict error <c>concurrency.conflict</c> whose data is a
                                     /// <see cref="global::Elarion.Abstractions.StaleRowsData"/> naming the positions of the changed and the missing rows.
                                     /// </summary>
                                     /// <exception cref="global::System.ArgumentException">A key given twice; before any statement is sent.</exception>
                                     public static global::System.Threading.Tasks.ValueTask<global::Elarion.Abstractions.Result<global::System.Collections.Generic.List<{{type}}>>> UpdateManyAsync(this {{Session}} session, {{rows}} rows, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.UpdateManyAsync<{{type}}, {{key}}, {{version.PropertyTypeFqn}}>(session, rows, {{mapperRef}}.ManyRows, {{mapperRef}}.KeysStatement, cancellationToken);
                                 """);

        builder.AppendLine("}");
    }
}
