using System.Collections.Immutable;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.EntityFrameworkCore.Generators;

/// <summary>
/// Source generator that fills every partial class annotated with <c>[ResourceFilter&lt;TEntity&gt;]</c> with a
/// strongly-typed, reflection-free <c>IQueryAuthorizer&lt;TEntity&gt;</c> data-level authorization predicate.
/// The predicate composes the declared rules as <c>AND(scope rules) AND OR(grant rules)</c> — a row is visible
/// when it satisfies every scope (tenant) and at least one grant (owner, or a share recorded in the grants
/// table for the caller's user/roles) — as a plain typed expression the query provider translates to SQL.
/// A filter over a <c>[SqlRecord]</c> belongs to the SQL tier, whose generator completes it (ADR-0287).
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ResourceFilterGenerator : IIncrementalGenerator {
    private const string ResourceFilterAttributeName = ElarionGeneratorConventions.ResourceFilterAttribute;
    private const string CurrentUserType = "global::Elarion.Abstractions.Identity.ICurrentUser";
    private const string OperationType = "global::Elarion.Abstractions.Authorization.ResourceOperation";
    private const string QueryAuthorizerType = ElarionGeneratorConventions.QueryAuthorizerTypeFqn;
    private const string GrantSourceType = "global::Elarion.Authorization.EntityFrameworkCore.IResourceGrantSource";

    private const string PrincipalQueryAuthorizerType =
        "global::Elarion.EntityFrameworkCore.Authorization.IPrincipalQueryAuthorizer";

    private const string PrincipalDirectoryType = "global::Elarion.EntityFrameworkCore.Authorization.IPrincipalDirectory";
    private const string QueryableType = "global::System.Linq.Queryable";
    private const string ServiceCollectionType = "global::Microsoft.Extensions.DependencyInjection.IServiceCollection";

    private const string ServiceCollectionExtensions =
        "global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions";

    private static readonly DiagnosticDescriptor UnknownProperty = new(
        "ELRES001",
        "ResourceFilter property does not match a property",
        "Entity '{0}' has a [ResourceFilter] rule property '{1}' that does not match any property; no filter will be generated",
        "Elarion.EntityFrameworkCore",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor UnsupportedPropertyType = new(
        "ELRES002",
        "ResourceFilter property type is not supported",
        "Entity '{0}' has a [ResourceFilter] rule property '{1}' of type '{2}', which is not supported; use a non-nullable Guid, string, int, or long; no filter will be generated",
        "Elarion.EntityFrameworkCore",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidFilterClass = new(
        "ELRES003",
        "ResourceFilter class must be a top-level partial class",
        "ResourceFilter class '{0}' must be a non-nested partial class; the generator emits the filter definition into it",
        "Elarion.EntityFrameworkCore",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor NoRules = new(
        "ELRES004",
        "ResourceFilter declares no rules",
        "ResourceFilter class '{0}' declares no rules; set OwnerProperty, TenantProperty, Shared, Allow, and/or Require so a predicate can be generated",
        "Elarion.EntityFrameworkCore",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor SharedWithoutResourceType = new(
        "ELRES005",
        "ResourceFilter Shared rule requires ResourceTypeName",
        "ResourceFilter class '{0}' sets Shared = true but no ResourceTypeName; set ResourceTypeName so the grant lookup can match the resource type",
        "Elarion.EntityFrameworkCore",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidRuleMember = new(
        "ELRES006",
        "ResourceFilter Allow or Require names no rule",
        "ResourceFilter class '{0}' names '{1}' in {2}, which is not a static property or field of the class typed IQueryAuthorizer<{3}>; state the rule with QueryAuthorizers",
        "Elarion.EntityFrameworkCore",
        DiagnosticSeverity.Error,
        true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var targets = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ResourceFilterAttributeName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => GetTarget(ctx))
            .WithTrackingName("ResourceFilterTargets");

        context.RegisterSourceOutput(
            targets,
            static (spc, target) => {
                if (target is null) return;

                foreach (var diagnostic in target.Diagnostics) spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                if (target.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)) return;

                Emit(spc, target);
            });
    }

    private static ResourceFilterTarget? GetTarget(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol filterClass) return null;

        // The filter class carries the definition; the entity comes from the generic type argument.
        if (ctx.Attributes.Length == 0 ||
            ctx.Attributes[0].AttributeClass is not { TypeArguments.Length: 1 } attributeClass ||
            attributeClass.TypeArguments[0] is not INamedTypeSymbol entity ||
            ElarionGeneratorConventions.IsSqlRecord(entity))
            return null;

        var location = LocationModel.From(filterClass);
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticModel>();

        // The generator completes the class as a partial; a nested or non-partial class cannot be filled.
        var isPartial = ctx.TargetNode is TypeDeclarationSyntax typeDecl &&
                        typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword);
        if (!isPartial || filterClass.ContainingType is not null)
            diagnostics.Add(DiagnosticModel.Create(InvalidFilterClass, location, filterClass.Name));

        string? ownerProperty = null;
        string? tenantProperty = null;
        var tenantClaimType = "tenant";
        var shared = false;
        string? resourceTypeName = null;
        var idProperty = "Id";
        string? bypassPermission = null;
        string? bypassRole = null;
        var allow = EquatableArray<string>.Empty;
        var require = EquatableArray<string>.Empty;
        foreach (var argument in ctx.Attributes[0].NamedArguments)
            switch (argument.Key) {
                case "OwnerProperty":
                    ownerProperty = argument.Value.Value as string;
                    break;
                case "TenantProperty":
                    tenantProperty = argument.Value.Value as string;
                    break;
                case "TenantClaimType":
                    if (argument.Value.Value is string claim && claim.Length > 0) tenantClaimType = claim;

                    break;
                case "Shared":
                    shared = argument.Value.Value is true;
                    break;
                case "ResourceTypeName":
                    resourceTypeName = argument.Value.Value as string;
                    break;
                case "IdProperty":
                    if (argument.Value.Value is string id && id.Length > 0) idProperty = id;

                    break;
                case "BypassPermission":
                    if (argument.Value.Value is string bypass && bypass.Length > 0) bypassPermission = bypass;

                    break;
                case "BypassRole":
                    if (argument.Value.Value is string role && role.Length > 0) bypassRole = role;

                    break;
                case "Allow":
                    allow = RuleMembers(argument.Key, argument.Value);
                    break;
                case "Require":
                    require = RuleMembers(argument.Key, argument.Value);
                    break;
            }

        var rules = ImmutableArray.CreateBuilder<RuleModel>();
        var properties = GetAccessibleProperties(entity);

        // Owner is a grant rule (OR-combined); tenant is a scope rule (AND-combined). Order is fixed so the
        // emitted source is byte-identical across runs.
        if (!string.IsNullOrEmpty(ownerProperty))
            AddPropertyRule(rules, diagnostics, properties, entity, location, RuleKindGrant, ownerProperty!, null);

        if (!string.IsNullOrEmpty(tenantProperty))
            AddPropertyRule(rules, diagnostics, properties, entity, location, RuleKindScope, tenantProperty!,
                tenantClaimType);

        string? idParseKind = null;
        if (shared) {
            if (string.IsNullOrEmpty(resourceTypeName))
                diagnostics.Add(DiagnosticModel.Create(SharedWithoutResourceType, location, filterClass.Name));

            if (!properties.TryGetValue(idProperty, out var idProp)) {
                diagnostics.Add(DiagnosticModel.Create(UnknownProperty, location, entity.Name, idProperty));
            }
            else {
                idParseKind = ResolveParseKind(idProp.Type);
                if (idParseKind is null)
                    diagnostics.Add(DiagnosticModel.Create(
                        UnsupportedPropertyType, location, entity.Name, idProperty, idProp.Type.ToDisplayString()));
            }
        }

        // A member that was refused above is not "no rule".
        if (string.IsNullOrEmpty(ownerProperty) && string.IsNullOrEmpty(tenantProperty) && !shared
            && allow.Count == 0 && require.Count == 0 && diagnostics.All(static d => d.Descriptor != InvalidRuleMember))
            diagnostics.Add(DiagnosticModel.Create(NoRules, location, filterClass.Name));

        return new ResourceFilterTarget(
            filterClass.Name,
            filterClass.ContainingNamespace.IsGlobalNamespace
                ? string.Empty
                : filterClass.ContainingNamespace.ToDisplayString(),
            filterClass.ToDisplayString(FullyQualified),
            entity.ToDisplayString(FullyQualified),
            rules.ToImmutable(),
            shared,
            resourceTypeName ?? string.Empty,
            idProperty,
            idParseKind ?? string.Empty,
            diagnostics.ToImmutable(),
            bypassPermission,
            bypassRole,
            allow,
            require);

        // The further rules of the class, composed with QueryAuthorizers (ADR-0287).
        EquatableArray<string> RuleMembers(string list, TypedConstant value) {
            if (value.Kind != TypedConstantKind.Array || value.IsNull) return EquatableArray<string>.Empty;

            var names = ImmutableArray.CreateBuilder<string>();
            foreach (var item in value.Values) {
                var name = item.Value as string ?? string.Empty;
                if (filterClass.GetMembers(name).Any(IsRule))
                    names.Add(name);
                else
                    diagnostics.Add(DiagnosticModel.Create(
                        InvalidRuleMember, location, filterClass.Name, name, list, entity.Name));
            }

            return names.ToImmutable();
        }

        bool IsRule(ISymbol member) {
            var type = member switch {
                IPropertySymbol { IsStatic: true, IsIndexer: false, GetMethod: not null } property => property.Type,
                IFieldSymbol { IsStatic: true } field => field.Type,
                _ => null
            };
            return type is INamedTypeSymbol named && named.AllInterfaces.Add(named).Any(candidate =>
                candidate is { TypeArguments.Length: 1 }
                && "global::" + candidate.ContainingNamespace.ToDisplayString() + "." + candidate.Name == QueryAuthorizerType
                && SymbolEqualityComparer.Default.Equals(candidate.TypeArguments[0], entity));
        }
    }

    private static void AddPropertyRule(
        ImmutableArray<RuleModel>.Builder rules,
        ImmutableArray<DiagnosticModel>.Builder diagnostics,
        Dictionary<string, IPropertySymbol> properties,
        INamedTypeSymbol entity,
        LocationModel location,
        string kind,
        string propertyName,
        string? claimType) {
        if (!properties.TryGetValue(propertyName, out var property)) {
            diagnostics.Add(DiagnosticModel.Create(UnknownProperty, location, entity.Name, propertyName));
            return;
        }

        var parseKind = ResolveParseKind(property.Type);
        if (parseKind is null) {
            diagnostics.Add(DiagnosticModel.Create(
                UnsupportedPropertyType, location, entity.Name, propertyName, property.Type.ToDisplayString()));
            return;
        }

        rules.Add(new RuleModel(kind, propertyName, parseKind, claimType));
    }

    private static string? ResolveParseKind(ITypeSymbol type) {
        if (IsNullable(type)) return null;

        switch (type.SpecialType) {
            case SpecialType.System_String:
                return "string";
            case SpecialType.System_Int32:
                return "int";
            case SpecialType.System_Int64:
                return "long";
        }

        return type.ToDisplayString() == "System.Guid" ? "guid" : null;
    }

    private static Dictionary<string, IPropertySymbol> GetAccessibleProperties(INamedTypeSymbol entity) {
        var result = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        for (var type = entity; type is not null; type = type.BaseType)
            foreach (var member in type.GetMembers())
                if (member is IPropertySymbol { IsStatic: false, GetMethod: not null } property &&
                    !result.ContainsKey(property.Name))
                    result.Add(property.Name, property);

        return result;
    }

    private static bool IsNullable(ITypeSymbol type) {
        if (type is INamedTypeSymbol named &&
            named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return true;

        return type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated;
    }

    private static void Emit(SourceProductionContext context, ResourceFilterTarget target) {
        var composed = target.Allow.Count > 0 || target.Require.Count > 0;
        if (target.Rules.IsEmpty && !target.Shared && !composed) return;

        var entity = target.EntityGlobalFqn;
        var className = target.ClassName;
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();

        var hasNamespace = target.ClassNamespace.Length > 0;
        if (hasNamespace) {
            sb.AppendLine($"namespace {target.ClassNamespace};");
            sb.AppendLine();
        }

        // Complete the user's partial filter class as the authorizer; the entity is referenced by its
        // fully-qualified name, so it can live in any namespace and stays free of authorization attributes.
        sb.AppendLine(
            $"partial class {className} : {QueryAuthorizerType}<{entity}>, {PrincipalQueryAuthorizerType}<{entity}>");
        sb.AppendLine("{");

        if (target.Shared) {
            // A shared filter consults the grants set (an EXISTS), so it is a scoped service rather than a
            // stateless singleton; the host registers it with Register (or the generated DI aggregation).
            sb.AppendLine($"    private readonly {GrantSourceType} __grants;");
            sb.AppendLine();
            sb.AppendLine($"    public {className}({GrantSourceType} grants) => __grants = grants;");
            sb.AppendLine();
            sb.AppendLine($"    public static void Register({ServiceCollectionType} services)");
            sb.AppendLine(
                $"        => {ServiceCollectionExtensions}.AddScoped<{QueryAuthorizerType}<{entity}>, {className}>(services);");
        }
        else {
            sb.AppendLine($"    public static {className} Specification {{ get; }} = new();");
            sb.AppendLine();
            sb.AppendLine($"    private {className}() {{ }}");
        }

        sb.AppendLine();
        if (composed)
            EmitComposition(sb, target, entity);
        else
            EmitRule(sb, target, entity);
        sb.AppendLine("}");

        // Hint name keys on the filter class (not the entity), mirroring the keyset generator.
        var hint = target.ClassGlobalFqn
            .Replace("global::", string.Empty)
            .Replace('.', '_')
            .Replace('+', '_');
        context.AddSource($"{hint}.ResourceFilter.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    // The rule in both directions: which rows a caller may access, and which principals may access a row.
    private static void EmitRule(StringBuilder sb, ResourceFilterTarget target, string entity) {
        if (target.Shared) EmitSharedGetFilter(sb, target, entity);
        else EmitGetFilter(sb, target, entity);

        sb.AppendLine();
        EmitPrincipalRelation(sb, target, entity);
    }

    // With Allow or Require the class is AllOf(tenant, Require..., AnyOf(own grants, Allow...)). The scope and the grants of
    // the properties become two parts, so that a further grant cannot leave the scope and the bypass cannot lift a further
    // scope; QueryAuthorizers composes them in both directions.
    private static void EmitComposition(StringBuilder sb, ResourceFilterTarget target, string entity) {
        const string authorizers = "global::Elarion.EntityFrameworkCore.Authorization.QueryAuthorizers";
        const string filterType = "global::System.Linq.Expressions.Expression<global::System.Func<";
        var scopeRules = target.Rules.Where(static rule => rule.Kind == RuleKindScope).ToImmutableArray();
        var grantRules = target.Rules.Where(static rule => rule.Kind != RuleKindScope).ToImmutableArray();
        // Without any grant every row of the scope is allowed, and there is nothing for a bypass to lift.
        var hasGrants = !grantRules.IsEmpty || target.Shared || target.Allow.Count > 0;
        var ownGrants = hasGrants && (!grantRules.IsEmpty || target.Shared
                                      || target.BypassPermission is not null || target.BypassRole is not null);

        var scopes = new List<string>();
        if (!scopeRules.IsEmpty) scopes.Add("new __Scope()");
        scopes.AddRange(target.Require);
        if (hasGrants) {
            var grants = new List<string>();
            if (ownGrants) grants.Add(target.Shared ? "new __Grants(__grants)" : "new __Grants()");
            grants.AddRange(target.Allow);
            scopes.Add($"{authorizers}.AnyOf<{entity}>({string.Join(", ", grants)})");
        }

        sb.AppendLine($"    private {QueryAuthorizerType}<{entity}>? __rule;");
        sb.AppendLine();
        sb.AppendLine("    // Composed at the first question: a static field another part of the class declares is set by then.");
        sb.AppendLine($"    private {QueryAuthorizerType}<{entity}> __Rule => __rule ??= {authorizers}.AllOf<{entity}>(");
        sb.AppendLine($"        {string.Join(",\n        ", scopes)});");
        sb.AppendLine();
        sb.AppendLine($"    public {filterType}{entity}, bool>>? GetFilter({CurrentUserType} user, {OperationType} operation)");
        sb.AppendLine("        => user.IsAuthenticated ? __Rule.GetFilter(user, operation) : __e => false;");
        sb.AppendLine();
        sb.AppendLine($"    public {filterType}{entity}, TKey, bool>> GetPrincipalRelation<TKey>(");
        sb.AppendLine($"        {PrincipalDirectoryType}<TKey> directory,");
        sb.AppendLine($"        {OperationType} operation)");
        sb.AppendLine("        where TKey : notnull");
        sb.AppendLine($"        => (({PrincipalQueryAuthorizerType}<{entity}>)__Rule).GetPrincipalRelation(directory, operation);");

        if (!scopeRules.IsEmpty)
            EmitPart("__Scope", target with {
                Rules = scopeRules, Shared = false, BypassPermission = null, BypassRole = null
            });
        if (ownGrants) EmitPart("__Grants", target with { Rules = grantRules });

        void EmitPart(string name, ResourceFilterTarget part) {
            var body = new StringBuilder();
            if (part.Shared) {
                body.AppendLine($"    private readonly {GrantSourceType} __grants;");
                body.AppendLine();
                body.AppendLine($"    public {name}({GrantSourceType} grants) => __grants = grants;");
                body.AppendLine();
            }

            EmitRule(body, part, entity);
            sb.AppendLine();
            sb.AppendLine(
                $"    private sealed class {name} : {QueryAuthorizerType}<{entity}>, {PrincipalQueryAuthorizerType}<{entity}>");
            sb.AppendLine("    {");
            foreach (var line in body.ToString().TrimEnd().Split('\n'))
                sb.AppendLine(line.TrimEnd('\r') is { Length: > 0 } text ? "    " + text : string.Empty);
            sb.AppendLine("    }");
        }
    }

    private static void EmitGetFilter(StringBuilder sb, ResourceFilterTarget target, string entity) {
        sb.AppendLine(
            $"    public global::System.Linq.Expressions.Expression<global::System.Func<{entity}, bool>>? GetFilter(");
        sb.AppendLine($"        {CurrentUserType} user,");
        sb.AppendLine($"        {OperationType} operation)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (!user.IsAuthenticated)");
        sb.AppendLine("        {");
        sb.AppendLine("            return __e => false;");
        sb.AppendLine("        }");
        sb.AppendLine();

        var scopeTerms = EmitScopeRules(sb, target);
        EmitBypass(sb, target, scopeTerms);

        var grantTerms = new List<string>();
        for (var i = 0; i < target.Rules.Length; i++) {
            var rule = target.Rules[i];
            if (rule.Kind == RuleKindScope) continue;

            var keyVar = $"__key{i}";
            EmitKeyResolution(sb, rule, keyVar);
            sb.AppendLine();
            grantTerms.Add($"__e.{rule.PropertyName} == {keyVar}");
        }

        sb.AppendLine($"        return __e => {ComposeBody(scopeTerms, grantTerms)};");
        sb.AppendLine("    }");
    }

    private static void EmitSharedGetFilter(StringBuilder sb, ResourceFilterTarget target, string entity) {
        sb.AppendLine(
            $"    public global::System.Linq.Expressions.Expression<global::System.Func<{entity}, bool>>? GetFilter(");
        sb.AppendLine($"        {CurrentUserType} user,");
        sb.AppendLine($"        {OperationType} operation)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (!user.IsAuthenticated)");
        sb.AppendLine("        {");
        sb.AppendLine("            return __e => false;");
        sb.AppendLine("        }");
        sb.AppendLine();

        var scopeTerms = EmitScopeRules(sb, target);
        EmitBypass(sb, target, scopeTerms);

        var grantTerms = new List<string>();
        for (var i = 0; i < target.Rules.Length; i++) {
            var rule = target.Rules[i];
            var keyVar = $"__key{i}";
            if (rule.Kind == RuleKindScope) continue;

            if (rule.ParseKind == "string") {
                sb.AppendLine($"        var {keyVar} = user.UserId;");
                sb.AppendLine();
                grantTerms.Add($"__e.{rule.PropertyName} == {keyVar}");
            }
            else {
                // An owner key that does not parse just disqualifies the owner grant; a share may still apply.
                var okVar = $"__ok{i}";
                sb.AppendLine(
                    $"        var {okVar} = {TryParseMethod(rule.ParseKind)}(user.UserId, out var {keyVar});");
                sb.AppendLine();
                grantTerms.Add($"({okVar} && __e.{rule.PropertyName} == {keyVar})");
            }
        }

        sb.AppendLine("        var __op = operation.Name;");
        sb.AppendLine("        var __uid = user.UserId;");
        sb.AppendLine("        var __roles = user.Roles;");
        sb.AppendLine("        var __grantsQuery = __grants.Grants;");
        sb.AppendLine();

        var idExpression = target.IdParseKind == "string"
            ? $"__e.{target.IdProperty}"
            : $"__e.{target.IdProperty}.ToString()";
        grantTerms.Add(
            $"global::System.Linq.Queryable.Any(__grantsQuery, __g => __g.ResourceType == {Literal(target.ResourceTypeName)}"
            + $" && __g.ResourceId == {idExpression}"
            + " && __g.Operation == __op"
            + " && ((__g.PrincipalKind == \"user\" && __g.PrincipalId == __uid)"
            + " || (__g.PrincipalKind == \"role\" && global::System.Linq.Enumerable.Contains(__roles, __g.PrincipalId))))");

        sb.AppendLine($"        return __e => {ComposeBody(scopeTerms, grantTerms)};");
        sb.AppendLine("    }");
    }

    // The same rule with the principal left open: (row, principalId) => owner || bypass holder || grant. A principal's
    // roles and claims come from the directory instead of the live ICurrentUser. One strongly typed method per
    // principal id type the filter can relate rows to, so every comparison is an ordinary typed expression.
    private static void EmitPrincipalRelation(StringBuilder sb, ResourceFilterTarget target, string entity) {
        const string relationType = "global::System.Linq.Expressions.Expression<global::System.Func<";
        sb.AppendLine($"    public {relationType}{entity}, TKey, bool>> GetPrincipalRelation<TKey>(");
        sb.AppendLine($"        {PrincipalDirectoryType}<TKey> directory,");
        sb.AppendLine($"        {OperationType} operation)");
        sb.AppendLine("        where TKey : notnull");
        sb.AppendLine("    {");

        RuleModel? scope = null;
        RuleModel? owner = null;
        foreach (var rule in target.Rules)
            if (rule.Kind == RuleKindScope) scope ??= rule;
            else owner ??= rule;

        if (scope is not null) {
            // The tenant is a claim the forward filter parses; a stored claim cannot be compared with the column the
            // same way in SQL, and an answer that drops the scope would list principals of every tenant.
            sb.AppendLine("        throw new global::System.NotSupportedException(");
            sb.AppendLine(
                $"            {Literal($"'{target.ClassName}' scopes rows by the tenant claim ({scope.PropertyName}), which has no relation over stored principals. Declare the rule without TenantProperty to list the principals a row is visible to, and keep the rows of each tenant in a store of its own.")});");
            sb.AppendLine("    }");
            return;
        }

        // The owner column fixes the principal id type; a filter without one (sharing only) relates through the
        // grants' textual principal id and accepts every supported id type.
        var kinds = owner is not null ? new[] { owner.ParseKind } : new[] { "guid", "string", "int", "long" };
        foreach (var kind in kinds) {
            var key = KeyType(kind);
            sb.AppendLine($"        if (typeof(TKey) == typeof({key}))");
            sb.AppendLine("        {");
            sb.AppendLine(
                $"            return ({relationType}{entity}, TKey, bool>>)(object)__PrincipalRelation_{kind}(({PrincipalDirectoryType}<{key}>)(object)directory, operation);");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        var supported = string.Join(", ", kinds.Select(KeyDisplayName));
        sb.AppendLine("        throw new global::System.NotSupportedException(");
        sb.AppendLine(
            $"            {Literal($"'{target.ClassName}' relates rows to {supported} principal ids, but the principal directory lists ")} + typeof(TKey).Name + \" ids.\");");
        sb.AppendLine("    }");

        foreach (var kind in kinds) {
            sb.AppendLine();
            EmitTypedPrincipalRelation(sb, target, entity, owner, kind);
        }
    }

    private static void EmitTypedPrincipalRelation(
        StringBuilder sb, ResourceFilterTarget target, string entity, RuleModel? owner, string kind) {
        var key = KeyType(kind);
        sb.AppendLine(
            $"    private global::System.Linq.Expressions.Expression<global::System.Func<{entity}, {key}, bool>> __PrincipalRelation_{kind}(");
        sb.AppendLine($"        {PrincipalDirectoryType}<{key}> directory,");
        sb.AppendLine($"        {OperationType} operation)");
        sb.AppendLine("    {");

        var terms = new List<string>();
        if (owner is not null) terms.Add($"__e.{owner.PropertyName} == __p");

        if (target.BypassPermission is not null) {
            // The holders of the bypass permission as the forward filter's HoldsPermission sees them: its claim holders
            // and the members of the roles the host's grants give it to (ADR-0217); every principal when every
            // authenticated caller is granted it.
            sb.AppendLine("        var __permissionGrants = directory.Grants;");
            sb.AppendLine(
                $"        var __bypassEveryone = __permissionGrants.IsGrantedToAuthenticated({Literal(target.BypassPermission)});");
            sb.AppendLine("        var __bypassClaimType = __permissionGrants.PermissionClaimType;");
            sb.AppendLine(
                $"        var __bypassRoles = global::System.Linq.Enumerable.ToArray(__permissionGrants.RolesGranted({Literal(target.BypassPermission)}));");
            sb.AppendLine(
                $"        var __bypassPermission = {QueryableType}.Select({QueryableType}.Where(directory.Claims, __c => __c.Type == __bypassClaimType && __c.Value == {Literal(target.BypassPermission)}), __c => __c.PrincipalId);");
            sb.AppendLine(
                $"        var __bypassPermissionRoles = {QueryableType}.Select({QueryableType}.Where(directory.Roles, __r => global::System.Linq.Enumerable.Contains(__bypassRoles, __r.Role)), __r => __r.PrincipalId);");
            terms.Add(
                $"__bypassEveryone || {QueryableType}.Contains(__bypassPermission, __p) || {QueryableType}.Contains(__bypassPermissionRoles, __p)");
        }

        if (target.BypassRole is not null) {
            sb.AppendLine(
                $"        var __bypassRole = {QueryableType}.Select({QueryableType}.Where(directory.Roles, __r => __r.Role == {Literal(target.BypassRole)}), __r => __r.PrincipalId);");
            terms.Add($"{QueryableType}.Contains(__bypassRole, __p)");
        }

        if (target.Shared) {
            sb.AppendLine("        var __op = operation.Name;");
            sb.AppendLine("        var __grantsQuery = __grants.Grants;");
            sb.AppendLine("        var __rolesQuery = directory.Roles;");
            var idExpression = target.IdParseKind == "string"
                ? $"__e.{target.IdProperty}"
                : $"__e.{target.IdProperty}.ToString()";
            var principalText = kind == "string" ? "__p" : "__p.ToString()";
            terms.Add(
                $"{QueryableType}.Any(__grantsQuery, __g => __g.ResourceType == {Literal(target.ResourceTypeName)}"
                + $" && __g.ResourceId == {idExpression}"
                + " && __g.Operation == __op"
                + $" && ((__g.PrincipalKind == \"user\" && __g.PrincipalId == {principalText})"
                + $" || (__g.PrincipalKind == \"role\" && {QueryableType}.Any(__rolesQuery, __r => __r.PrincipalId == __p && __r.Role == __g.PrincipalId))))");
        }

        if (target.BypassPermission is not null || target.BypassRole is not null || target.Shared) sb.AppendLine();

        sb.AppendLine($"        return (__e, __p) => {string.Join(" || ", terms)};");
        sb.AppendLine("    }");
    }

    private static string KeyType(string parseKind) {
        return parseKind switch {
            "guid" => "global::System.Guid",
            "string" => "string",
            "int" => "int",
            "long" => "long",
            _ => "global::System.Guid"
        };
    }

    private static string KeyDisplayName(string parseKind) {
        return parseKind switch {
            "guid" => "Guid",
            "string" => "String",
            "int" => "Int32",
            "long" => "Int64",
            _ => "Guid"
        };
    }

    // Resolves every scope (tenant) rule first: a scope that cannot be resolved means no access at all (AND), so it
    // fails closed — for a bypass holder too.
    private static List<string> EmitScopeRules(StringBuilder sb, ResourceFilterTarget target) {
        var scopeTerms = new List<string>();
        for (var i = 0; i < target.Rules.Length; i++) {
            var rule = target.Rules[i];
            if (rule.Kind != RuleKindScope) continue;

            var keyVar = $"__key{i}";
            EmitKeyResolution(sb, rule, keyVar);
            sb.AppendLine();
            scopeTerms.Add($"__e.{rule.PropertyName} == {keyVar}");
        }

        return scopeTerms;
    }

    // A caller holding the bypass permission, or in the bypass role, skips the grant rules, never the scope: they see
    // every row of their own tenant (no restriction at all — null — only when the filter has no scope rule).
    private static void EmitBypass(StringBuilder sb, ResourceFilterTarget target, List<string> scopeTerms) {
        var conditions = new List<string>();
        if (target.BypassPermission is not null)
            conditions.Add($"user.HoldsPermission({Literal(target.BypassPermission)})");
        if (target.BypassRole is not null)
            conditions.Add($"user.IsInRole({Literal(target.BypassRole)})");
        if (conditions.Count == 0) return;

        sb.AppendLine($"        if ({string.Join(" || ", conditions)})");
        sb.AppendLine("        {");
        sb.AppendLine(scopeTerms.Count == 0
            ? "            return null;"
            : $"            return __e => {string.Join(" && ", scopeTerms)};");
        sb.AppendLine("        }");
        sb.AppendLine();
    }

    private static string ComposeBody(List<string> scopeTerms, List<string> grantTerms) {
        if (scopeTerms.Count > 0 && grantTerms.Count > 0)
            return string.Join(" && ", scopeTerms) + " && (" + string.Join(" || ", grantTerms) + ")";

        if (grantTerms.Count > 0) return string.Join(" || ", grantTerms);

        // Only the part of a composed rule that holds nothing but a bypass has neither: it grants its holders alone.
        return scopeTerms.Count > 0 ? string.Join(" && ", scopeTerms) : "false";
    }

    private static void EmitKeyResolution(StringBuilder sb, RuleModel rule, string keyVar) {
        var source = rule.ClaimType is null
            ? "user.UserId"
            : $"global::System.Linq.Enumerable.FirstOrDefault(user.GetClaimValues({Literal(rule.ClaimType)}))";

        if (rule.ParseKind == "string") {
            sb.AppendLine($"        var {keyVar} = {source};");
            if (rule.ClaimType is not null) {
                sb.AppendLine($"        if ({keyVar} is null)");
                sb.AppendLine("        {");
                sb.AppendLine("            return __e => false;");
                sb.AppendLine("        }");
            }

            return;
        }

        sb.AppendLine($"        if (!{TryParseMethod(rule.ParseKind)}({source}, out var {keyVar}))");
        sb.AppendLine("        {");
        sb.AppendLine("            return __e => false;");
        sb.AppendLine("        }");
    }

    private static string TryParseMethod(string parseKind) {
        return parseKind switch {
            "guid" => "global::System.Guid.TryParse",
            "int" => "global::System.Int32.TryParse",
            "long" => "global::System.Int64.TryParse",
            _ => "global::System.Guid.TryParse"
        };
    }

    // A C# string literal, quotes included, with every character that needs it escaped.
    private static string Literal(string value) {
        return SymbolDisplay.FormatLiteral(value, quote: true);
    }

    private const string RuleKindScope = "scope";
    private const string RuleKindGrant = "grant";

    private static readonly SymbolDisplayFormat FullyQualified = SymbolDisplayFormat.FullyQualifiedFormat;

    private sealed record RuleModel(string Kind, string PropertyName, string ParseKind, string? ClaimType);

    private sealed record ResourceFilterTarget(
        string ClassName,
        string ClassNamespace,
        string ClassGlobalFqn,
        string EntityGlobalFqn,
        EquatableArray<RuleModel> Rules,
        bool Shared,
        string ResourceTypeName,
        string IdProperty,
        string IdParseKind,
        EquatableArray<DiagnosticModel> Diagnostics,
        string? BypassPermission,
        string? BypassRole,
        EquatableArray<string> Allow,
        EquatableArray<string> Require);

    private sealed record DiagnosticModel(
        DiagnosticDescriptor Descriptor,
        LocationModel Location,
        EquatableArray<string> Args) {
        public DiagnosticSeverity Severity => Descriptor.DefaultSeverity;

        public static DiagnosticModel Create(DiagnosticDescriptor descriptor, LocationModel location,
            params string[] args) {
            return new DiagnosticModel(descriptor, location, args.ToImmutableArray());
        }

        public Diagnostic ToDiagnostic() {
            return Diagnostic.Create(Descriptor, Location.ToLocation(), [.. Args]);
        }
    }

    private readonly record struct LocationModel(string? FilePath, TextSpan Span, LinePositionSpan LineSpan) {
        public static LocationModel From(ISymbol symbol) {
            var location = symbol.Locations.FirstOrDefault();
            if (location is null || location.SourceTree is null) return new LocationModel(null, default, default);

            return new LocationModel(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
        }

        public Location? ToLocation() {
            return FilePath is null ? null : Location.Create(FilePath, Span, LineSpan);
        }
    }
}
