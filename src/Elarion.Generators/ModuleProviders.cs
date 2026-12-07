using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Shared incremental providers for module discovery and generation gating, so each generator
/// stops re-scanning the whole compilation on every edit.
/// </summary>
internal static class ModuleProviders {
    private const string AppModuleAttributeMetadataName = "Elarion.Abstractions.Modules.AppModuleAttribute";

    /// <summary>
    /// All <c>[AppModule]</c> declarations as a value-equatable array, recomputed only when an
    /// <c>[AppModule]</c> declaration changes. Replaces the full-compilation <c>ModuleScanner.Collect</c>.
    /// Same-named duplicates are collapsed to one deterministic winner (ordinal-first by metadata name) so
    /// every module-name-keyed emission (hint names, per-module extension methods) stays compilable; the
    /// duplicate itself is reported once, as ELMOD006, by the manifest generator that always runs alongside.
    /// </summary>
    /// <remarks>
    /// In a module part (<c>[assembly: ModulePart("Name")]</c>, ADR-0140) the result is the one module the assembly
    /// belongs to, scoped to the whole compilation, so every category generator registers the part's content as the
    /// module's; an <c>[AppModule]</c> declared beside it is reported (ELMOD015) and ignored.
    /// </remarks>
    public static IncrementalValueProvider<EquatableArray<ModuleScanner.Module>> CollectModules(
        IncrementalGeneratorInitializationContext context) {
        return context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AppModuleAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CreateModule(ctx))
            .Where(static module => module is not null)
            .Select(static (module, _) => module!)
            .Collect()
            .Combine(ModulePart(context))
            .Select(static (source, _) => {
                var (modules, part) = source;
                if (part is not null)
                    return new[] { part }.ToEquatableArray();

                return ModuleScanner
                    .DeduplicateByName(
                        modules.OrderBy(static m => m.Name, StringComparer.Ordinal),
                        static m => m.Name,
                        static m => m.MetadataName)
                    .ToEquatableArray();
            });
    }

    /// <summary>
    /// The module this assembly is a part of (<c>[assembly: ModulePart("Name")]</c>), as the synthetic module every
    /// generator registers the part's content under, or <see langword="null"/> when the assembly is no part. A cheap,
    /// compilation-fresh probe of the assembly attributes, projected to an equatable value.
    /// </summary>
    public static IncrementalValueProvider<ModuleScanner.Module?> ModulePart(
        IncrementalGeneratorInitializationContext context) {
        return context.CompilationProvider
            .Select(static (compilation, _) =>
                ModuleMembership.ReadAssemblyModule(compilation.Assembly) is { IsContracts: false } part
                    ? part.Name
                    : null)
            .Combine(RootNamespace(context))
            .Select(static (pair, _) =>
                pair.Left is { } name ? ModuleScanner.CreatePart(name, pair.Right) : null);
    }

    /// <summary>
    /// The module this assembly names with <c>[assembly: ModulePart]</c> or <c>[assembly: ModuleContracts]</c>, or
    /// <see langword="null"/>.
    /// </summary>
    public static IncrementalValueProvider<ModuleMembership.AssemblyModule?> AssemblyModule(
        IncrementalGeneratorInitializationContext context) {
        return context.CompilationProvider
            .Select(static (compilation, _) => ModuleMembership.ReadAssemblyModule(compilation.Assembly));
    }

    /// <summary>
    /// The namespace the assembly-wide generated statics (<c>ElarionPermissions</c>, <c>ElarionFeatureFlags</c>, …)
    /// are emitted into: the project's <c>RootNamespace</c>, or the assembly name without one. One definition, so a
    /// generator that references such a static from its own output names the namespace the static is emitted into.
    /// </summary>
    public static IncrementalValueProvider<string> RootNamespace(IncrementalGeneratorInitializationContext context) {
        return context.CompilationProvider
            .Select(static (compilation, _) => compilation.AssemblyName ?? string.Empty)
            .Combine(context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
                options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var ns) ? ns : null))
            .Select(static (pair, _) => string.IsNullOrEmpty(pair.Right) ? pair.Left : pair.Right!);
    }

    /// <summary>
    /// Whether the assembly is the host, the application assembly that gets the bootstrapper (ADR-0152): generation is on
    /// and it is an executable that is no test project, unless the <c>ElarionBootstrapper</c> build property says
    /// otherwise. Projected to a <see cref="bool"/>.
    /// </summary>
    public static IncrementalValueProvider<bool> IsHost(IncrementalGeneratorInitializationContext context) {
        return context.CompilationProvider
            .Select(static (compilation, _) => compilation.Options.OutputKind)
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (pair, _) => ElarionBuildProperties.IsBootstrapperHost(pair.Right.GlobalOptions, pair.Left));
    }

    /// <summary>
    /// Whether Elarion generates in this assembly (ADR-0152): wherever the generator runs, unless the
    /// <c>ElarionGeneration</c> build property is <c>false</c>. Projected to a <see cref="bool"/>, so downstream nodes
    /// only re-run when the property changes.
    /// </summary>
    public static IncrementalValueProvider<bool> GenerationEnabled(IncrementalGeneratorInitializationContext context) {
        return context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            ElarionBuildProperties.IsGenerationEnabled(options.GlobalOptions));
    }

    private static ModuleScanner.Module? CreateModule(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type) return null;

        foreach (var attribute in ctx.Attributes)
            if (attribute.ConstructorArguments.Length > 0 &&
                attribute.ConstructorArguments[0].Value is string name) {
                var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing
                    ? containing.ToDisplayString()
                    : string.Empty;
                return new ModuleScanner.Module(name, ns, type.Name, ModuleScanner.BuildMetadataName(type));
            }

        return null;
    }
}
