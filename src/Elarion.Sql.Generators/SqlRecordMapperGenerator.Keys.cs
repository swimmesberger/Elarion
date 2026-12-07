using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis.CSharp;

namespace Elarion.Sql.Generators;

// The key statements of a record with [SqlKey] (ADR-0137): the statement texts and binders on the mapper, the key
// struct, the members of the record's partial (ByKey, Set, the explicit ISqlKeyedRecord implementation), and the
// typed extension methods on ISqlSession. The only predicate written here is the key, with the version.
public sealed partial class SqlRecordMapperGenerator {
    private const string Ct = "global::System.Threading.CancellationToken";
    private const string Session = "global::Elarion.Sql.ISqlSession";
    private const string Command = "global::System.Data.Common.DbCommand";

    /// <summary>The facts about a keyed record that every part of the emission needs.</summary>
    private sealed class KeyShape {
        public KeyShape(SqlRecordModel model) {
            Keys = [.. model.Columns.Where(static column => column.IsKey)];
            Version = model.Columns.FirstOrDefault(static column => column.IsVersion);
            Assignable = [
                .. model.Columns.Where(static column => !column.IsKey && !column.IsGenerated && !column.IsVersion)
            ];
            HasGenerated = model.Columns.Any(static column => column.IsGenerated);
            KeyPredicate = string.Join(" AND ", Keys.Select(static key => key.ColumnName + " = @" + key.ColumnName));
            if (Version is not null) VersionPredicate = Version.ColumnName + " = @" + Version.ColumnName;

            if (Version is { IsGenerated: false })
                Increment = Version.ColumnName + " = " + Version.ColumnName + " + 1";

            Returning = " RETURNING " + AllColumns(model);
            KeyTypeName = model.TypeName + "SqlKey";
            KeyTypeFqn = model.Namespace.Length == 0
                ? "global::" + KeyTypeName
                : "global::" + model.Namespace + "." + KeyTypeName;
        }

        public List<ColumnModel> Keys { get; }

        public ColumnModel? Version { get; }

        // Neither key, nor generated, nor the version: the SET list of a whole-row update and the columns of Set.
        public List<ColumnModel> Assignable { get; }

        public bool HasGenerated { get; }

        public string KeyPredicate { get; }

        public string? VersionPredicate { get; }

        // "version = version + 1" for a numeric version; null for none or one the database maintains.
        public string? Increment { get; }

        public string Returning { get; }

        public string KeyTypeName { get; }

        public string KeyTypeFqn { get; }

        // A whole-row update needs something to SET.
        public bool HasRowUpdate => Assignable.Count > 0 || Increment is not null;

        // An upsert inserts the key, so a key the database assigns has none (FR-024); a version has none either.
        public bool HasUpsert => Version is null && !Keys.Any(static key => key.IsGenerated);

        public string AssignmentList(IEnumerable<ColumnModel> columns) {
            var assignments = columns.Select(static column => column.ColumnName + " = @" + column.ColumnName).ToList();
            if (Increment is not null) assignments.Add(Increment);

            return string.Join(", ", assignments);
        }
    }

    private static string AllColumns(SqlRecordModel model) {
        return string.Join(", ", model.Columns.Select(static column => column.ColumnName));
    }

    /// <summary>The full-row INSERT over every column that is not [SqlGenerated].</summary>
    private static string InsertSql(SqlRecordModel model) {
        var written = model.Columns.Where(static column => !column.IsGenerated).ToList();
        if (written.Count == 0) return $"INSERT INTO {model.TableName} DEFAULT VALUES";

        return $"INSERT INTO {model.TableName} ({string.Join(", ", written.Select(static c => c.ColumnName))}) "
               + $"VALUES ({string.Join(", ", written.Select(static c => "@" + c.ColumnName))})";
    }

    private static string RecordInterface(SqlRecordModel model) {
        if (!model.HasKey) return $"global::Elarion.Sql.ISqlRecord<{model.TypeName}>";

        var shape = new KeyShape(model);
        return shape.Version is null
            ? $"global::Elarion.Sql.ISqlKeyedRecord<{model.TypeName}, {shape.KeyTypeFqn}>"
            : $"global::Elarion.Sql.ISqlVersionedRecord<{model.TypeName}, {shape.KeyTypeFqn}, {shape.Version.PropertyTypeFqn}>";
    }

    private static void EmitKeyConstants(StringBuilder builder, SqlRecordModel model) {
        var shape = new KeyShape(model);
        var table = model.TableName;
        var select = $"SELECT {AllColumns(model)} FROM {table}";
        var deleteByKey = $"DELETE FROM {table} WHERE {shape.KeyPredicate}";

        Constant("The find by key (ADR-0137).", "FindByKey", $"{select} WHERE {shape.KeyPredicate}");
        Constant("Whether a row has the key: tells a changed row from a missing one, on the failure path only.",
            "ExistsByKey", $"SELECT 1 FROM {table} WHERE {shape.KeyPredicate}");
        Constant("The delete by key; compares no version.", "DeleteByKey", deleteByKey);

        if (shape.Version is not null) {
            Constant("The delete of a row at the version it was read at.", "DeleteByKeyAndVersion",
                $"{deleteByKey} AND {shape.VersionPredicate}");
            if (shape.HasRowUpdate)
                Constant("The whole-row update of a row at the version it was read at, reading the row back.",
                    "UpdateByKeyAndVersion",
                    $"UPDATE {table} SET {shape.AssignmentList(shape.Assignable)} WHERE {shape.KeyPredicate} "
                    + $"AND {shape.VersionPredicate}{shape.Returning}");
        }
        else if (shape.Assignable.Count > 0) {
            Constant("The whole-row overwrite by key, whatever was written since the row was read.", "OverwriteByKey",
                $"UPDATE {table} SET {shape.AssignmentList(shape.Assignable)} WHERE {shape.KeyPredicate}"
                + (shape.HasGenerated ? shape.Returning : ""));
        }

        if (shape.HasUpsert) {
            var conflict = $" ON CONFLICT ({string.Join(", ", shape.Keys.Select(static key => key.ColumnName))}) ";
            var action = shape.Assignable.Count == 0
                ? "DO NOTHING"
                : "DO UPDATE SET " + string.Join(", ",
                    shape.Assignable.Select(static column => column.ColumnName + " = EXCLUDED." + column.ColumnName));
            Constant("The insert that replaces the row with the same key.", "Upsert",
                InsertSql(model) + conflict + action + (shape.HasGenerated ? shape.Returning : ""));
        }

        if (shape.Assignable.Count == 0) return;

        Constant("The partial update up to its assignments.", "PartialUpdatePrefix", $"UPDATE {table} SET ");
        Constant("The partial update by key after its assignments.", "PartialUpdateByKeySuffix",
            (shape.Increment is null ? "" : ", " + shape.Increment) + $" WHERE {shape.KeyPredicate}");
        if (shape.Version is not null)
            Constant("The partial update of a row at the version it was read at, after its assignments.",
                "PartialUpdateByKeyAndVersionSuffix",
                (shape.Increment is null ? "" : ", " + shape.Increment)
                + $" WHERE {shape.KeyPredicate} AND {shape.VersionPredicate}{shape.Returning}");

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
            [.. model.Columns.Where(static column => !column.IsGenerated || column.IsKey || column.IsVersion)],
            provider, "row");
        builder.AppendLine($$"""
                                 }

                                 /// <summary>Binds the key columns of <paramref name="key"/>.</summary>
                                 public static void BindKey({{Command}} command, in {{shape.KeyTypeFqn}} key) {
                             """);
        EmitBindBody(builder, shape.Keys, provider, "key");
        builder.AppendLine("    }");

        if (shape.Version is not null) {
            builder.AppendLine($$"""

                                     /// <summary>Binds the key columns and the version of <paramref name="row"/>.</summary>
                                     public void BindKeyAndVersion({{Command}} command, {{type}} row) {
                                 """);
            EmitBindBody(builder, [.. model.Columns.Where(static column => column.IsKey || column.IsVersion)],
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
        string ValueTask(string t) => $"global::System.Threading.Tasks.ValueTask<{t}>";

        builder.AppendLine($$"""

                             /// <summary>
                             /// The key statements of <see cref="{{type}}"/> on <see cref="global::Elarion.Sql.ISqlSession"/> (ADR-0137): every one runs on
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
                                         public static {{ValueTask(result)}} UpdateAsync(this {{Session}} session, {{type}} row, {{Ct}} cancellationToken = default) =>
                                             {{helper}}.UpdateAsync<{{versionArgs}}>(session, row, {{mapperRef}}.UpdateByKeyAndVersion, {{mapperRef}}.ExistsByKey, cancellationToken);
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
                                     public static {{ValueTask(result)}} OverwriteAsync(this {{Session}} session, {{type}} row, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.OverwriteAsync<{{keyArgs}}>(session, row, {{mapperRef}}.OverwriteByKey, {{(shape.HasGenerated ? "true" : "false")}}, cancellationToken);
                                 """);
        }

        if (shape.HasUpsert)
            builder.AppendLine($$"""

                                     /// <summary>
                                     /// Inserts <paramref name="row"/>, or, when a row with its key exists, writes every column that is not part of
                                     /// the key to it; returns the row as stored.
                                     /// </summary>
                                     public static {{ValueTask(type)}} UpsertAsync(this {{Session}} session, {{type}} row, {{Ct}} cancellationToken = default) =>
                                         {{helper}}.UpsertAsync<{{keyArgs}}>(session, row, {{mapperRef}}.Upsert, {{(shape.HasGenerated ? "true" : "false")}}, cancellationToken);
                                 """);

        builder.AppendLine("}");
    }

    private static string ParameterName(string propertyName) {
        var name = propertyName.Length == 1
            ? propertyName.ToLowerInvariant()
            : char.ToLowerInvariant(propertyName[0]) + propertyName.Substring(1);
        return SyntaxFacts.IsReservedKeyword(SyntaxFacts.GetKeywordKind(name)) ? "@" + name : name;
    }
}
