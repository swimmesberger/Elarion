using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis.CSharp;

namespace Elarion.Sql.Generators;

// The key statements of a record with [SqlKey] (ADR-0137): the statement texts and binders on the mapper, the key
// struct, the members of the record's partial (ByKey, Set, the explicit ISqlKeyedRecord implementation), and the
// typed extension methods on ISqlStatementSession. The only predicate written here is the key, with the version.
public sealed partial class SqlRecordMapperGenerator {
    private const string Ct = "global::System.Threading.CancellationToken";
    private const string Session = "global::Elarion.Sql.ISqlStatementSession";
    private const string Command = "global::System.Data.Common.DbCommand";

    /// <summary>The facts about a keyed record that every part of the emission needs.</summary>
    private sealed class KeyShape {
        public KeyShape(SqlRecordModel model) {
            Keys = [.. model.Columns.Where(static column => column.IsKey)];
            Version = model.Columns.FirstOrDefault(static column => column.IsVersion);
            // A whole-row write never moves a row to another tenant: the tenant column is never assigned (ADR-0190).
            Assignable = [
                .. model.Columns.Where(column => !column.IsKey && !column.IsGenerated && !column.IsVersion
                                                 && !IsTenantColumn(model, column))
            ];
            Tenant = model.Columns.FirstOrDefault(column => !column.IsKey && IsTenantColumn(model, column));
            // A tenant-scoped write reads its row back, so the row it answers carries the tenant it was stamped with.
            HasGenerated = model.Columns.Any(static column => column.IsGenerated) || model.Tenant is not null;
            TenantPredicate = TenantPredicate(model);
            var keys = string.Join(" AND ", Keys.Select(static key => key.SqlName + " = @" + key.Parameter));
            KeyPredicate = keys + TenantPredicate;
            if (Version is not null) {
                VersionPredicate = Version.SqlName + " = @" + Version.Parameter;
                // The tenant predicate ends the WHERE clause: the stamp binds its parameter last, so on PostgreSQL the
                // command's parameters are already in the order of its placeholders (ADR-0193).
                KeyAndVersionPredicate = keys + " AND " + VersionPredicate + TenantPredicate;
            }

            if (Version is { IsGenerated: false })
                Increment = Version.SqlName + " = " + Version.SqlName + " + 1";

            Returning = " RETURNING " + AllColumns(model);
            KeyTypeName = model.TypeName + "SqlKey";
            KeyTypeFqn = model.Namespace.Length == 0
                ? "global::" + KeyTypeName
                : "global::" + model.Namespace + "." + KeyTypeName;
        }

        public List<ColumnModel> Keys { get; }

        // The tenant column of a tenant-scoped record when it is not part of the key, and the predicate that ends every
        // statement by key of such a record, empty for any other (ADR-0190).
        public ColumnModel? Tenant { get; }

        public string TenantPredicate { get; }

        public ColumnModel? Version { get; }

        // Neither key, nor generated, nor the version: the SET list of a whole-row update and the columns of Set.
        public List<ColumnModel> Assignable { get; }

        public bool HasGenerated { get; }

        public string KeyPredicate { get; }

        public string? VersionPredicate { get; }

        // The key, the version, then the tenant predicate; null without a version.
        public string? KeyAndVersionPredicate { get; }

        // "version = version + 1" for a numeric version; null for none or one the database maintains.
        public string? Increment { get; }

        public string Returning { get; }

        public string KeyTypeName { get; }

        public string KeyTypeFqn { get; }

        // A whole-row update needs something to SET.
        public bool HasRowUpdate => Assignable.Count > 0 || Increment is not null;

        // An upsert inserts the key, so a key the database assigns has none (FR-024); a version has none either.
        public bool HasUpsert => Version is null && !Keys.Any(static key => key.IsGenerated);

        // InsertOrGetAsync inserts the key, so a key the database assigns has none (ADR-0173).
        public bool HasInsertOrGet => !Keys.Any(static key => key.IsGenerated);

        public string ConflictTarget => string.Join(", ", Keys.Select(static key => key.SqlName));

        public string AssignmentList(IEnumerable<ColumnModel> columns) {
            var assignments = columns.Select(static column => column.SqlName + " = @" + column.Parameter).ToList();
            if (Increment is not null) assignments.Add(Increment);

            return string.Join(", ", assignments);
        }
    }

    /// <summary>
    /// <paramref name="columns"/> in the order their parameters first appear in <paramref name="text"/>: an Npgsql command
    /// is sent with positional parameters in that order, so a binder that follows it needs no reordering (ADR-0193). A
    /// column the text never names (the tenant column a row's stamp only checks) follows the others.
    /// </summary>
    private static List<ColumnModel> InPlaceholderOrder(IEnumerable<ColumnModel> columns, string text) {
        return [
            .. columns.Select((column, index) => (Column: column, Index: index, At: PlaceholderAt(text, column.Parameter)))
                .OrderBy(static entry => entry.At < 0 ? int.MaxValue : entry.At)
                .ThenBy(static entry => entry.Index)
                .Select(static entry => entry.Column)
        ];
    }

    private static int PlaceholderAt(string text, string parameter) {
        var token = "@" + parameter;
        for (var at = text.IndexOf(token, StringComparison.Ordinal);
             at >= 0;
             at = text.IndexOf(token, at + 1, StringComparison.Ordinal)) {
            var end = at + token.Length;
            if (end == text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] == '_')) return at;
        }

        return -1;
    }

    private static string AllColumns(SqlRecordModel model) {
        return string.Join(", ", model.Columns.Select(static column => column.SqlName));
    }

    /// <summary>The full-row INSERT over every column that is not [SqlGenerated].</summary>
    private static string InsertSql(SqlRecordModel model) {
        var written = model.Columns.Where(static column => !column.IsGenerated).ToList();
        if (written.Count == 0) return $"INSERT INTO {model.TableName} DEFAULT VALUES";

        return $"INSERT INTO {model.TableName} ({string.Join(", ", written.Select(static c => c.SqlName))}) "
               + $"VALUES ({string.Join(", ", written.Select(static c => "@" + c.Parameter))})";
    }

    /// <summary>What an upsert does with a stored row of the same key: every column a whole-row write assigns.</summary>
    private static string UpsertAction(SqlRecordModel model, KeyShape shape) {
        return model.Tenant is not null ? TenantUpsertAction(model, shape)
            : shape.Assignable.Count == 0 ? "DO NOTHING"
            : "DO UPDATE SET " + string.Join(", ",
                shape.Assignable.Select(static column => column.SqlName + " = EXCLUDED." + column.SqlName));
    }

    private static string RecordInterface(SqlRecordModel model) {
        if (!model.HasKey) return $"global::Elarion.Sql.ISqlRecord<{model.TypeName}>";

        var shape = new KeyShape(model);
        return (shape.Version is null
                   ? $"global::Elarion.Sql.ISqlKeyedRecord<{model.TypeName}, {shape.KeyTypeFqn}>"
                   : $"global::Elarion.Sql.ISqlVersionedRecord<{model.TypeName}, {shape.KeyTypeFqn}, {shape.Version.PropertyTypeFqn}>")
               + ConflictInterfaces(model, shape);
    }

    private static void EmitKeyConstants(StringBuilder builder, SqlRecordModel model) {
        var shape = new KeyShape(model);
        var table = model.TableName;
        var select = $"SELECT {AllColumns(model)} FROM {table}";
        var deleteByKey = $"DELETE FROM {table} WHERE {shape.KeyPredicate}";

        Constant("The find by key (ADR-0137).", "FindByKey", $"{select} WHERE {shape.KeyPredicate}");
        var (arrayText, listPrefix, listSuffix) =
            KeysTexts(select, shape.Keys, string.Join(", ", shape.Keys.Select(static key => key.SqlName)),
                shape.TenantPredicate);
        Constant("The rows by keys on PostgreSQL: one array parameter per key column, in key order (ADR-0157).",
            "FindByKeys", arrayText);
        Constant("The rows by keys elsewhere, up to the expanded list of keys.", "FindByKeysListPrefix", listPrefix);
        Constant("The rows by keys elsewhere, after the expanded list of keys.", "FindByKeysListSuffix", listSuffix);
        Constant("Whether a row has the key: tells a changed row from a missing one, on the failure path only.",
            "ExistsByKey", $"SELECT 1 FROM {table} WHERE {shape.KeyPredicate}");
        Constant("The delete by key; compares no version.", "DeleteByKey", deleteByKey);

        if (shape.Version is not null) {
            Constant("The delete of a row at the version it was read at.", "DeleteByKeyAndVersion",
                $"DELETE FROM {table} WHERE {shape.KeyAndVersionPredicate}");
            if (shape.HasRowUpdate)
                Constant("The whole-row update of a row at the version it was read at, reading the row back.",
                    "UpdateByKeyAndVersion",
                    $"UPDATE {table} SET {shape.AssignmentList(shape.Assignable)} WHERE {shape.KeyAndVersionPredicate}"
                    + shape.Returning);
        }
        else if (shape.Assignable.Count > 0) {
            Constant("The whole-row overwrite by key, whatever was written since the row was read.", "OverwriteByKey",
                $"UPDATE {table} SET {shape.AssignmentList(shape.Assignable)} WHERE {shape.KeyPredicate}"
                + (shape.HasGenerated ? shape.Returning : ""));
        }

        if (shape.HasInsertOrGet)
            Constant("The insert that leaves a row with the same key as it is, reading the inserted row back (ADR-0173).",
                "InsertOrGet", InsertSql(model) + $" ON CONFLICT ({shape.ConflictTarget}) DO NOTHING" + shape.Returning);

        if (shape.HasUpsert) {
            var conflict = $"ON CONFLICT ({shape.ConflictTarget}) " + UpsertAction(model, shape);
            Constant("The conflict clause of the upserts: the row with the same key is replaced.", "UpsertConflict", conflict);
            Constant("The order in which an upsert of many rows writes them, so that two of them cannot deadlock (ADR-0289).",
                "UpsertManyOrder", $"ORDER BY {shape.ConflictTarget}");
            Constant("The insert that replaces the row with the same key.", "Upsert",
                InsertSql(model) + " " + conflict + (shape.HasGenerated ? shape.Returning : ""));
        }

        if (shape.Assignable.Count == 0) return;

        Constant("The partial update up to its assignments.", "PartialUpdatePrefix", $"UPDATE {table} SET ");
        Constant("The partial update by key after its assignments.", "PartialUpdateByKeySuffix",
            (shape.Increment is null ? "" : ", " + shape.Increment) + $" WHERE {shape.KeyPredicate}");
        if (shape.Version is not null)
            Constant("The partial update of a row at the version it was read at, after its assignments.",
                "PartialUpdateByKeyAndVersionSuffix",
                (shape.Increment is null ? "" : ", " + shape.Increment)
                + $" WHERE {shape.KeyAndVersionPredicate}{shape.Returning}");

        void Constant(string summary, string name, string text) {
            builder.AppendLine();
            builder.AppendLine($"    /// <summary>{summary}</summary>");
            builder.AppendLine($"    public const string {name} = {SourceLiterals.String(text)};");
        }
    }

    private static void EmitKeyBinders(StringBuilder builder, SqlRecordModel model, SqlProviderKind provider) {
        var shape = new KeyShape(model);
        var type = model.TypeFqn;

        builder.AppendLine($$"""

                                 /// <summary>Binds the parameters of a whole-row update: every column that is not [SqlGenerated], and the key and version.</summary>
                                 public void BindUpdateParameters({{Command}} command, {{type}} row) {
                             """);
        EmitBindBody(builder,
            InPlaceholderOrder(
                model.Columns.Where(static column => !column.IsGenerated || column.IsKey || column.IsVersion),
                "SET " + shape.AssignmentList(shape.Assignable) + " WHERE "
                + (shape.KeyAndVersionPredicate ?? shape.KeyPredicate)),
            provider, "row");
        builder.AppendLine($$"""
                                 }

                                 /// <summary>Binds the key columns of <paramref name="key"/>.</summary>
                                 public static void BindKey({{Command}} command, in {{shape.KeyTypeFqn}} key) {
                             """);
        EmitBindBody(builder, shape.Keys, provider, "key");
        builder.AppendLine("    }");

        // The rows by keys (ADR-0157): a statement object the generated FindManyAsync passes to the shared helper.
        builder.AppendLine($$"""

                                 /// <summary>The rows-by-keys statement of <see cref="{{type}}"/> (ADR-0157), for <c>FindManyAsync</c>.</summary>
                                 public static global::Elarion.Sql.SqlKeysStatement<{{shape.KeyTypeFqn}}> KeysStatement { get; } = new RowsByKeys(FindByKeys, FindByKeysListPrefix, FindByKeysListSuffix);

                                 // The texts vary: the rows by keys, and the delete and the update of many rows by key (ADR-0175).
                                 private sealed class RowsByKeys : global::Elarion.Sql.SqlKeysStatement<{{shape.KeyTypeFqn}}> {
                                     public RowsByKeys(string arrayCommandText, string listPrefix, string listSuffix)
                                         : base(arrayCommandText, listPrefix, listSuffix, {{shape.Keys.Count}}) {
                                     }
                             """);
        EmitKeysBinders(builder, shape.KeyTypeFqn,
            [.. shape.Keys.Select(static key => (key, key.PropertyName))], provider, "        ",
            shape.Keys.Count == 1 ? shape.Keys[0].PropertyTypeFqn : null);
        builder.AppendLine("    }");

        if (shape.Version is not null) {
            builder.AppendLine($$"""

                                     /// <summary>Binds the key columns and the version of <paramref name="row"/>.</summary>
                                     public void BindKeyAndVersion({{Command}} command, {{type}} row) {
                                 """);
            EmitBindBody(builder,
                InPlaceholderOrder(model.Columns.Where(static column => column.IsKey || column.IsVersion),
                    shape.KeyAndVersionPredicate!),
                provider, "row");
            builder.AppendLine("    }");
        }

        // A JSON column is assigned through the record's static Set class, so its value is serialized by the
        // shared instance, as the self-mapping path does.
        foreach (var column in shape.Assignable.Where(static column => column.Kind == ColumnKind.Json))
            builder.AppendLine($$"""

                                     /// <summary>The value an assignment of <c>{{column.ColumnName}}</c> binds.</summary>
                                     internal object Serialize{{column.Name}}({{column.PropertyTypeFqn}} value) =>
                                         {{BindExpression(column, "value")}};
                                 """);
    }

    private static void EmitKeyType(StringBuilder builder, SqlRecordModel model) {
        var shape = new KeyShape(model);
        var parameters = string.Join(", ", shape.Keys.Select(static key => key.PropertyTypeFqn + " " + key.PropertyName));
        builder.AppendLine($$"""

                             /// <summary>
                             /// The key of <see cref="{{model.TypeFqn}}"/>, created with <c>{{model.TypeName}}.ByKey(…)</c> and passed to the
                             /// key statements (ADR-0137). A struct, so a key costs no allocation.
                             /// </summary>
                             {{model.Accessibility}} readonly record struct {{shape.KeyTypeName}}({{parameters}});
                             """);
    }

    private static void EmitKeyedRecordMembers(
        StringBuilder builder, SqlRecordModel model, string mapperRef, SqlProviderKind provider) {
        var shape = new KeyShape(model);
        var self = model.TypeName;
        var keyed = $"global::Elarion.Sql.ISqlKeyedRecord<{self}, {shape.KeyTypeFqn}>";
        var parameters = string.Join(", ",
            shape.Keys.Select(static key => key.PropertyTypeFqn + " " + ParameterName(key.PropertyName)));
        var arguments = string.Join(", ", shape.Keys.Select(static key => ParameterName(key.PropertyName)));
        var rowKey = string.Join(", ", shape.Keys.Select(static key => "row." + key.PropertyName));

        builder.AppendLine($$"""

                                 /// <summary>The key of the row with these values, for the key statements (<c>FindAsync</c>, <c>DeleteAsync</c>, <c>UpdateAsync</c>).</summary>
                                 public static {{shape.KeyTypeFqn}} ByKey({{parameters}}) => new({{arguments}});

                                 {{(shape.Keys.Count == 1 ? ByKeysMember(shape) : "")}}
                                 static {{shape.KeyTypeFqn}} {{keyed}}.KeyOf({{self}} row) => new({{rowKey}});

                                 static void {{keyed}}.BindKey({{Command}} command, in {{shape.KeyTypeFqn}} key) =>
                                     {{mapperRef}}.BindKey(command, in key);

                                 static void {{keyed}}.BindUpdateParameters({{Command}} command, {{self}} row) =>
                                     {{mapperRef}}.Instance.BindUpdateParameters(command, row);
                             """);

        builder.AppendLine();
        builder.AppendLine($"    static string {keyed}.AssignableColumn(int index) => index switch {{");
        for (var i = 0; i < shape.Assignable.Count; i++)
            builder.AppendLine($"        {i} => {mapperRef}.Columns.{shape.Assignable[i].Name},");

        builder.AppendLine("        _ => throw new global::System.ArgumentOutOfRangeException(nameof(index))");
        builder.AppendLine("    };");

        if (shape.Version is { } version) {
            var versioned =
                $"global::Elarion.Sql.ISqlVersionedRecord<{self}, {shape.KeyTypeFqn}, {version.PropertyTypeFqn}>";
            var comparison = version.ReadTypeFqn == "byte[]" && version.Kind == ColumnKind.Scalar
                ? $"global::System.MemoryExtensions.SequenceEqual(new global::System.ReadOnlySpan<byte>(row.{version.PropertyName}), version)"
                : $"global::System.Collections.Generic.EqualityComparer<{version.PropertyTypeFqn}>.Default.Equals(row.{version.PropertyName}, version)";
            builder.AppendLine($$"""

                                     static void {{versioned}}.BindKeyAndVersion({{Command}} command, {{self}} row) =>
                                         {{mapperRef}}.Instance.BindKeyAndVersion(command, row);

                                     static bool {{versioned}}.HasVersion({{self}} row, {{version.PropertyTypeFqn}} version) =>
                                         {{comparison}};
                                 """);
        }

        if (shape.Assignable.Count == 0) return;

        builder.AppendLine($$"""

                                 /// <summary>
                                 /// One assignment per column that is neither part of the key, nor [SqlGenerated], nor the version, for the
                                 /// partial update by key: <c>UpdateAsync({{self}}.ByKey(…), {{self}}.Set.Column(value), …)</c> (ADR-0137).
                                 /// </summary>
                                 public static class Set {
                             """);
        var index = 0;
        foreach (var group in Groups(shape.Assignable)) {
            var column = group[0];
            if (index > 0) builder.AppendLine();
            if (column.MemberName is null) {
                var configure = NpgsqlParameterType(column, provider, "npgsql") is { } assignment
                    ? $", static parameter => {{ if (parameter is global::Npgsql.NpgsqlParameter npgsql) {assignment} }}"
                    : "";
                var value = column.Kind == ColumnKind.Json
                    ? $"{mapperRef}.Instance.Serialize{column.Name}(value)"
                    : column.Kind == ColumnKind.Scalar && ToProvider(column, "value") == "value"
                        ? "value"
                        : BindExpression(column, "value");
                builder.AppendLine($"        /// <summary>Assigns <c>{column.ColumnName}</c>.</summary>");
                builder.AppendLine(
                    $"        public static global::Elarion.Sql.SqlAssignment<{self}> {column.PropertyName}({column.PropertyTypeFqn} value) =>");
                builder.AppendLine($"            new({index}, {value}{configure});");
            }
            else {
                // A flattened value object assigns all of its columns at once (spec 0017).
                var cases = group
                    .Select((member, offset) => NpgsqlParameterType(member, provider, "npgsql") is { } assignment
                        ? $"case {offset}: {assignment} break;"
                        : null)
                    .Where(static text => text is not null)
                    .ToList();
                var configure = cases.Count == 0
                    ? ""
                    : $", static (parameter, offset) => {{ if (parameter is global::Npgsql.NpgsqlParameter npgsql) switch (offset) {{ {string.Join(" ", cases)} }} }}";
                var values = string.Join(", ", group.Select(static member => BindMember(member, "value")));
                var groupType = column.GroupTypeFqn + (column.GroupIsNullable ? "?" : "");
                builder.AppendLine(
                    $"        /// <summary>Assigns <c>{string.Join("</c>, <c>", group.Select(static member => member.ColumnName))}</c>.</summary>");
                builder.AppendLine(
                    $"        public static global::Elarion.Sql.SqlAssignment<{self}> {column.PropertyName}({groupType} value) =>");
                builder.AppendLine(
                    $"            global::Elarion.Sql.SqlAssignment<{self}>.OfColumns({index}, new object?[] {{ {values} }}{configure});");
            }

            index += group.Count;
        }

        builder.AppendLine("    }");
    }

    private static void EmitKeyStatements(StringBuilder builder, SqlRecordModel model, string mapperRef) {
        var shape = new KeyShape(model);
        var type = model.TypeFqn;
        var key = shape.KeyTypeFqn;
        var helper = "global::Elarion.Sql.SqlKeyStatements";
        var keyArgs = $"{type}, {key}";
        var result = $"global::Elarion.Abstractions.Result<{type}>";
        var assignment = $"global::Elarion.Sql.SqlAssignment<{type}>";
        var assignments = $"global::System.Collections.Generic.IReadOnlyList<{assignment}>";
        const string mode = "global::Elarion.Abstractions.Coordination.RowLockMode";
        var rows = $"global::System.Collections.Generic.List<{type}>";
        var keys = $"global::System.Collections.Generic.IEnumerable<{key}>";
        string ValueTask(string t) => $"global::System.Threading.Tasks.ValueTask<{t}>";
        var unique = model.UniqueMappings.Count > 0;

        // A write of a record with [SqlUnique] answers a mapped violation as the declared error built from the row.
        string UniqueFromValue(string name, string valueFqn, string parameters, string call) {
            var union = UniqueResult(model, valueFqn);
            return $"public static async {ValueTask(union)} {name}(this {parameters}) {{\n"
                   + $"        var (value, violated) = await {call}.ConfigureAwait(false);\n"
                   + UniqueSwitch(model, union, $"{union}.IUnionMembers.Create(value)") + "\n    }";
        }

        string UniqueFromResult(string name, string parameters, string call) {
            var union = UniqueResult(model, type);
            return $"public static async {ValueTask(union)} {name}(this {parameters}) {{\n"
                   + $"        var (value, violated) = await {call}.ConfigureAwait(false);\n"
                   + UniqueSwitch(model, union,
                       $"value.IsSuccess ? {union}.IUnionMembers.Create(value.Value) : {union}.IUnionMembers.Create(value.Error)")
                   + "\n    }";
        }

        builder.AppendLine($$"""

                             /// <summary>
                             /// The key statements of <see cref="{{type}}"/> on <see cref="global::Elarion.Sql.ISqlStatementSession"/> (ADR-0137): every one runs on
                             /// the session's connection and joins its transaction. The only predicate is the key, with the version.
                             /// </summary>
                             {{model.Accessibility}} static class {{model.TypeName}}SqlKeyStatements {
                                 /// <summary>Loads the row with <paramref name="key"/>, or <see langword="null"/> when no row has it.</summary>
                                 public static {{ValueTask(type + "?")}} FindAsync(this {{Session}} session, {{key}} key, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.{{(model.IsValueTypeRecord ? "FindValueAsync" : "FindAsync")}}<{{keyArgs}}>(session, key, {{mapperRef}}.FindByKey, cancellationToken);

                                 /// <summary>
                                 /// Loads the row with <paramref name="key"/> and holds it with <paramref name="mode"/> until the session's
                                 /// transaction ends, or answers <see langword="null"/> when no row has it. Refused outside a transaction; on
                                 /// SQLite the transaction's write lock holds the row (ADR-0151).
                                 /// </summary>
                                 public static {{ValueTask(type + "?")}} FindAsync(this {{Session}} session, {{key}} key, {{mode}} mode, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.{{(model.IsValueTypeRecord ? "FindValueLockedAsync" : "FindLockedAsync")}}<{{keyArgs}}>(session, key, mode, {{mapperRef}}.FindByKey, cancellationToken);

                                 /// <summary>
                                 /// Deletes the row with <paramref name="key"/>, whatever its version, and answers whether a row was deleted.
                                 /// A missing row is not an error.
                                 /// </summary>
                                 public static {{ValueTask("bool")}} DeleteAsync(this {{Session}} session, {{key}} key, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.DeleteAsync<{{keyArgs}}>(session, key, {{mapperRef}}.DeleteByKey, cancellationToken);

                                 /// <summary>
                                 /// Loads the rows with <paramref name="keys"/> with one statement, in ascending key order; a key no row has is
                                 /// left out, a key given twice yields its row once, and no key sends no statement (ADR-0157).
                                 /// </summary>
                                 public static {{ValueTask(rows)}} FindManyAsync(this {{Session}} session, {{keys}} keys, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.FindManyAsync<{{keyArgs}}>(session, keys, {{mapperRef}}.KeysStatement, cancellationToken);

                                 /// <summary>
                                 /// Loads the rows with <paramref name="keys"/> and holds them with <paramref name="mode"/> until the session's
                                 /// transaction ends, taking them in ascending key order, so that two commands that lock overlapping sets never
                                 /// wait for each other. Refused outside a transaction; on SQLite the transaction's write lock holds the rows
                                 /// (ADR-0151, ADR-0157).
                                 /// </summary>
                                 public static {{ValueTask(rows)}} FindManyAsync(this {{Session}} session, {{keys}} keys, {{mode}} mode, {{Ct}} cancellationToken = default) =>
                                     {{helper}}.FindManyLockedAsync<{{keyArgs}}>(session, keys, mode, {{mapperRef}}.KeysStatement, cancellationToken);
                             """);

        if (shape.Assignable.Count > 0)
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Assigns the values to the row with <paramref name="key"/>{{(shape.Increment is null ? "" : " and increments its version")}}, and
                                     /// answers whether the row existed. Nothing is compared: a value computed from an earlier read can be stale.
                                     /// </summary>
                                     /// <exception cref="global::System.ArgumentException">No assignment, or a column assigned twice; before any statement is sent.</exception>
                                     public static {{ValueTask("bool")}} UpdateAsync(this {{Session}} session, {{key}} key, params {{assignment}}[] assignments) =>
                                         UpdateAsync(session, key, assignments, default({{Ct}}));

                                     /// <summary>The partial update by key, with a cancellation token: pass the assignments as a collection (<c>[a, b]</c>).</summary>
                                     public static {{ValueTask("bool")}} UpdateAsync(this {{Session}} session, {{key}} key, {{assignments}} assignments, {{Ct}} cancellationToken) =>
                                         {{helper}}.UpdateAsync<{{keyArgs}}>(session, key, assignments, {{mapperRef}}.PartialUpdatePrefix, {{mapperRef}}.PartialUpdateByKeySuffix, cancellationToken);
                                 """);

        if (shape.Version is { } version) {
            var versionArgs = $"{type}, {key}, {version.PropertyTypeFqn}";
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Loads the row with <paramref name="key"/> when it is at <paramref name="expectedVersion"/>, the version the
                                     /// caller's screen showed: the row, a conflict error with the code <c>concurrency.conflict</c> when its version
                                     /// differs, a not-found error when no row has the key.
                                     /// </summary>
                                     public static {{ValueTask(result)}} FindAsync(this {{Session}} session, {{key}} key, {{version.PropertyTypeFqn}} expectedVersion, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.FindAsync<{{versionArgs}}>(session, key, expectedVersion, {{mapperRef}}.FindByKey, cancellationToken);

                                     /// <summary>
                                     /// Loads the row with <paramref name="key"/>, holds it with <paramref name="mode"/> until the session's
                                     /// transaction ends, and compares its version with <paramref name="expectedVersion"/>: the row, a conflict
                                     /// error with the code <c>concurrency.conflict</c> when its version differs, a not-found error when no row
                                     /// has the key. Refused outside a transaction.
                                     /// </summary>
                                     public static {{ValueTask(result)}} FindAsync(this {{Session}} session, {{key}} key, {{version.PropertyTypeFqn}} expectedVersion, {{mode}} mode, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.FindLockedAsync<{{versionArgs}}>(session, key, expectedVersion, mode, {{mapperRef}}.FindByKey, cancellationToken);

                                     /// <summary>
                                     /// Deletes the stored row when it is at the version of <paramref name="row"/>: a conflict error with the code
                                     /// <c>concurrency.conflict</c> when it has another, a not-found error when no row has the key.
                                     /// </summary>
                                     public static {{ValueTask("global::Elarion.Abstractions.Result")}} DeleteAsync(this {{Session}} session, {{type}} row, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.DeleteAsync<{{versionArgs}}>(session, row, {{mapperRef}}.DeleteByKeyAndVersion, {{mapperRef}}.ExistsByKey, cancellationToken);
                                 """);

            if (shape.HasRowUpdate)
                builder.AppendLine($$"""

                                         /// <summary>
                                         /// Writes every column of <paramref name="row"/> that is neither key nor [SqlGenerated] to the stored row when
                                         /// it is at the row's version{{(shape.Increment is null ? "" : ", increments the version")}}, and returns the row as stored: a
                                         /// conflict error with the code <c>concurrency.conflict</c> when the stored row has another version, a not-found
                                         /// error when no row has the key.
                                         /// </summary>
                                         {{(unique
                                             ? UniqueFromResult("UpdateAsync", $"{Session} session, {type} row, {Ct} cancellationToken = default",
                                                 $"global::Elarion.Sql.SqlUniqueStatements.UpdateAsync<{versionArgs}>(session, row, {mapperRef}.UpdateByKeyAndVersion, {mapperRef}.ExistsByKey, {mapperRef}.UniqueConstraintNames, cancellationToken)")
                                             : $"public static {ValueTask(result)} UpdateAsync(this {Session} session, {type} row, {Ct} cancellationToken = default) =>\n        {helper}.UpdateAsync<{versionArgs}>(session, row, {mapperRef}.UpdateByKeyAndVersion, {mapperRef}.ExistsByKey, cancellationToken);")}}
                                     """);

            if (shape.Assignable.Count > 0)
                builder.AppendLine($$"""

                                         /// <summary>
                                         /// Assigns the values to the stored row when it is at the version of <paramref name="row"/>{{(shape.Increment is null ? "" : ", increments the version")}},
                                         /// and returns the row as stored: a conflict error with the code <c>concurrency.conflict</c> when the stored row has
                                         /// another version, a not-found error when no row has the key.
                                         /// </summary>
                                         /// <exception cref="global::System.ArgumentException">No assignment, or a column assigned twice; before any statement is sent.</exception>
                                         public static {{ValueTask(result)}} UpdateAsync(this {{Session}} session, {{type}} row, params {{assignment}}[] assignments) =>
                                             UpdateAsync(session, row, assignments, default({{Ct}}));

                                         /// <summary>The partial update of a row at its version, with a cancellation token: pass the assignments as a collection (<c>[a, b]</c>).</summary>
                                         public static {{ValueTask(result)}} UpdateAsync(this {{Session}} session, {{type}} row, {{assignments}} assignments, {{Ct}} cancellationToken) =>
                                             {{helper}}.UpdateAsync<{{versionArgs}}>(session, row, assignments, {{mapperRef}}.PartialUpdatePrefix, {{mapperRef}}.PartialUpdateByKeyAndVersionSuffix, {{mapperRef}}.ExistsByKey, cancellationToken);
                                     """);
        }
        else if (shape.Assignable.Count > 0) {
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Writes every column of <paramref name="row"/> that is neither key nor [SqlGenerated] to the row with its key,
                                     /// whatever was written since the row was read, and returns the row as stored; a not-found error when no row
                                     /// has the key. The record has no [SqlVersion], so nothing can tell that the row changed in between.
                                     /// </summary>
                                     {{(unique
                                         ? UniqueFromResult("OverwriteAsync", $"{Session} session, {type} row, {Ct} cancellationToken = default",
                                             $"global::Elarion.Sql.SqlUniqueStatements.OverwriteAsync<{keyArgs}>(session, row, {mapperRef}.OverwriteByKey, {(shape.HasGenerated ? "true" : "false")}, {mapperRef}.UniqueConstraintNames, cancellationToken)")
                                         : $"public static {ValueTask(result)} OverwriteAsync(this {Session} session, {type} row, {Ct} cancellationToken = default) =>\n        {helper}.OverwriteAsync<{keyArgs}>(session, row, {mapperRef}.OverwriteByKey, {(shape.HasGenerated ? "true" : "false")}, cancellationToken);")}}
                                 """);
        }

        if (shape.HasUpsert)
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Inserts <paramref name="row"/>, or, when a row with its key exists, writes every column that is not part of
                                     /// the key to it; returns the row as stored.
                                     /// </summary>
                                     {{(unique
                                         ? UniqueFromValue("UpsertAsync", type, $"{Session} session, {type} row, {Ct} cancellationToken = default",
                                             $"global::Elarion.Sql.SqlUniqueStatements.UpsertAsync<{keyArgs}>(session, row, {mapperRef}.Upsert, {(shape.HasGenerated ? "true" : "false")}, {mapperRef}.UniqueConstraintNames, cancellationToken)")
                                         : $"public static {ValueTask(type)} UpsertAsync(this {Session} session, {type} row, {Ct} cancellationToken = default) =>\n        {helper}.UpsertAsync<{keyArgs}>(session, row, {mapperRef}.Upsert, {(shape.HasGenerated ? "true" : "false")}, cancellationToken);")}}
                                 """);

        if (shape.HasInsertOrGet) {
            var insertOrGet = $"global::Elarion.Sql.SqlInsertOrGet<{type}>";
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Inserts <paramref name="row"/> unless a row with its key exists, and returns the row as stored with whether
                                     /// this call inserted it: <c>ON CONFLICT (key) DO NOTHING</c>, then the find by key when nothing was inserted
                                     /// (ADR-0173). A row with the same key is left as it is.
                                     /// </summary>
                                     {{(unique
                                         ? UniqueFromValue("InsertOrGetAsync", insertOrGet, $"{Session} session, {type} row, {Ct} cancellationToken = default",
                                             $"global::Elarion.Sql.SqlUniqueStatements.InsertOrGetAsync<{keyArgs}>(session, row, {mapperRef}.InsertOrGet, {mapperRef}.FindByKey, {mapperRef}.UniqueConstraintNames, cancellationToken)")
                                         : $"public static {ValueTask(insertOrGet)} InsertOrGetAsync(this {Session} session, {type} row, {Ct} cancellationToken = default) =>\n        {helper}.InsertOrGetAsync<{keyArgs}>(session, row, {mapperRef}.InsertOrGet, {mapperRef}.FindByKey, cancellationToken);")}}
                                 """);
        }

        builder.AppendLine("}");
    }

    /// <summary>The key factory of a set of rows, for a record whose key is one column (ADR-0157).</summary>
    private static string ByKeysMember(KeyShape shape) {
        var key = shape.Keys[0];
        return $$"""

                     /// <summary>The keys of the rows with these values, for <c>FindManyAsync</c> and <c>FindChildrenAsync</c>.</summary>
                     /// <remarks>The keys hold <paramref name="values"/> as they are when it is an array or a list, and bind them as the statement's array parameter on PostgreSQL.</remarks>
                     public static global::Elarion.Sql.SqlKeys<{{shape.KeyTypeFqn}}> ByKeys(global::System.Collections.Generic.IEnumerable<{{key.PropertyTypeFqn}}> values) =>
                         global::Elarion.Sql.SqlKeys<{{shape.KeyTypeFqn}}>.Of(values, static value => new {{shape.KeyTypeFqn}}(value));

                 """;
    }

    /// <summary>
    /// The texts of a statement by a set of keys (ADR-0157): on PostgreSQL one array parameter per key column, named like
    /// the column; elsewhere the text before and after an expanded list of keys. Ordered by <paramref name="orderBy"/>.
    /// </summary>
    private static (string Array, string ListPrefix, string ListSuffix) KeysTexts(
        string select, IReadOnlyList<ColumnModel> columns, string? orderBy, string tenant = "") {
        // A tenant-scoped record's tenant predicate follows the keys (ADR-0190).
        var order = tenant + (string.IsNullOrEmpty(orderBy) ? "" : " ORDER BY " + orderBy);
        if (columns.Count == 1) {
            var column = columns[0].SqlName;
            return ($"{select} WHERE {column} = ANY(@{columns[0].Parameter}){order}", $"{select} WHERE {column} IN (", ")" + order);
        }

        var names = string.Join(", ", columns.Select(static column => column.SqlName));
        var arrays = string.Join(", ", columns.Select(static column => "@" + column.Parameter));
        return ($"{select} WHERE ({names}) IN (SELECT * FROM unnest({arrays})){order}",
            $"{select} WHERE ({names}) IN (VALUES ", ")" + order);
    }

    /// <summary>
    /// The binder of the keys a one-column key's <c>ByKeys</c> made (ADR-0179): the values they were made of are the
    /// array parameter as they are when the column binds its value unconverted, else they are converted into one array;
    /// keys made another way bind through the span.
    /// </summary>
    private static void EmitKeyValuesBinder(
        StringBuilder builder, string keyTypeFqn, ColumnModel column, string valueTypeFqn, SqlProviderKind provider,
        string indent) {
        var asIs = ToProvider(column, "value") == "value" && column.ReadTypeFqn == valueTypeFqn;
        builder.AppendLine();
        builder.AppendLine($"{indent}public override void BindArrays({Command} command, global::Elarion.Sql.SqlKeys<{keyTypeFqn}> keys) {{");
        builder.AppendLine($"{indent}    if (!keys.TryGetValues<{valueTypeFqn}>(out var values)) {{");
        builder.AppendLine($"{indent}        base.BindArrays(command, keys);");
        builder.AppendLine($"{indent}        return;");
        builder.AppendLine($"{indent}    }}");
        builder.AppendLine();
        if (!asIs) {
            builder.AppendLine($"{indent}    var values0 = {NewArray(column.ReadTypeFqn, "values.Count")};");
            builder.AppendLine($"{indent}    for (var i = 0; i < values0.Length; i++) values0[i] = {ToProvider(column, "values[i]")};");
        }

        builder.AppendLine($"{indent}    var parameter0 = command.CreateParameter();");
        builder.AppendLine($"{indent}    parameter0.ParameterName = {SourceLiterals.String(column.Parameter)};");
        if (NpgsqlArrayParameterType(column, provider, "npgsql0") is { } assignment)
            builder.AppendLine($"{indent}    if (parameter0 is global::Npgsql.NpgsqlParameter npgsql0) {assignment}");
        // The values are an array or a List<T>, both of which the provider binds as an array.
        builder.AppendLine($"{indent}    parameter0.Value = {(asIs ? "values" : "values0")};");
        builder.AppendLine($"{indent}    command.Parameters.Add(parameter0);");
        builder.AppendLine($"{indent}}}");
    }

    /// <summary>
    /// The binders of a statement by a set of keys: <paramref name="columns"/> are the columns the statement compares,
    /// each with the member of the key struct that holds its value, bound by the column's own conversion. A one-column
    /// key also binds the values its <c>ByKeys</c> holds, of <paramref name="valueTypeFqn"/>.
    /// </summary>
    private static void EmitKeysBinders(
        StringBuilder builder, string keyTypeFqn, IReadOnlyList<(ColumnModel Column, string Member)> columns,
        SqlProviderKind provider, string indent, string? valueTypeFqn) {
        builder.AppendLine();
        builder.AppendLine($"{indent}public override void BindArrays({Command} command, global::System.ReadOnlySpan<{keyTypeFqn}> keys) {{");
        for (var c = 0; c < columns.Count; c++) {
            var (column, member) = columns[c];
            builder.AppendLine($"{indent}    var values{c} = {NewArray(column.ReadTypeFqn, "keys.Length")};");
            builder.AppendLine($"{indent}    for (var i = 0; i < keys.Length; i++) values{c}[i] = {ToProvider(column, "keys[i]." + member)};");
            builder.AppendLine($"{indent}    var parameter{c} = command.CreateParameter();");
            builder.AppendLine($"{indent}    parameter{c}.ParameterName = {SourceLiterals.String(column.Parameter)};");
            if (NpgsqlArrayParameterType(column, provider, "npgsql" + c) is { } assignment)
                builder.AppendLine($"{indent}    if (parameter{c} is global::Npgsql.NpgsqlParameter npgsql{c}) {assignment}");
            builder.AppendLine($"{indent}    parameter{c}.Value = values{c};");
            builder.AppendLine($"{indent}    command.Parameters.Add(parameter{c});");
        }

        builder.AppendLine($"{indent}}}");
        if (columns.Count == 1 && valueTypeFqn is not null) EmitKeyValuesBinder(builder, keyTypeFqn, columns[0].Column, valueTypeFqn, provider, indent);

        builder.AppendLine();
        builder.AppendLine($"{indent}public override void BindList({Command} command, global::System.ReadOnlySpan<{keyTypeFqn}> keys) {{");
        builder.AppendLine($"{indent}    for (var i = 0; i < keys.Length; i++) {{");
        for (var c = 0; c < columns.Count; c++) {
            var (column, member) = columns[c];
            builder.AppendLine($"{indent}        var parameter{c} = command.CreateParameter();");
            builder.AppendLine($"{indent}        parameter{c}.ParameterName = ListParameterName(i, {c});");
            if (NpgsqlParameterType(column, provider, "npgsql" + c) is { } assignment)
                builder.AppendLine($"{indent}        if (parameter{c} is global::Npgsql.NpgsqlParameter npgsql{c}) {assignment}");
            builder.AppendLine($"{indent}        parameter{c}.Value = {ToProvider(column, "keys[i]." + member)};");
            builder.AppendLine($"{indent}        command.Parameters.Add(parameter{c});");
        }

        builder.AppendLine($"{indent}    }}");
        builder.AppendLine($"{indent}}}");
    }

    /// <summary><c>new T[length]</c>, also for an element type that is itself an array (<c>new byte[length][]</c>).</summary>
    private static string NewArray(string elementTypeFqn, string length) {
        return elementTypeFqn.EndsWith("[]", StringComparison.Ordinal)
            ? $"new {elementTypeFqn.Substring(0, elementTypeFqn.Length - 2)}[{length}][]"
            : $"new {elementTypeFqn}[{length}]";
    }

    /// <summary>The Npgsql type of an array parameter of a column's values: the column's own type, as an array.</summary>
    private static string? NpgsqlArrayParameterType(ColumnModel column, SqlProviderKind provider, string parameter) {
        if (provider != SqlProviderKind.Npgsql) return null;

        if (column.DataTypeName is { } dataTypeName)
            return $"{parameter}.DataTypeName = {SourceLiterals.String(dataTypeName + "[]")};";

        return column.NpgsqlDbType is { } npgsqlDbType
            ? $"{parameter}.NpgsqlDbType = global::NpgsqlTypes.NpgsqlDbType.Array | global::NpgsqlTypes.NpgsqlDbType.{npgsqlDbType};"
            : null;
    }

    private static string ParameterName(string propertyName) {
        var name = propertyName.Length == 1
            ? propertyName.ToLowerInvariant()
            : char.ToLowerInvariant(propertyName[0]) + propertyName.Substring(1);
        return SyntaxFacts.IsReservedKeyword(SyntaxFacts.GetKeywordKind(name)) ? "@" + name : name;
    }
}
