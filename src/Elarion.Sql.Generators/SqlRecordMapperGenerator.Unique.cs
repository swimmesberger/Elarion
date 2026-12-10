using System.Collections.Immutable;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;

namespace Elarion.Sql.Generators;

// Unique constraints as declared errors (ADR-0173): [SqlUnique] maps a constraint of the record's table to a declared
// error built from the row, and the writes that send a whole row answer its violation as a case of their result.
public sealed partial class SqlRecordMapperGenerator {
    private const string SqlUniqueAttributeName = "Elarion.Sql.SqlUniqueAttribute";
    private const string DeclaredErrorAttributeName = "Elarion.Abstractions.DeclaredErrorAttribute";
    private const int MaxUniqueMappings = 6;

    private static readonly DiagnosticDescriptor InvalidUnique = new(
        "ELSQL060",
        "Invalid [SqlUnique]",
        "[SqlUnique] on '{0}' is not allowed: {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor UniqueNotInSnapshot = new(
        "ELSQL061",
        "Mapped constraint is not in the schema snapshot",
        "[SqlUnique] on '{0}' maps '{1}', which the schema snapshot does not record for '{2}'{3}",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor UniqueOnOtherTable = new(
        "ELSQL062",
        "Mapped constraint belongs to another table",
        "[SqlUnique] on '{0}' maps '{1}', which the schema snapshot records for '{2}', not for '{3}'; a write to '{3}' "
        + "never violates it",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    /// <summary>A constraint a record maps, the declared error, and the expression that builds it from <c>row</c>.</summary>
    private sealed record UniqueMappingModel(string Constraint, string ErrorFqn, string Factory, LocationInfo Location);

    /// <summary>The <c>[SqlUnique]</c> mappings of a record; an invalid one is reported (ELSQL060) and left out.</summary>
    private static EquatableArray<UniqueMappingModel> ReadUniqueMappings(
        INamedTypeSymbol type, Compilation compilation, ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        var typeFqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var mappings = new List<UniqueMappingModel>();
        var properties = new Dictionary<string, IPropertySymbol>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in CandidateProperties(type)) properties[property.Name] = property;

        foreach (var attribute in type.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != SqlUniqueAttributeName) continue;

            var location = LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation());
            if (attribute.ConstructorArguments.Length != 2
                || attribute.ConstructorArguments[0].Value is not string constraint
                || attribute.ConstructorArguments[1].Value is not INamedTypeSymbol error)
                continue;

            if (constraint.Trim().Length == 0) {
                Refuse("the constraint name is empty");
                continue;
            }

            var errorFqn = error.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!error.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == DeclaredErrorAttributeName)) {
                Refuse("'" + error.ToDisplayString() + "' is not a declared error; mark it [DeclaredError(code, kind)]");
                continue;
            }

            if (mappings.Any(m => m.Constraint == constraint)) {
                Refuse("the constraint '" + constraint + "' is mapped twice");
                continue;
            }

            if (mappings.Any(m => m.ErrorFqn == errorFqn)) {
                Refuse("'" + error.ToDisplayString() + "' answers two constraints; give each its own error type, so that "
                       + "the result's cases tell them apart");
                continue;
            }

            if (mappings.Count == MaxUniqueMappings) {
                Refuse("a record maps at most " + MaxUniqueMappings + " constraints, the declared errors a result holds");
                continue;
            }

            var factory = ErrorFactory(error, errorFqn, properties, compilation, out var reason);
            if (factory is null) {
                Refuse("'" + error.ToDisplayString() + "' cannot be built from the row: " + reason);
                continue;
            }

            mappings.Add(new UniqueMappingModel(constraint, errorFqn, factory, location));

            void Refuse(string why) {
                diagnostics.Add(DiagnosticInfo.Create(InvalidUnique, location, typeFqn, why));
            }
        }

        return mappings.ToImmutableArray().ToEquatableArray();
    }

    /// <summary>
    /// <c>new Error(row.A, …) { B = row.B }</c>: the widest accessible constructor whose parameters each match a property
    /// of the record by name (case ignored) with an implicit conversion, and every required member the same way.
    /// </summary>
    private static string? ErrorFactory(
        INamedTypeSymbol error, string errorFqn, Dictionary<string, IPropertySymbol> properties, Compilation compilation,
        out string reason) {
        reason = "it has no accessible constructor";
        var required = new List<ISymbol>();
        for (var current = error; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers())
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }
                    && required.All(r => r.Name != member.Name))
                    required.Add(member);

        foreach (var constructor in error.InstanceConstructors
                     .Where(static c => c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal)
                     .OrderByDescending(static c => c.Parameters.Length)) {
            var arguments = new List<string>();
            string? missing = null;
            foreach (var parameter in constructor.Parameters)
                if (Source(parameter.Name, parameter.Type) is { } argument) arguments.Add(argument);
                else {
                    missing = "the parameter '" + parameter.Name + "' of its constructor";
                    break;
                }

            if (missing is not null) {
                reason = missing + " has no property of the record with that name and a compatible, not more nullable, type";
                continue;
            }

            var setsRequired = constructor.GetAttributes().Any(static a =>
                a.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
            var initializers = new List<string>();
            if (!setsRequired)
                foreach (var member in required) {
                    var memberType = member is IPropertySymbol p ? p.Type : ((IFieldSymbol)member).Type;
                    if (Source(member.Name, memberType) is { } value) initializers.Add(member.Name + " = " + value);
                    else {
                        missing = "the required member '" + member.Name + "'";
                        break;
                    }
                }

            if (missing is not null) {
                reason = missing + " has no property of the record with that name and a compatible, not more nullable, type";
                continue;
            }

            return "new " + errorFqn + "(" + string.Join(", ", arguments) + ")"
                   + (initializers.Count == 0 ? "" : " { " + string.Join(", ", initializers) + " }");
        }

        return null;

        string? Source(string name, ITypeSymbol target) {
            if (!properties.TryGetValue(name, out var property)) return null;

            if (!compilation.ClassifyCommonConversion(property.Type, target).IsImplicit) return null;

            var nullableSource = property.Type.NullableAnnotation == NullableAnnotation.Annotated
                                 || property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
            var nullableTarget = target.NullableAnnotation == NullableAnnotation.Annotated
                                 || target is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
            if (nullableSource && !nullableTarget && property.Type.IsReferenceType) return null;

            return "row." + property.Name;
        }
    }

    /// <summary>The snapshot's check of the mapped constraints (ELSQL061, ELSQL062).</summary>
    private static void CheckUnique(
        SqlRecordModel model, SchemaModel schema, SchemaTableModel table, List<DiagnosticInfo> diagnostics) {
        if (model.UniqueMappings.Count == 0) return;

        var recorded = schema.Tables.Any(static t => t.UniqueConstraints.Count > 0);
        foreach (var mapping in model.UniqueMappings) {
            if (table.UniqueConstraints.Any(c => c.Name == mapping.Constraint)) continue;

            var other = schema.Tables.FirstOrDefault(t => t.UniqueConstraints.Any(c => c.Name == mapping.Constraint));
            if (other is not null)
                diagnostics.Add(DiagnosticInfo.Create(UniqueOnOtherTable, mapping.Location, model.TypeFqn,
                    mapping.Constraint, other.QualifiedName, table.QualifiedName));
            else
                diagnostics.Add(DiagnosticInfo.Create(UniqueNotInSnapshot, mapping.Location, model.TypeFqn,
                    mapping.Constraint, table.QualifiedName,
                    recorded
                        ? "; correct the name, or write the script that creates it and run 'db snapshot'"
                        : "; the snapshot records no constraint names yet, run 'db snapshot' to write them"));
        }

        CheckUniqueTenant(model, table, diagnostics);
    }

    /// <summary><c>Result&lt;value, Error1, …&gt;</c> of a record's mapped errors.</summary>
    private static string UniqueResult(SqlRecordModel model, string valueFqn) {
        return "global::Elarion.Abstractions.Result<" + valueFqn + ", "
               + string.Join(", ", model.UniqueMappings.Select(static m => m.ErrorFqn)) + ">";
    }

    /// <summary>The mapper's constant list of the mapped constraint names, in the order of the error cases.</summary>
    private static void EmitUniqueConstants(StringBuilder builder, SqlRecordModel model) {
        if (model.UniqueMappings.Count == 0) return;

        builder.AppendLine();
        builder.AppendLine("    /// <summary>The unique constraints [SqlUnique] maps to declared errors, in the order of the result's cases (ADR-0173).</summary>");
        builder.AppendLine("    public static global::System.Collections.Generic.IReadOnlyList<string> UniqueConstraints => UniqueConstraintNames;");
        builder.AppendLine();
        builder.AppendLine(
            $"    internal static readonly string[] UniqueConstraintNames = [{string.Join(", ", model.UniqueMappings.Select(static m => SourceLiterals.String(m.Constraint)))}];");
    }

    /// <summary>
    /// The body that turns <c>(value, violated)</c> into the union: the error case built from <c>row</c> for a violated
    /// constraint, else <paramref name="success"/>.
    /// </summary>
    private static string UniqueSwitch(SqlRecordModel model, string union, string success) {
        var builder = new StringBuilder();
        builder.AppendLine("        return violated switch {");
        for (var i = 0; i < model.UniqueMappings.Count; i++)
            builder.AppendLine($"            {i} => {union}.IUnionMembers.Create({model.UniqueMappings[i].Factory}),");

        builder.AppendLine($"            _ => {success}");
        builder.Append("        };");
        return builder.ToString();
    }

    /// <summary>The generated <c>InsertAsync</c> of a record with [SqlUnique], which answers a mapped violation as its case.</summary>
    private static void EmitUniqueStatements(StringBuilder builder, SqlRecordModel model, string mapperRef) {
        if (model.UniqueMappings.Count == 0) return;

        var type = model.TypeFqn;
        var union = UniqueResult(model, type);
        builder.AppendLine($$"""

                             /// <summary>
                             /// The writes of <see cref="{{type}}"/> that answer a violation of a constraint [SqlUnique] maps as the declared
                             /// error built from the row (ADR-0173). A violation of any other constraint still throws.
                             /// </summary>
                             {{model.Accessibility}} static class {{model.TypeName}}SqlUniqueStatements {
                                 /// <summary>
                                 /// Inserts <paramref name="row"/> and returns the row as stored, or the declared error of the mapped constraint
                                 /// it violates; on PostgreSQL inside a transaction the transaction stays usable after the error.
                                 /// </summary>
                                 public static async global::System.Threading.Tasks.ValueTask<{{union}}> InsertAsync(this {{Session}} session, {{type}} row, {{Ct}} cancellationToken = default) {
                                     var (value, violated) = await global::Elarion.Sql.SqlUniqueStatements.InsertAsync<{{type}}>(session, row, {{mapperRef}}.UniqueConstraintNames, cancellationToken).ConfigureAwait(false);
                             {{UniqueSwitch(model, union, union + ".IUnionMembers.Create(value)")}}
                                 }
                             }
                             """);
    }
}
