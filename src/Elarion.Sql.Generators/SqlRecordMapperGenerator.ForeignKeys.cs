using System.Collections.Immutable;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Sql.Generators;

// The foreign keys of a record with [SqlForeignKey] (ADR-0157): each is resolved against the parent record of the same
// project once every record's columns are final (a record from the schema learns its key from the snapshot), checked
// against the parent's key and, with a current snapshot, against the parent's key column; then emitted into the child's
// partial as {Record}.ForeignKeys.{Name}, the statement that loads the children of a set of parents and groups them.
public sealed partial class SqlRecordMapperGenerator {
    private const string SqlForeignKeyAttributeName = "Elarion.Sql.SqlForeignKeyAttribute";

    private static readonly DiagnosticDescriptor InvalidForeignKey = new(
        "ELSQL035",
        "Invalid [SqlForeignKey]",
        "[SqlForeignKey] on '{0}.{1}' is not allowed: {2}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ForeignKeyTypeMismatch = new(
        "ELSQL036",
        "Foreign key does not match its parent key in the schema snapshot",
        "The foreign key '{0}' of '{1}' does not match the key it references: {2}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    /// <summary>One property marked <c>[SqlForeignKey]</c>: its parent, the name of its foreign key, and where it is.</summary>
    private sealed record ForeignKeyDeclaration(string PropertyName, string ParentTypeFqn, string Name, LocationInfo Location);

    /// <summary>A column of a resolved foreign key, with the member of the parent's key struct it holds and its type.</summary>
    private sealed record ForeignKeyColumnModel(ColumnModel Column, string ParentMember, string ParentMemberTypeFqn);

    /// <summary>A foreign key resolved against its parent: what its emission needs.</summary>
    private sealed record ForeignKeyModel(
        string Name,
        string ParentTypeFqn,
        string ParentKeyTypeFqn,
        bool IsPublic,
        string ArrayText,
        string ListPrefix,
        string ListSuffix,
        EquatableArray<ForeignKeyColumnModel> Columns);

    /// <summary>The foreign keys of one record, ready to emit, and the diagnostics of the ones that are not.</summary>
    private sealed record ForeignKeysOutput(
        SqlRecordModel Child,
        SqlProviderKind Provider,
        EquatableArray<ForeignKeyModel> Keys,
        EquatableArray<DiagnosticInfo> Diagnostics);

    /// <summary>The properties of a type marked <c>[SqlForeignKey]</c>, in declaration order, base types first.</summary>
    private static EquatableArray<ForeignKeyDeclaration> ReadForeignKeys(INamedTypeSymbol type) {
        var declarations = ImmutableArray.CreateBuilder<ForeignKeyDeclaration>();
        foreach (var property in CandidateProperties(type))
        foreach (var attribute in property.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != SqlForeignKeyAttributeName) continue;
            if (attribute.ConstructorArguments.Length == 0
                || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol { TypeKind: not TypeKind.Error } parent)
                continue;

            var name = parent.Name;
            foreach (var argument in attribute.NamedArguments)
                if (argument.Key == "Name" && argument.Value.Value is string given)
                    name = given;

            declarations.Add(new ForeignKeyDeclaration(
                property.Name, parent.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), name,
                LocationInfo.From(property)));
        }

        return declarations.ToImmutable().ToEquatableArray();
    }

    /// <summary>
    /// The foreign keys of <paramref name="child"/> against every record of the project: each group of declarations
    /// with one name is one foreign key, valid when its parent is a keyed record of the project and its columns have the
    /// types and the storage of the parent's key columns, in order (ELSQL035); with a current snapshot, each column's
    /// type is the type of the key column it references (ELSQL036).
    /// </summary>
    private static ForeignKeysOutput ResolveForeignKeys(
        SqlRecordModel child, ImmutableArray<SqlRecordModel?> records, SchemaInput input, SqlProviderKind provider) {
        var diagnostics = new List<DiagnosticInfo>();
        var keys = new List<ForeignKeyModel>();
        var childKey = child.Columns.Where(static column => column.IsKey).ToList();
        var select = "SELECT " + AllColumns(child) + " FROM " + child.TableName;
        var orderBy = childKey.Count == 0 ? null : string.Join(", ", childKey.Select(static column => column.SqlName));

        foreach (var group in child.ForeignKeys.GroupBy(static declaration => declaration.Name, StringComparer.Ordinal)) {
            var declarations = group.ToList();
            var first = declarations[0];
            var reasons = new List<string>();

            if (!SyntaxFacts.IsValidIdentifier(first.Name) || first.Name == "ForeignKeys"
                                                            || SyntaxFacts.GetKeywordKind(first.Name) != SyntaxKind.None)
                reasons.Add("its name '" + first.Name + "' is not a member name the generator can write; give another Name");

            if (declarations.Select(static declaration => declaration.ParentTypeFqn).Distinct().Count() > 1)
                reasons.Add("the properties named '" + first.Name + "' reference different records; give each foreign key a Name of its own");

            var columns = new List<ColumnModel>();
            foreach (var declaration in declarations) {
                var column = child.Columns.FirstOrDefault(c => c.PropertyName == declaration.PropertyName && c.MemberName is null);
                if (column is null)
                    reasons.Add("'" + declaration.PropertyName + "' is not a column of its own: a foreign key is a mapped property "
                                + "that is not [SqlIgnore] and not a flattened value object");
                else if (column.Kind is ColumnKind.Json or ColumnKind.Array)
                    reasons.Add("'" + declaration.PropertyName + "' is " + (column.Kind == ColumnKind.Json ? "a JSON column" : "an array")
                                + ", and a key is neither");
                else if (column.ReadTypeFqn == "byte[]")
                    reasons.Add("'" + declaration.PropertyName + "' is binary, and children are grouped by comparing their keys");
                else
                    columns.Add(column);
            }

            var parent = records.FirstOrDefault(record => record?.TypeFqn == first.ParentTypeFqn);
            if (reasons.Count == 0 && parent is null)
                reasons.Add("'" + Show(first.ParentTypeFqn) + "' is not a [SqlRecord] of this project; a foreign key references "
                            + "a record whose table the project's schema snapshot holds");

            // A parent that cannot be emitted, or whose key is wrong, reports that itself.
            if (reasons.Count == 0 && parent is not null && (!parent.Emit || !parent.EmitSelfMapping
                                                             || (!parent.HasKey && parent.Columns.Any(static c => c.IsKey))))
                continue;

            var parentKey = parent?.Columns.Where(static column => column.IsKey).ToList() ?? [];
            if (reasons.Count == 0 && parentKey.Count == 0)
                reasons.Add("'" + Show(first.ParentTypeFqn) + "' has no [SqlKey]");

            if (reasons.Count == 0 && parentKey.Count != columns.Count)
                reasons.Add("'" + Show(first.ParentTypeFqn) + "' has a key of " + parentKey.Count + " column"
                            + (parentKey.Count == 1 ? "" : "s") + ", and " + columns.Count + " propert"
                            + (columns.Count == 1 ? "y" : "ies") + " name the foreign key '" + first.Name + "'; mark one "
                            + "property per key column, in the key's order, and give two foreign keys to one record a Name each");

            if (reasons.Count == 0)
                for (var i = 0; i < columns.Count; i++)
                    if (!SameStorage(columns[i], parentKey[i]))
                        reasons.Add("'" + columns[i].PropertyName + "' of type '" + Show(columns[i].PropertyTypeFqn)
                                    + "' references the key '" + parentKey[i].PropertyName + "' of '" + Show(first.ParentTypeFqn)
                                    + "' of type '" + Show(parentKey[i].PropertyTypeFqn) + "'; a foreign key has the type of the "
                                    + "key it references, stored the same way");

            if (reasons.Count > 0) {
                foreach (var reason in reasons)
                    diagnostics.Add(DiagnosticInfo.Create(InvalidForeignKey, first.Location, child.TypeFqn,
                        first.PropertyName, reason));
                continue;
            }

            if (input.Schema is { Stale: false } schema
                && schema.FindTable(child.TableName) is { } childTable
                && schema.FindTable(parent!.TableName) is { } parentTable)
                for (var i = 0; i < columns.Count; i++)
                    if (childTable.FindColumn(columns[i].ColumnName) is { } childColumn
                        && parentTable.FindColumn(parentKey[i].ColumnName) is { } parentColumn
                        && !SameColumnType(schema, childColumn.Type, parentColumn.Type))
                        diagnostics.Add(DiagnosticInfo.Create(ForeignKeyTypeMismatch,
                            declarations[i].Location, first.Name, child.TypeFqn,
                            "the column '" + childTable.QualifiedName + "." + childColumn.Name + "' has the type '"
                            + childColumn.Type + "', and the key column '" + parentTable.QualifiedName + "."
                            + parentColumn.Name + "' it references has the type '" + parentColumn.Type + "'"));

            var (array, listPrefix, listSuffix) = KeysTexts(select, columns, orderBy, TenantPredicate(child));
            var parentKeyType = (parent!.Namespace.Length == 0 ? "global::" : "global::" + parent.Namespace + ".")
                                + parent.TypeName + "SqlKey";
            keys.Add(new ForeignKeyModel(
                first.Name, parent.TypeFqn, parentKeyType,
                child.Accessibility == "public" && parent.Accessibility == "public",
                array, listPrefix, listSuffix,
                columns.Select((column, i) => new ForeignKeyColumnModel(column, parentKey[i].PropertyName, parentKey[i].PropertyTypeFqn))
                    .ToImmutableArray().ToEquatableArray()));
        }

        return new ForeignKeysOutput(child, provider, keys.ToEquatableArray(), diagnostics.ToEquatableArray());

        static string Show(string typeFqn) {
            return typeFqn.Replace("global::", "");
        }
    }

    /// <summary>Whether a foreign-key column holds and binds its value as the parent's key column does.</summary>
    private static bool SameStorage(ColumnModel foreignKey, ColumnModel key) {
        return foreignKey.ValueTypeFqn == key.ValueTypeFqn
               && foreignKey.Kind == key.Kind
               && foreignKey.ReadTypeFqn == key.ReadTypeFqn
               && foreignKey.ConverterFqn == key.ConverterFqn
               && foreignKey.DataTypeName == key.DataTypeName
               && foreignKey.NpgsqlDbType == key.NpgsqlDbType;
    }

    /// <summary>
    /// Whether two columns of the snapshot have one type: the same type on PostgreSQL, the same affinity on SQLite,
    /// where a declared type is a name and only its affinity decides what a column holds.
    /// </summary>
    private static bool SameColumnType(SchemaModel schema, string left, string right) {
        return schema.IsPostgreSql ? SameName(left, right) : SqliteAffinity(left) == SqliteAffinity(right);
    }

    /// <summary>The foreign keys of a record, in a partial of the record (ADR-0157).</summary>
    private static void EmitForeignKeys(SourceProductionContext context, ForeignKeysOutput output) {
        foreach (var diagnostic in output.Diagnostics) context.ReportDiagnostic(diagnostic.ToDiagnostic());
        if (output.Keys.Count == 0) return;

        var model = output.Child;
        var builder = new StringBuilder();
        builder.AppendLine("// <auto-generated/>");
        builder.AppendLine("#nullable enable");
        builder.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        builder.AppendLine();
        if (model.Namespace.Length > 0) {
            builder.Append("namespace ").Append(model.Namespace).AppendLine(";");
            builder.AppendLine();
        }

        var accessibility = output.Keys.All(static key => key.IsPublic) ? "public" : "internal";
        builder.AppendLine($$"""
                             partial {{model.TypeKeyword}} {{model.TypeName}} {
                                 /// <summary>
                                 /// The foreign keys of <see cref="{{model.TypeFqn}}"/>, declared with [SqlForeignKey] (ADR-0157): pass one to
                                 /// <c>FindChildrenAsync</c> to load the children of a set of parents with one statement, grouped by parent.
                                 /// </summary>
                                 {{accessibility}} static class ForeignKeys {
                             """);
        var first = true;
        foreach (var key in output.Keys) {
            if (!first) builder.AppendLine();
            first = false;
            var type = $"global::Elarion.Sql.SqlForeignKey<{model.TypeFqn}, {key.ParentTypeFqn}, {key.ParentKeyTypeFqn}>";
            var columns = string.Join(", ", key.Columns.Select(static column => column.Column.ColumnName));
            builder.AppendLine($$"""
                                         /// <summary>The foreign key <c>{{columns}}</c> to <see cref="{{key.ParentTypeFqn}}"/>.</summary>
                                         public static {{type}} {{key.Name}} { get; } = new {{key.Name}}ForeignKey();

                                         private sealed class {{key.Name}}ForeignKey : {{type}} {
                                             public {{key.Name}}ForeignKey()
                                                 : base({{SourceLiterals.String(key.Name)}}, {{SourceLiterals.String(key.ArrayText)}},
                                                     {{SourceLiterals.String(key.ListPrefix)}}, {{SourceLiterals.String(key.ListSuffix)}}, {{key.Columns.Count}}) {
                                             }

                                             public override bool TryGetParentKey({{model.TypeFqn}} child, out {{key.ParentKeyTypeFqn}} parentKey) {
                                     """);
            var arguments = new List<string>();
            for (var i = 0; i < key.Columns.Count; i++) {
                var column = key.Columns[i].Column;
                if (column.IsNullable) {
                    builder.AppendLine($"                if (child.{column.PropertyName} is not {{ }} value{i}) {{");
                    builder.AppendLine("                    parentKey = default;");
                    builder.AppendLine("                    return false;");
                    builder.AppendLine("                }");
                }
                else {
                    builder.AppendLine($"                var value{i} = child.{column.PropertyName};");
                }

                arguments.Add("value" + i);
            }

            builder.AppendLine($"                parentKey = new {key.ParentKeyTypeFqn}({string.Join(", ", arguments)});");
            builder.AppendLine("                return true;");
            builder.AppendLine("            }");
            EmitKeysBinders(builder, key.ParentKeyTypeFqn,
                [.. key.Columns.Select(static column => (column.Column, column.ParentMember))], output.Provider, "            ",
                key.Columns.Count == 1 ? key.Columns[0].ParentMemberTypeFqn : null);
            builder.AppendLine("        }");
        }

        builder.AppendLine("    }");
        builder.AppendLine("}");
        context.AddSource($"{model.HintName}.SqlForeignKeys.g.cs", SourceText.From(builder.ToString(), Encoding.UTF8));
    }
}
