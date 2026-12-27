using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Shared discovery of <c>[RequirePermission(resource, verb)]</c>/<c>[DeclarePermission(resource, verb)]</c>/
/// <c>[RequireRole("…")]</c> off a class or record (a handler, a client-event contract, a row-level rule), and of the
/// permission an operation requires by default — its own name (ADR-0141) — used by
/// both <see cref="ElarionManifestGenerator"/> (which records them in the assembly manifest for cross-assembly
/// aggregation) and <see cref="PermissionCatalogGenerator"/> (which emits the runtime catalog contributions and
/// the compile-time <c>ElarionPermissions</c> static). Keeping it in one place means the two generators can never
/// drift on how a requirement is read or how the permission string is composed.
/// </summary>
internal static class PermissionDiscovery {
    public const string RequirePermissionAttributeMetadataName =
        "Elarion.Abstractions.Authorization.RequirePermissionAttribute";

    public const string RequireRoleAttributeMetadataName =
        "Elarion.Abstractions.Authorization.RequireRoleAttribute";

    /// <summary>Contributes a permission to the catalog without requiring it (same <c>(resource, verb)</c> shape).</summary>
    public const string DeclarePermissionAttributeMetadataName =
        "Elarion.Abstractions.Authorization.DeclarePermissionAttribute";

    /// <summary>
    /// The syntax a permission or role attribute can sit on. A <c>record</c> is a class too: matching only
    /// <c>ClassDeclarationSyntax</c> silently dropped an attribute on a record from the catalog.
    /// </summary>
    public static bool IsTypeCarrier(SyntaxNode node) {
        return node is ClassDeclarationSyntax or RecordDeclarationSyntax;
    }

    // Must match RequirePermissionAttribute.Separator — the resource/verb join in the composed permission string.
    public const string Separator = ".";

    /// <summary>
    /// A permission as <c>(resource, verb)</c> plus the composed <c>{resource}.{verb}</c> string. An operation name
    /// without a dot has the resource <c>""</c> and is its own verb.
    /// </summary>
    public sealed record PermissionValue(string Resource, string Verb, string Permission);

    /// <summary>
    /// Every <c>[RequirePermission]</c>/<c>[DeclarePermission]</c> on one type, or the implicit permission of one
    /// operation (<see cref="IsImplicit"/>). <see cref="Kind"/> is the kind of the operation when the type is a
    /// handler, which places its permissions in the catalog's <c>Queries</c> or <c>Commands</c> group; null otherwise.
    /// </summary>
    public sealed record PermissionGuard(
        string HandlerFqn,
        string Namespace,
        EquatableArray<PermissionValue> Values,
        LocationInfo Location,
        OperationDefaults.Kind? Kind = null,
        bool IsImplicit = false);

    /// <summary>Composes a permission string; a resource of <c>""</c> leaves the verb alone.</summary>
    public static string Compose(string resource, string verb) {
        return resource.Length == 0 ? verb : resource + Separator + verb;
    }

    /// <summary>
    /// Resolves the implicit permission of every handler candidate (<see cref="HandlerCandidates.Identify"/>) against
    /// the current compilation, by the rule the handler registration generator enforces
    /// (<see cref="OperationDefaults.TakesImplicitRequirement"/>): the operation's name, explicit or inferred and
    /// prefixed with its owning module.
    /// </summary>
    public static EquatableArray<PermissionGuard> ResolveOperationPermissions(
        EquatableArray<string> candidates,
        EquatableArray<ModuleScanner.Module> modules,
        Compilation compilation,
        CancellationToken ct) {
        var result = ImmutableArray.CreateBuilder<PermissionGuard>();
        foreach (var name in candidates) {
            ct.ThrowIfCancellationRequested();
            if (compilation.Assembly.GetTypeByMetadataName(name) is not { IsAbstract: false, IsGenericType: false } type)
                continue;

            ITypeSymbol request;
            bool canRefuse;
            if (HandlerShape.FindHandlerInterface(type) is { } unary) {
                request = unary.TypeArguments[0];
                canRefuse = OperationDefaults.CanRefuse(unary.TypeArguments[1], compilation);
            }
            else if (HandlerShape.FindStreamHandlerInterface(type) is { } stream) {
                request = stream.TypeArguments[0];
                canRefuse = true;
            }
            else {
                continue;
            }

            if (!OperationDefaults.TakesImplicitRequirement(type, canRefuse))
                continue;

            var ns = Namespace(type);
            var operation = OperationDefaults.OperationName(
                type, ModuleScanner.FindBest(ns, modules.AsImmutableArray)?.Name);
            var value = new PermissionValue(
                OperationDefaults.Resource(operation) ?? "", OperationDefaults.Verb(operation), operation);
            result.Add(new PermissionGuard(
                type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ns,
                ImmutableArray.Create(value),
                LocationInfo.From(type),
                OperationDefaults.KindOf(request),
                IsImplicit: true));
        }

        return result.ToImmutable();
    }

    // The kind of a handler's operation, or null when the type is not a handler.
    private static OperationDefaults.Kind? KindOf(INamedTypeSymbol type) {
        var handler = HandlerShape.FindHandlerInterface(type) ?? HandlerShape.FindStreamHandlerInterface(type);
        return handler is null ? null : OperationDefaults.KindOf(handler.TypeArguments[0]);
    }

    /// <summary>Every <c>[RequireRole]</c> on one handler.</summary>
    public sealed record RoleGuard(
        string HandlerFqn,
        string Namespace,
        EquatableArray<string> Values,
        LocationInfo Location);

    public static PermissionGuard? ReadPermissions(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
            return null;

        // The alternatives of a [RequirePermission] (AnyOf) stay out: each is another requirement's permission, usually
        // another module's, and the module that owns it lists it.
        var values = ImmutableArray.CreateBuilder<PermissionValue>();
        foreach (var attribute in ctx.Attributes)
            if (MemberPermissionDiscovery.ReadArguments(attribute, ctx.SemanticModel.Compilation) is var (resource, verb, _))
                values.Add(new PermissionValue(resource, verb, resource + Separator + verb));

        if (values.Count == 0)
            return null;

        return new PermissionGuard(
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            Namespace(type),
            values.ToImmutable().ToEquatableArray(),
            LocationInfo.From(type),
            KindOf(type));
    }

    public static RoleGuard? ReadRoles(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
            return null;

        var values = ImmutableArray.CreateBuilder<string>();
        foreach (var attribute in ctx.Attributes)
            if (attribute.ConstructorArguments.Length > 0 &&
                attribute.ConstructorArguments[0].Value is string value &&
                !string.IsNullOrWhiteSpace(value))
                values.Add(value);

        if (values.Count == 0)
            return null;

        return new RoleGuard(
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            Namespace(type),
            values.ToImmutable().ToEquatableArray(),
            LocationInfo.From(type));
    }

    /// <summary>A module's bundle of its permissions for one task (ADR-0217).</summary>
    public const string PermissionSetAttributeMetadataName =
        "Elarion.Abstractions.Authorization.PermissionSetAttribute";

    private const string AppModuleAttributeMetadataName = "Elarion.Abstractions.Modules.AppModuleAttribute";

    /// <summary>One <c>[PermissionSet]</c>, as declared: name, label, description and the permissions it lists.</summary>
    public sealed record PermissionSetValue(
        string Name,
        string Label,
        string? Description,
        EquatableArray<string> Permissions,
        LocationInfo Location);

    /// <summary>
    /// Every <c>[PermissionSet]</c> on one type, with the module the type declares (<see langword="null"/> when it
    /// carries no <c>[AppModule]</c>, which the catalog generator reports).
    /// </summary>
    public sealed record PermissionSetCarrier(
        string TypeName,
        string? ModuleName,
        EquatableArray<PermissionSetValue> Sets,
        LocationInfo Location);

    public static PermissionSetCarrier? ReadPermissionSets(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
            return null;

        var sets = ImmutableArray.CreateBuilder<PermissionSetValue>();
        foreach (var attribute in ctx.Attributes) {
            if (attribute.ConstructorArguments.Length < 2 ||
                attribute.ConstructorArguments[0].Value is not string name ||
                attribute.ConstructorArguments[1].Value is not string label)
                continue;

            string? description = null;
            var permissions = ImmutableArray<string>.Empty;
            foreach (var argument in attribute.NamedArguments)
                switch (argument.Key) {
                    case "Description":
                        description = argument.Value.Value as string;
                        break;
                    case "Permissions" when argument.Value.Kind == TypedConstantKind.Array:
                        permissions = argument.Value.Values
                            .Select(static value => value.Value as string)
                            .Where(static value => !string.IsNullOrWhiteSpace(value))
                            .Select(static value => value!)
                            .ToImmutableArray();
                        break;
                }

            sets.Add(new PermissionSetValue(
                name, label, description, permissions.ToEquatableArray(),
                LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation())));
        }

        if (sets.Count == 0)
            return null;

        string? moduleName = null;
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == AppModuleAttributeMetadataName &&
                attribute.ConstructorArguments.Length > 0 &&
                attribute.ConstructorArguments[0].Value is string module && module.Length > 0)
                moduleName = module;

        return new PermissionSetCarrier(
            type.ToDisplayString(), moduleName, sets.ToImmutable().ToEquatableArray(), LocationInfo.From(type));
    }

    /// <summary>
    /// The id of a module's set, <c>{module}:{name}</c> with the module in camel case; must match
    /// <c>PermissionSetAttribute.IdOf</c>.
    /// </summary>
    public static string SetId(string module, string name) {
        return module.Length == 0 ? ":" + name : char.ToLowerInvariant(module[0]) + module.Substring(1) + ":" + name;
    }

    /// <summary>Whether a set's name is a camel-case identifier: a lowercase ASCII letter, then letters and digits.</summary>
    public static bool IsValidSetName(string name) {
        if (name.Length == 0 || name[0] < 'a' || name[0] > 'z')
            return false;

        foreach (var ch in name)
            if (!(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'))
                return false;

        return true;
    }

    private static string Namespace(INamedTypeSymbol type) {
        return type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : "";
    }
}
