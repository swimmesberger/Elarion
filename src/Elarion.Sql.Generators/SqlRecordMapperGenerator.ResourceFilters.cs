using System.Collections.Immutable;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Sql.Generators;

// The resource filters (ADR-0287): [ResourceFilter<T>] over a [SqlRecord] on a partial class is resolved against the completed
// records of the project (a record from the schema learns its columns from the snapshot), checked (ELSQL080), and written
// as data, a SqlResourceRule<TRecord>, with the two methods that forward to it. What the rule means is in the runtime,
// once; the generator writes no predicate. The point check is registered by the module bootstrapper of Elarion.Generators,
// which finds the attribute itself.
public sealed partial class SqlRecordMapperGenerator {
    private const string ResourceGrantSqlName = "Elarion.Authorization.PostgreSql.ResourceGrantSql";

    private static readonly DiagnosticDescriptor InvalidResourceFilter = new(
        "ELSQL080",
        "Invalid [ResourceFilter] over a SQL record",
        "[ResourceFilter] on '{0}' is not allowed: {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    /// <summary>A <c>[ResourceFilter]</c> as declared, before its properties are resolved to columns.</summary>
    private sealed record ResourceFilterDeclaration(
        string Namespace,
        string TypeName,
        string TypeFqn,
        string RecordFqn,
        bool IsSqlRecord,
        string? Owner,
        string? Tenant,
        string? TenantClaimType,
        string? Id,
        bool Shared,
        string? ResourceTypeName,
        string? BypassPermission,
        string? BypassRole,
        bool Register,
        EquatableArray<string> Allow,
        EquatableArray<string> Require,
        EquatableArray<string> Problems,
        LocationInfo Location);

    /// <summary>A column of a resolved filter: its token on the record and what it stores.</summary>
    private sealed record ResourceColumnModel(string Token, string Kind);

    /// <summary>A resolved filter to emit, or the diagnostics that refuse it.</summary>
    private sealed record ResourceFilterOutput(
        ResourceFilterDeclaration Filter,
        bool Emit,
        ResourceColumnModel? Id,
        ResourceColumnModel? Owner,
        ResourceColumnModel? Tenant,
        EquatableArray<DiagnosticInfo> Diagnostics);

    private static void InitializeResourceFilters(IncrementalGeneratorInitializationContext context,
        IncrementalValuesProvider<SqlRecordModel?> completed) {
        var declarations = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ElarionGeneratorConventions.ResourceFilterAttribute,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, ct) => ReadResourceFilter(ctx, ct))
            .Where(static declaration => declaration is not null);

        // A share is read through the package that keeps the shares, and a filter over a type that is no [SqlRecord] is EF
        // Core's: whether the project references the two.
        var packages = context.CompilationProvider
            .Select(static (compilation, _) => (
                Shares: compilation.GetTypeByMetadataName(ResourceGrantSqlName) is not null,
                EntityFramework: compilation.GetTypeByMetadataName(ElarionGeneratorConventions.GenerateDbSetsAttribute)
                    is not null));

        var filters = declarations
            .Combine(completed.Collect())
            .Combine(packages)
            // Without EF Core nothing completes a filter over another type, so it is reported here.
            .Where(static pair => pair.Left.Left!.IsSqlRecord || !pair.Right.EntityFramework)
            .Select(static (pair, _) => ResolveResourceFilter(pair.Left.Left!, pair.Left.Right, pair.Right.Shares))
            .WithTrackingName("SqlResourceFilters");
        context.RegisterSourceOutput(filters, static (spc, output) => EmitResourceFilter(spc, output));
    }

    private static ResourceFilterDeclaration? ReadResourceFilter(
        GeneratorAttributeSyntaxContext ctx, CancellationToken cancellationToken) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0
            || ctx.Attributes[0].AttributeClass is not { TypeArguments.Length: 1 } attributeClass
            || attributeClass.TypeArguments[0] is not INamedTypeSymbol { TypeKind: not TypeKind.Error } record)
            return null;

        var problems = new List<string>();
        if (type.ContainingType is not null || type.IsGenericType || type.IsStatic || !IsDeclaredPartial(type))
            problems.Add("the class must be partial, and neither nested, generic nor static; the generator completes it");

        // Read from the syntax: nameof(Contact.OwnerId) of a record from the schema does not bind here, because this
        // generator writes that property, and the attribute's data then holds no value.
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ctx.Attributes[0].ApplicationSyntaxReference?.GetSyntax(cancellationToken) is AttributeSyntax {
                ArgumentList: { } arguments
            })
            foreach (var argument in arguments.Arguments) {
                if (argument.NameEquals?.Name.Identifier.ValueText is not { } name
                    || name is "Shared" or "Register" or "Allow" or "Require")
                    continue;

                var constant = ctx.SemanticModel.GetConstantValue(argument.Expression, cancellationToken);
                if (constant is { HasValue: true, Value: string { Length: > 0 } text })
                    texts[name] = text;
                else if (NameOf(argument.Expression) is { } member)
                    texts[name] = member;
                else if (constant is { HasValue: true, Value: null or "" })
                    continue;
                else
                    problems.Add($"{name} is not a constant the build can read");
            }

        var shared = false;
        var register = true;
        var allow = ImmutableArray<string>.Empty;
        var require = ImmutableArray<string>.Empty;
        foreach (var argument in ctx.Attributes[0].NamedArguments)
            switch (argument.Key) {
                case "Shared":
                    shared = argument.Value.Value is true;
                    break;
                case "Register":
                    register = argument.Value.Value is not false;
                    break;
                case "Allow":
                    allow = Methods(argument.Key, argument.Value);
                    break;
                case "Require":
                    require = Methods(argument.Key, argument.Value);
                    break;
            }

        return new ResourceFilterDeclaration(
            type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : "",
            type.Name,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            record.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ElarionGeneratorConventions.IsSqlRecord(record),
            Text("OwnerProperty"),
            Text("TenantProperty"),
            Text("TenantClaimType"),
            Text("IdProperty"),
            shared,
            Text("ResourceTypeName"),
            Text("BypassPermission"),
            Text("BypassRole"),
            register,
            allow.ToEquatableArray(),
            require.ToEquatableArray(),
            problems.ToEquatableArray(),
            LocationInfo.From(type));

        string? Text(string name) {
            return texts.TryGetValue(name, out var text) ? text : null;
        }

        ImmutableArray<string> Methods(string argument, TypedConstant value) {
            if (value.Kind != TypedConstantKind.Array || value.IsNull) {
                problems.Add($"{argument} is not a list the build can read");
                return ImmutableArray<string>.Empty;
            }

            var names = ImmutableArray.CreateBuilder<string>();
            foreach (var item in value.Values) {
                var name = item.Value as string;
                if (name is not null && type.GetMembers(name).OfType<IMethodSymbol>().Any(IsRuleMethod))
                    names.Add(name);
                else
                    problems.Add($"{argument} names '{name}', which is not a method of the class of the shape "
                                 + $"'static SqlStatement {name}(SqlResourceRequest<{record.Name}> request)'");
            }

            return names.ToImmutable();
        }

        bool IsRuleMethod(IMethodSymbol method) {
            return method is { IsStatic: true, IsGenericMethod: false, Parameters.Length: 1 }
                   && method.ReturnType.ToDisplayString() == "Elarion.Sql.SqlStatement"
                   && method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { TypeArguments.Length: 1 } request }
                   && request.OriginalDefinition.ToDisplayString() == "Elarion.Sql.SqlResourceRequest<TRecord>"
                   && SymbolEqualityComparer.Default.Equals(request.TypeArguments[0], record);
        }

        static string? NameOf(ExpressionSyntax expression) {
            return expression is InvocationExpressionSyntax {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" }, ArgumentList.Arguments: { Count: 1 } named
            }
                ? named[0].Expression switch {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    _ => null
                }
                : null;
        }
    }

    private static ResourceFilterOutput ResolveResourceFilter(
        ResourceFilterDeclaration filter, ImmutableArray<SqlRecordModel?> records, bool hasShares) {
        var problems = filter.Problems.ToList();
        var record = records.FirstOrDefault(model => model?.TypeFqn == filter.RecordFqn);
        var recordName = filter.RecordFqn.Replace("global::", "");
        if (record is null)
            problems.Add($"'{recordName}' is not a [SqlRecord] of this project");
        else if (record.FromStatement is not null)
            problems.Add($"'{recordName}' is a row record from a statement and maps no table; put the filter on the record of "
                         + "the table and pass Allows the table's alias in the statement");
        // A record that cannot be emitted reports that itself.
        else if (!record.EmitSelfMapping)
            return new ResourceFilterOutput(filter, false, null, null, null, EquatableArray<DiagnosticInfo>.Empty);

        ResourceColumnModel? id = null, owner = null, tenant = null;
        if (problems.Count == 0) {
            owner = Column("OwnerProperty", filter.Owner);
            tenant = Column("TenantProperty", filter.Tenant);
            var key = record!.Columns.Where(static column => column.IsKey).ToList();
            if (filter.Id is not null)
                id = Column("IdProperty", filter.Id);
            else if (filter.Shared || filter.Register) {
                if (key.Count == 1)
                    id = Column("the [SqlKey]", key[0].PropertyName);
                else
                    problems.Add($"'{recordName}' has "
                                 + (key.Count == 0 ? "no [SqlKey]" : "a [SqlKey] of several columns")
                                 + "; name the property an id names a row by with IdProperty");
            }
        }

        // Only of a declaration read whole: a rule that was refused above is not "no rule".
        if (filter is { Owner: null, Tenant: null, Shared: false, Allow.Count: 0, Require.Count: 0, Problems.Count: 0 })
            problems.Add("it declares no rule; set OwnerProperty, TenantProperty, Shared, Allow or Require");

        if (filter.Shared && !hasShares)
            problems.Add("Shared reads the shares of the package Elarion.Authorization.PostgreSql, which the project does not "
                         + "reference");

        return new ResourceFilterOutput(filter, problems.Count == 0, id, owner, tenant,
            problems.Select(problem => DiagnosticInfo.Create(
                InvalidResourceFilter, filter.Location, filter.TypeFqn.Replace("global::", ""), problem)).ToEquatableArray());

        ResourceColumnModel? Column(string argument, string? property) {
            if (property is null) return null;

            var column = record!.Columns.FirstOrDefault(c => c.PropertyName == property && c.MemberName is null);
            if (column is null) {
                problems.Add($"{argument} names '{property}', which is no mapped property of '{recordName}'");
                return null;
            }

            // A typed id is compared as its converter stores it; a protected value differs with every protection.
            var kind = column.Kind is ColumnKind.Scalar or ColumnKind.Converted
                       && column.ValueTypeFqn != "global::" + ProtectedValueName
                ? column.ReadTypeFqn switch {
                    "global::System.Guid" => "Guid",
                    "string" => "String",
                    "int" => "Int32",
                    "long" => "Int64",
                    _ => null
                }
                : null;
            if (kind is not null)
                return new ResourceColumnModel($"{record.TypeFqn}.SqlColumns.{column.Name}", kind);

            problems.Add($"{argument} names '{property}' of type '{column.PropertyTypeFqn.Replace("global::", "")}'; it is a "
                         + "Guid, a string, an int or a long, or a type whose converter stores one of these");
            return null;
        }
    }

    private static void EmitResourceFilter(SourceProductionContext context, ResourceFilterOutput output) {
        foreach (var diagnostic in output.Diagnostics) context.ReportDiagnostic(diagnostic.ToDiagnostic());
        if (!output.Emit) return;

        const string user = "global::Elarion.Abstractions.Identity.ICurrentUser";
        const string operation = "global::Elarion.Abstractions.Authorization.ResourceOperation";
        const string statement = "global::Elarion.Sql.SqlStatement";
        var filter = output.Filter;
        var rule = $"global::Elarion.Sql.SqlResourceRule<{filter.RecordFqn}>";
        var builder = new StringBuilder();
        builder.AppendLine("// <auto-generated/>");
        builder.AppendLine("#nullable enable");
        builder.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        builder.AppendLine();
        if (filter.Namespace.Length > 0) {
            builder.Append("namespace ").Append(filter.Namespace).AppendLine(";");
            builder.AppendLine();
        }

        builder.AppendLine($"partial class {filter.TypeName} : global::Elarion.Sql.ISqlResourceFilter<{filter.RecordFqn}> {{");
        builder.AppendLine($"    private static readonly {rule} __rule = new() {{");
        Append("Id", Column(output.Id));
        Append("Owner", Column(output.Owner));
        Append("Tenant", Column(output.Tenant));
        Append("TenantClaimType", Text(filter.TenantClaimType));
        Append("SharedWith", filter.Shared ? $"global::{ResourceGrantSqlName}.SharedWith" : null);
        // The rule for any principal (ADR-0292): a tenant claim and a further member answer for the caller alone, so such a
        // filter has no method that would answer for the rest of the rule.
        var ofPrincipals = filter is { Tenant: null, Allow.Count: 0, Require.Count: 0 };
        Append("SharedWithPrincipal",
            filter.Shared && ofPrincipals ? $"global::{ResourceGrantSqlName}.SharedWithPrincipal" : null);
        Append("ResourceTypeName", Text(filter.ResourceTypeName));
        Append("BypassPermission", Text(filter.BypassPermission));
        Append("BypassRole", Text(filter.BypassRole));
        Append("Allow", Methods(filter.Allow));
        Append("Require", Methods(filter.Require));
        builder.AppendLine("    };");
        builder.AppendLine();
        builder.AppendLine($"    static {rule} global::Elarion.Sql.ISqlResourceFilter<{filter.RecordFqn}>.Rule => __rule;");
        foreach (var (name, what) in new[] {
                     ("Allows", "The predicate of the rows the caller may access for the operation (ADR-0287)."),
                     ("Denies", "The predicate of the rows <c>Allows</c> leaves out: every row for a caller who may access none.")
                 }) {
            builder.AppendLine();
            builder.AppendLine($$"""
                                     /// <summary>{{what}}</summary>
                                     /// <param name="user">The caller.</param>
                                     /// <param name="operation">The operation.</param>
                                     /// <param name="alias">The alias the statement gives the table, when it gives one.</param>
                                     public static {{statement}} {{name}}({{user}} user, {{operation}} operation, string? alias = null) {
                                         return __rule.{{name}}(user, operation, alias);
                                     }
                                 """);
        }

        if (ofPrincipals)
            foreach (var (name, what) in new[] {
                         ("AllowsPrincipal", "The predicate over a row and a principal that holds when the principal may access the row for the operation (ADR-0292)."),
                         ("DeniesPrincipal", "The predicate that holds when <c>AllowsPrincipal</c> does not.")
                     }) {
                builder.AppendLine();
                builder.AppendLine($$"""
                                         /// <summary>{{what}}</summary>
                                         /// <param name="principals">Who holds which role and claim.</param>
                                         /// <param name="principalId">The principal's id in the statement, named with its table or alias: <c>u.id</c>.</param>
                                         /// <param name="operation">The operation.</param>
                                         /// <param name="alias">The alias the statement gives the row's table, when it gives one.</param>
                                         public static {{statement}} {{name}}<TKey>(
                                             global::Elarion.Sql.ISqlPrincipalDirectory<TKey> principals, string principalId, {{operation}} operation, string? alias = null)
                                             where TKey : notnull {
                                             return __rule.{{name}}(principals, principalId, operation, alias);
                                         }
                                     """);
            }

        builder.AppendLine("}");
        var fullName = filter.Namespace.Length == 0 ? filter.TypeName : filter.Namespace + "." + filter.TypeName;
        context.AddSource($"{HintNames.Sanitize(fullName)}.SqlResourceFilter.g.cs",
            SourceText.From(builder.ToString(), Encoding.UTF8));

        void Append(string property, string? value) {
            if (value is not null) builder.AppendLine($"        {property} = {value},");
        }

        static string? Column(ResourceColumnModel? column) {
            return column is null
                ? null
                : $"new({column.Token}, global::Elarion.Sql.SqlResourceValueKind.{column.Kind})";
        }

        static string? Text(string? text) {
            return text is null ? null : SourceLiterals.String(text);
        }

        static string? Methods(EquatableArray<string> methods) {
            return methods.Count == 0 ? null : "[" + string.Join(", ", methods) + "]";
        }
    }
}
