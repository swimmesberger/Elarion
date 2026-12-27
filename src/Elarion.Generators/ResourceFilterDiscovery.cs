using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Shared discovery for <c>[ResourceFilter&lt;TEntity&gt;]</c> and <c>[SqlResourceFilter&lt;TRecord&gt;]</c> specs, consumed by
/// <see cref="ElarionManifestGenerator"/> (publishing into the assembly manifest) and
/// <see cref="AppModuleDiscoveryGenerator"/> (registering specs declared in the bootstrapper compilation
/// itself), so the two discoveries cannot drift.
/// </summary>
internal static class ResourceFilterDiscovery {
    /// <summary>Every registered resource filter of the compilation, of the EF Core and of the SQL tier, sorted.</summary>
    public static IncrementalValueProvider<EquatableArray<ElarionManifest.ResourceFilter>> Collect(
        IncrementalGeneratorInitializationContext context) {
        return Find(ElarionGeneratorConventions.ResourceFilterAttribute)
            .Combine(Find(ElarionGeneratorConventions.SqlResourceFilterAttribute))
            .Select(static (pair, _) => pair.Left.Concat(pair.Right.Select(static filter => filter with { IsSql = true }))
                .OrderBy(static filter => filter.SpecFqn, StringComparer.Ordinal)
                .ToEquatableArray());

        IncrementalValueProvider<ImmutableArray<ElarionManifest.ResourceFilter>> Find(string attribute) {
            return context.SyntaxProvider
                .ForAttributeWithMetadataName(
                    attribute,
                    static (node, _) => node is ClassDeclarationSyntax,
                    static (ctx, _) => CreateResourceFilter(ctx))
                .Where(static filter => filter is not null)
                .Select(static (filter, _) => filter!)
                .Collect();
        }
    }

    /// <summary>
    /// The registration of <paramref name="filter"/> as a statement over <c>services</c>, for the bootstrapper and for the
    /// registrar of a non-public filter. Each is a TryAdd: what the application registered itself (a composed rule, a
    /// check of its own) is the whole rule and stays.
    /// </summary>
    public static string Registration(ElarionManifest.ResourceFilter filter) {
        if (filter.IsSql)
            return $"{ElarionGeneratorConventions.AddSqlResourceFilterFqn}<{filter.EntityFqn}, {filter.SpecFqn}>(services);";

        var serviceType = $"{ElarionGeneratorConventions.QueryAuthorizerTypeFqn}<{filter.EntityFqn}>";
        return filter.IsShared
            // A shared filter consults the grants set (an EXISTS), so it is a scoped service.
            ? $"{TryAddExtensions}.TryAddScoped<{serviceType}, {filter.SpecFqn}>(services);"
            // A field-only filter is a stateless singleton exposed as the static Specification.
            : $"{TryAddExtensions}.TryAddSingleton<{serviceType}>(services, {filter.SpecFqn}.{ElarionGeneratorConventions.ResourceFilterSpecificationMember});";
    }

    private const string TryAddExtensions =
        "global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions";

    private static ElarionManifest.ResourceFilter? CreateResourceFilter(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol specType)
            return null;

        if (ctx.Attributes.Length == 0 ||
            ctx.Attributes[0].AttributeClass is not { TypeArguments.Length: 1 } attributeClass ||
            attributeClass.TypeArguments[0] is not INamedTypeSymbol entity)
            return null;

        var shared = false;
        foreach (var named in ctx.Attributes[0].NamedArguments)
            switch (named.Key) {
                case "Shared" when named.Value.Value is true:
                    shared = true;
                    break;
                // A building block of a composed rule: the application registers the composition, so the filter is
                // neither published in the manifest nor registered by the bootstrapper.
                case "Register" when named.Value.Value is false:
                    return null;
            }

        var ns = specType.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : string.Empty;
        // Another assembly's bootstrapper can name only public types; a non-public filter (or entity) is registered
        // through a public registrar its own assembly's manifest generator emits.
        var registrar = IsPublic(specType) && IsPublic(entity)
            ? null
            : "global::" + (ns.Length == 0 ? string.Empty : ns + ".") + specType.Name + RegistrarSuffix;
        return new ElarionManifest.ResourceFilter(
            specType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            entity.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            specType.ContainingNamespace?.ToDisplayString() ?? string.Empty,
            shared,
            registrar);
    }

    /// <summary>The suffix of the public registrar class emitted next to a non-public filter.</summary>
    public const string RegistrarSuffix = "ElarionRegistration";

    private static bool IsPublic(ITypeSymbol type) {
        if (type is INamedTypeSymbol { IsGenericType: true } generic && generic.TypeArguments.Any(a => !IsPublic(a)))
            return false;

        for (var current = type; current is not null; current = current.ContainingType)
            if (current.DeclaredAccessibility != Accessibility.Public)
                return false;

        return true;
    }
}
