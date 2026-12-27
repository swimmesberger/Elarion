using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;

namespace Elarion.Sql.Generators;

// Rows per tenant (ADR-0190): [SqlTenantScoped] names the tenant column of a record; every statement the generator
// writes for the record carries the tenant predicate, the whole-row writes never assign the column, and the runtime binds,
// stamps and checks the tenant. The build warns on a fixed-text statement over a tenant-scoped table that never names the
// column (ELSQL068), and on a mapped unique constraint without it (ELSQL067). The other partials call in here with one
// line each: the predicate, the excluded column and the record's member.
public sealed partial class SqlRecordMapperGenerator {
    private const string SqlTenantScopedAttributeName = "Elarion.Sql.SqlTenantScopedAttribute";
    private const string DefaultTenantColumn = "tenant_id";
    private const string TenantParameter = "elarion_tenant";

    private static readonly DiagnosticDescriptor InvalidTenantScoped = new(
        "ELSQL066",
        "Invalid [SqlTenantScoped]",
        "[SqlTenantScoped] on '{0}' is not allowed: {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor UniqueWithoutTenant = new(
        "ELSQL067",
        "A unique constraint of tenant rows does not include the tenant column",
        "[SqlUnique] on '{0}' maps '{1}', whose columns ({2}) do not include the tenant column '{3}': a value one tenant "
        + "holds is then taken in every tenant, and the violation tells a tenant that another holds it",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor StatementWithoutTenant = new(
        "ELSQL068",
        "A statement over tenant rows does not name the tenant column",
        "The statement reads or writes '{0}', the table of the tenant-scoped record '{1}', and never names its tenant "
        + "column '{2}', so it sees every tenant's rows; add the tenant predicate (session.TenantId<T>()), or suppress "
        + "the warning with a justification for work in the system scope",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    /// <summary>What <c>[SqlTenantScoped]</c> declares: the tenant column, and where the attribute is.</summary>
    private sealed record TenantDeclaration(string Column, LocationInfo Location);

    /// <summary>
    /// The checked tenant column of a record: its name as SQL text, its real spelling (ADR-0185), its
    /// <c>SqlTenantKind</c> and its property.
    /// </summary>
    private sealed record TenantModel(string Column, string Name, string Kind, string PropertyName);

    private sealed partial record SqlRecordModel {
        // [SqlTenantScoped] as declared, and the tenant column once the record's columns are complete and it is checked.
        public TenantDeclaration? TenantDeclaration { get; init; }

        public TenantModel? Tenant { get; init; }
    }

    /// <summary>The record's <c>[SqlTenantScoped]</c>, or null without one.</summary>
    private static TenantDeclaration? ReadTenantScoped(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != SqlTenantScopedAttributeName) continue;

            var column = DefaultTenantColumn;
            foreach (var argument in attribute.NamedArguments)
                if (argument.Key == "Column" && argument.Value.Value is string named)
                    column = SqlNames.Unquote(named);

            return new TenantDeclaration(column, LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()));
        }

        return null;
    }

    /// <summary>
    /// The name of the tenant column among the <paramref name="available"/> columns of a record whose properties the
    /// generator writes from the schema, or null when the record is not tenant-scoped or none matches.
    /// Its generated property is not <c>required</c>: the insert stamps the current tenant into a row that leaves it unset.
    /// </summary>
    private static string? TenantColumnName(SqlRecordModel model, IEnumerable<string> available) {
        return model.TenantDeclaration is { } declaration
            ? SqlNames.Find(available, static name => name, declaration.Column)
            : null;
    }

    /// <summary>
    /// Checks the tenant column against the record's complete columns (ELSQL066) and records it. A row record from a
    /// statement is refused whatever its columns: it maps no table, so its type's name would register a tenant table
    /// that does not exist, and no statement of the generator's would carry its predicate.
    /// </summary>
    private static SqlRecordModel CompleteTenant(SqlRecordModel model) {
        if (model.TenantDeclaration is not { } declaration) return model;

        if (model.FromStatement is not null)
            return model with {
                Diagnostics = model.Diagnostics.Append(DiagnosticInfo.Create(InvalidTenantScoped, declaration.Location,
                    model.TypeFqn, "a row record from a statement maps no table; put the tenant filter in the statement, "
                                   + "which ELSQL068 checks")).ToImmutableArray().ToEquatableArray()
            };

        if (!model.Emit) return model;

        var column = SqlNames.Find(model.Columns, static c => c.ColumnName, declaration.Column);
        var kind = column?.ValueTypeFqn switch {
            "global::System.Guid" => "Guid",
            "string" => "String",
            "int" => "Int32",
            "long" => "Int64",
            _ => null
        };
        var problem = column is null
            ? $"the record maps no column '{declaration.Column}'; map the tenant column as a property, or name it with Column"
            : column.MemberName is not null ? $"the tenant column '{column.ColumnName}' is a column of a flattened value"
            : column.Kind != ColumnKind.Scalar ? $"the tenant column '{column.ColumnName}' is not a plain Guid, string, int or long"
            : kind is null ? $"the tenant column '{column.ColumnName}' is a {column.ValueTypeFqn}, not a Guid, string, int or long"
            : column.IsDeclaredNullable || column.IsNullable && column.IsValueType ? $"the tenant column '{column.ColumnName}' is nullable"
            : column.IsGenerated ? $"the tenant column '{column.ColumnName}' is [SqlGenerated]; the tenant is written, not assigned"
            : column.IsVersion ? $"the tenant column '{column.ColumnName}' is the version"
            : null;
        if (problem is not null)
            return model with {
                Diagnostics = model.Diagnostics.Append(DiagnosticInfo.Create(InvalidTenantScoped, declaration.Location,
                    model.TypeFqn, problem)).ToImmutableArray().ToEquatableArray()
            };

        return model with { Tenant = new TenantModel(column!.SqlName, column.ColumnName, kind!, column.PropertyName) };
    }

    /// <summary>The fragment a statement by key of a tenant-scoped record ends its predicate with, or empty.</summary>
    private static string TenantPredicate(SqlRecordModel model) {
        return model.Tenant is { } tenant ? " AND " + tenant.Column + " = @elarion_tenant" : "";
    }

    /// <summary>Whether <paramref name="column"/> is the tenant column of <paramref name="model"/>.</summary>
    private static bool IsTenantColumn(SqlRecordModel model, ColumnModel column) {
        return model.Tenant is { } tenant && column.ColumnName == tenant.Name;
    }

    /// <summary>
    /// The upsert's action of a tenant-scoped record: it updates only a row of the same tenant, so the key of another
    /// tenant's row inserts nothing and returns nothing (ADR-0190).
    /// </summary>
    private static string TenantUpsertAction(SqlRecordModel model, KeyShape shape) {
        var tenant = model.Tenant!.Column;
        var assignments = shape.Assignable.Count == 0
            ? tenant + " = EXCLUDED." + tenant
            : string.Join(", ", shape.Assignable.Select(static column => column.SqlName + " = EXCLUDED." + column.SqlName));
        // The target table names its own column: unqualified, it is ambiguous with EXCLUDED's on PostgreSQL.
        return "DO UPDATE SET " + assignments + " WHERE " + model.TableName + "." + tenant + " = EXCLUDED." + tenant;
    }

    /// <summary>
    /// The mapper's tenant column, for the record's <c>ISqlRecord.Tenant</c>, and the texts of the current tenant's rows
    /// (ADR-0191) of a record that maps a table.
    /// </summary>
    private static void EmitTenantMapperMembers(StringBuilder builder, SqlRecordModel model, string select) {
        if (model.Tenant is not { } tenant) return;

        builder.AppendLine($$"""

                                 /// <summary>The tenant column of the record's rows per tenant (ADR-0190).</summary>
                                 public static global::Elarion.Sql.SqlTenantColumn TenantColumn { get; } =
                                     new({{SourceLiterals.String(tenant.Column)}}, global::Elarion.Sql.SqlTenantKind.{{tenant.Kind}});
                             """);

        if (!HasTenantRows(model)) return;

        var where = " WHERE " + tenant.Column + " = @" + TenantParameter;
        builder.AppendLine($$"""

                                 /// <summary>The read of every row of the current tenant, for <c>FindManyAsync(TenantRows)</c> (ADR-0191).</summary>
                                 public const string SelectTenantRows = {{SourceLiterals.String(select + where)}};

                                 /// <summary>The delete of every row of the current tenant, for <c>DeleteManyAsync(TenantRows)</c> (ADR-0191).</summary>
                                 public const string DeleteTenantRows = {{SourceLiterals.String("DELETE FROM " + model.TableName + where)}};
                             """);
    }

    /// <summary>Whether the record gets <c>TenantRows</c>: a tenant-scoped record over a table, not a row record from a statement.</summary>
    private static bool HasTenantRows(SqlRecordModel model) {
        return model.Tenant is not null && model.FromStatement is null;
    }

    /// <summary>The record's <c>TenantRows</c>, the current tenant's rows (ADR-0191), on a tenant-scoped record over a table.</summary>
    private static void EmitTenantRows(StringBuilder builder, SqlRecordModel model, string mapperRef) {
        if (!HasTenantRows(model)) return;

        builder.AppendLine($$"""

                                 /// <summary>
                                 /// Every row of the current tenant (ADR-0191): <c>FindManyAsync(TenantRows)</c> loads them,
                                 /// <c>DeleteManyAsync(TenantRows)</c> deletes them, <c>TenantRows.Select(session)</c> reads them to page.
                                 /// </summary>
                                 public static global::Elarion.Sql.SqlTenantRows<{{model.TypeName}}> TenantRows { get; } =
                                     new({{mapperRef}}.SelectTenantRows, {{mapperRef}}.DeleteTenantRows);
                             """);
    }

    /// <summary>The record's explicit <c>ISqlRecord.Tenant</c>, or nothing for a record that is not tenant-scoped.</summary>
    private static string TenantMember(SqlRecordModel model, string mapperRef) {
        return model.Tenant is null
            ? ""
            : $"\n    static global::Elarion.Sql.SqlTenantColumn? global::Elarion.Sql.ISqlRecord<{model.TypeName}>.Tenant => {mapperRef}.TenantColumn;\n";
    }

    /// <summary>
    /// Registers the tenant-scoped tables of the assembly for the row-level security policies <c>db migrate</c> keeps
    /// (ADR-0190), once per assembly, from a module initializer.
    /// </summary>
    private static void InitializeTenancy(IncrementalGeneratorInitializationContext context,
        IncrementalValuesProvider<SqlRecordModel?> completed) {
        var tables = completed
            .Select(static (model, _) => model is { Emit: true, Tenant: { } tenant }
                ? model.TableName + "\u0001" + tenant.Column + "\u0001" + tenant.Kind
                : null)
            .Where(static table => table is not null)
            .Collect()
            .Select(static (entries, _) => entries.Select(static entry => entry!).Distinct(StringComparer.Ordinal)
                .OrderBy(static entry => entry, StringComparer.Ordinal).ToImmutableArray().ToEquatableArray())
            .Combine(context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName ?? ""))
            .WithTrackingName("SqlTenantTables");

        context.RegisterSourceOutput(tables, static (spc, pair) => {
            var (entries, assemblyName) = pair;
            if (entries.Count == 0) return;

            var builder = new StringBuilder();
            builder.AppendLine("// <auto-generated/>");
            builder.AppendLine("#nullable enable");
            builder.AppendLine();
            builder.AppendLine("namespace Elarion.Sql.Generated;");
            builder.AppendLine();
            builder.AppendLine("/// <summary>The tenant-scoped tables of " + XmlText(assemblyName) + " (ADR-0190).</summary>");
            builder.AppendLine("[global::System.CodeDom.Compiler.GeneratedCode(\"Elarion.Sql.Generators\", null)]");
            builder.AppendLine("internal static class ElarionSqlTenantTables {");
            builder.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
            builder.AppendLine("    internal static void Register() {");
            foreach (var entry in entries) {
                var parts = entry.Split('\u0001');
                builder.AppendLine($"        global::Elarion.Sql.SqlTenantTables.Register({SourceLiterals.String(parts[0])}, "
                                   + $"new global::Elarion.Sql.SqlTenantColumn({SourceLiterals.String(parts[1])}, "
                                   + $"global::Elarion.Sql.SqlTenantKind.{parts[2]}));");
            }

            builder.AppendLine("    }");
            builder.AppendLine("}");
            spc.AddSource("ElarionSqlTenantTables.g.cs", builder.ToString());
        });
    }

    /// <summary>A mapped unique constraint of a tenant-scoped record whose columns leave the tenant column out (ELSQL067).</summary>
    private static void CheckUniqueTenant(SqlRecordModel model, SchemaTableModel table, List<DiagnosticInfo> diagnostics) {
        if (model.TenantDeclaration is not { } declaration) return;

        foreach (var mapping in model.UniqueMappings) {
            var constraint = table.UniqueConstraints.FirstOrDefault(c => c.Name == mapping.Constraint);
            // An index over an expression records no columns: nothing to compare.
            if (constraint is null || constraint.Columns.Length == 0) continue;

            if (constraint.Columns.Split(',').Any(column => SameName(column.Trim(), declaration.Column))) continue;

            diagnostics.Add(DiagnosticInfo.Create(UniqueWithoutTenant, mapping.Location, model.TypeFqn, mapping.Constraint,
                constraint.Columns, declaration.Column));
        }
    }

    /// <summary>
    /// A fixed-text statement that reads or writes the table of a tenant-scoped record of the compilation and never names
    /// its tenant column (ELSQL068). Text composed at run time and records of other assemblies are not seen.
    /// </summary>
    private static ResolvedStatement CheckTenant(ResolvedStatement resolved, StatementSiteModel site,
        EquatableArray<SqlRecordModel> records) {
        if (resolved.Text is not { } text || site.AcrossTenants) return resolved;

        var found = FindStatementsWithoutTenant(resolved.Query ?? text, site.Location, records);
        return found is null
            ? resolved
            : resolved with { Diagnostics = resolved.Diagnostics.Concat(found).ToImmutableArray().ToEquatableArray() };
    }

    /// <summary>
    /// The statements of the row records from a statement checked as a call's statement is (ELSQL068): the statement is
    /// where a row record's tenant filter goes, since <c>[SqlTenantScoped]</c> on the record is refused (ELSQL066).
    /// </summary>
    private static EquatableArray<DiagnosticInfo> CheckRowStatementTenants(EquatableArray<RowStatementModel> rows,
        EquatableArray<SqlRecordModel> records) {
        var found = new List<DiagnosticInfo>();
        foreach (var row in rows)
            if (row is { Text: { } text, AcrossTenants: false }
                && FindStatementsWithoutTenant(text, row.Location, records) is { } diagnostics)
                found.AddRange(diagnostics);

        return found.ToImmutableArray().ToEquatableArray();
    }

    private static List<DiagnosticInfo>? FindStatementsWithoutTenant(string text, LocationInfo location,
        EquatableArray<SqlRecordModel> records) {
        List<DiagnosticInfo>? found = null;
        foreach (var record in records) {
            if (record.Tenant is not { } tenant) continue;

            var relation = SqlRelationScanner.ParseRelation(record.TableName)
                           ?? SqlRelationScanner.ParseUnqualified(record.TableName);
            if (relation is null) continue;

            var name = relation.Substring(relation.IndexOf('.') + 1);
            var uses = SqlRelationScanner.Scan(text, true);
            if (!uses.Any(use => use.Relation == relation || (use.Schema is null && use.Name == name))) continue;

            if (NamesColumn(text, tenant.Name)) continue;

            (found ??= []).Add(DiagnosticInfo.Create(StatementWithoutTenant, location, record.TableName,
                record.TypeFqn, tenant.Column));
        }

        return found;
    }

    /// <summary>
    /// Whether <paramref name="symbol"/>, or a member or type that contains it, carries
    /// <c>[SuppressMessage("Elarion.Sql", "ELSQL068")]</c>: a diagnostic of a generator does not heed <c>#pragma</c>, so
    /// the generator reads the attribute itself.
    /// </summary>
    private static bool SuppressesTenantCheck(ISymbol? symbol) {
        for (var current = symbol; current is not null and not INamespaceSymbol; current = current.ContainingSymbol)
            foreach (var attribute in current.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SuppressMessageAttribute"
                    && attribute.ConstructorArguments.Length >= 2
                    && attribute.ConstructorArguments[1].Value is string check
                    && check.StartsWith("ELSQL068", StringComparison.Ordinal))
                    return true;

        return false;
    }

    // The column as a word of the text, plain or quoted, in any case, outside the lists a SELECT and RETURNING read: a
    // statement that only reads the column back still sees every tenant's rows.
    private static bool NamesColumn(string text, string column) {
        var predicates = Regex.Replace(text, @"\bSELECT\b.*?\bFROM\b|\bRETURNING\b.*$", " ",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        return Regex.IsMatch(predicates, "(?<![A-Za-z0-9_$])\"?" + Regex.Escape(column) + "\"?(?![A-Za-z0-9_$])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
