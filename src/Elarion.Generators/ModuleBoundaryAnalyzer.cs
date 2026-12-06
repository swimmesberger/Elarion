using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// Enforces the export rule of the module model (ADR-0140), one rule per boundary: inside an assembly, a type of one
/// <c>[AppModule]</c> may depend on a type of <em>another</em> module only when it is a published
/// <c>[ModuleContract]</c> (<c>ELMOD002</c>); across assemblies, the assembly marked
/// <c>[assembly: ModuleContracts]</c> is the export, so a type of another module's implementation assembly is not
/// (<c>ELMOD002</c>), and a public type in an implementation assembly whose module has a contract assembly is
/// reported (<c>ELMOD011</c>).
/// </summary>
/// <remarks>
/// <para>
/// Membership is the one rule of <see cref="ModuleMembership"/>: a type of this assembly belongs to the module whose
/// <c>[AppModule]</c> namespace contains it, or to the module this assembly names with <c>[assembly: ModulePart]</c>;
/// a type of another assembly to the module that assembly names, or to the module of its manifest whose namespace
/// contains it. Everything under no module is shareable: the shared kernel (entities and value objects) and
/// platform-capability ports such as <c>IEmailSender</c>.
/// </para>
/// <para>
/// It inspects the <em>dependency surface</em> of each type (constructor parameters, fields, properties) — the place
/// foreign internals leak in via DI — rather than every reference, to stay precise and low-noise. A shared-kernel
/// entity is shareable because it lives <em>outside</em> a module, not because entities are special: a module that
/// deliberately owns its data by placing entities in its own namespace makes those entities module-internal, which is
/// how a mini bounded context earns data ownership (see ADR-0008).
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ModuleBoundaryAnalyzer : DiagnosticAnalyzer {
    private const string AppModuleAttributeMetadataName = "Elarion.Abstractions.Modules.AppModuleAttribute";
    private const string ModuleContractAttributeMetadataName = ElarionGeneratorConventions.ModuleContractAttribute;

    private static readonly DiagnosticDescriptor CrossModuleInternalReference = new(
        "ELMOD002",
        "Cross-module reference to a module-internal type",
        "Type '{0}' belongs to module '{1}'; module '{2}' must not depend on another module's internals — reach it through a [ModuleContract], or move the shared type out of the module",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true,
        "Everything under an [AppModule] is module-internal and not shareable across modules except a " +
        "published [ModuleContract], or, across assemblies, a type of the module's [assembly: ModuleContracts] " +
        "assembly; everything outside every module is shareable. Resolve a cross-module dependency by (a) using a " +
        "contract for a genuine, sparingly-used cross-module domain call, (b) depending on a platform-capability " +
        "port that lives outside the modules (the port/adapter pattern, like IEmailSender), or (c) moving shared " +
        "data and value types to the shared kernel (under no module). The analyzer inspects only the dependency " +
        "surface — constructor parameters, fields, and properties.");

    private static readonly DiagnosticDescriptor PublicImplementationType = new(
        "ELMOD011",
        "A module's implementation assembly exports a type",
        "Type '{0}' is public in an implementation assembly of module '{1}'; module '{1}' exports through its [assembly: ModuleContracts] assembly, so make the type internal or move it there",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true,
        "A module split into assemblies has one export: the assembly marked [assembly: ModuleContracts]. Its " +
        "implementation assemblies (the one that declares the [AppModule], and every [assembly: ModulePart]) " +
        "register their types through generated code of their own, so nothing outside them needs their types; a " +
        "public type there is a second export another module could start to depend on. The module class stays " +
        "public, because the host's bootstrapper calls it, and so do [ModuleEndpoints] classes. Request and " +
        "response types of the module's operations belong in the contract assembly, because the host names them " +
        "when it maps the operations.");

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(CrossModuleInternalReference, PublicImplementationType);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            var compilation = start.Compilation;
            var appModule = compilation.GetTypeByMetadataName(AppModuleAttributeMetadataName);
            if (appModule is null)
                return;

            var assemblyModule = ModuleMembership.ReadAssemblyModule(compilation.Assembly);
            var modules = CollectModules(compilation, appModule, start.CancellationToken);

            // This assembly's types belong to the module it names, or to its own modules; with neither, there is no
            // boundary to enforce.
            if (assemblyModule is null && modules.Count == 0)
                return;

            var state = new BoundaryState(
                compilation.Assembly,
                assemblyModule,
                modules,
                compilation.GetTypeByMetadataName(ModuleContractAttributeMetadataName),
                appModule,
                compilation.GetTypeByMetadataName(ElarionGeneratorConventions.ModuleEndpointsAttribute),
                ModulesWithContractAssembly(compilation));
            start.RegisterSymbolAction(symbolContext => AnalyzeType(symbolContext, state), SymbolKind.NamedType);
        });
    }

    private static void AnalyzeType(SymbolAnalysisContext context, BoundaryState state) {
        if (context.Symbol is not INamedTypeSymbol type || type.IsImplicitlyDeclared)
            return;

        var owner = state.OwnerOfLocal(type);
        if (owner is null)
            return; // The referencing type is not in any module: nothing to enforce.

        CheckExport(context, state, type, owner);

        foreach (var member in type.GetMembers())
            switch (member) {
                case IMethodSymbol { MethodKind: MethodKind.Constructor } ctor:
                    foreach (var parameter in ctor.Parameters)
                        Check(context, state, owner, parameter.Type, parameter.Locations);
                    break;
                case IFieldSymbol { IsImplicitlyDeclared: false } field:
                    Check(context, state, owner, field.Type, field.Locations);
                    break;
                case IPropertySymbol property:
                    Check(context, state, owner, property.Type, property.Locations);
                    break;
            }
    }

    // ELMOD011: in an implementation assembly of a module that has a contract assembly, only the module class and
    // [ModuleEndpoints] classes are public. A part assembly always counts: whatever it offers, its generated registrar
    // registers, so it has nothing to export.
    private static void CheckExport(SymbolAnalysisContext context, BoundaryState state, INamedTypeSymbol type,
        string owner) {
        if (type.ContainingType is not null || type.DeclaredAccessibility != Accessibility.Public)
            return;

        if (state.AssemblyModule is { IsContracts: true })
            return; // A contract assembly is the export.

        var isPart = state.AssemblyModule is { IsContracts: false };
        if (!isPart && !state.ModulesWithContractAssembly.Contains(owner))
            return; // A module in one assembly keeps the in-assembly rule: [ModuleContract] and ELMOD002.

        if (HasAttribute(type, state.AppModuleAttribute) || HasAttribute(type, state.ModuleEndpointsAttribute))
            return;

        context.ReportDiagnostic(Diagnostic.Create(
            PublicImplementationType,
            type.Locations.FirstOrDefault() ?? Location.None,
            type.Name,
            owner));
    }

    private static void Check(
        SymbolAnalysisContext context,
        BoundaryState state,
        string owner,
        ITypeSymbol referenced,
        ImmutableArray<Location> locations) {
        foreach (var candidate in Flatten(referenced)) {
            if (candidate is not INamedTypeSymbol named)
                continue;

            var local = SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, state.Assembly);
            var referencedModule = local ? state.OwnerOfLocal(named) : ModuleMembership.OwnerOfReferencedType(named);
            if (referencedModule is null || referencedModule == owner)
                continue;

            if (local ? HasAttribute(named, state.ContractAttribute) : ModuleMembership.IsReferencedContract(named))
                continue; // A published contract is the allowed cross-module surface.

            // Everything else owned by another module — entities, DTOs, [Service]s, handlers,
            // [EntityConfiguration]s — is module-internal. Shared types must live outside every module.
            context.ReportDiagnostic(Diagnostic.Create(
                CrossModuleInternalReference,
                locations.FirstOrDefault() ?? Location.None,
                named.Name,
                referencedModule,
                owner));
            return;
        }
    }

    private static IEnumerable<ITypeSymbol> Flatten(ITypeSymbol type) {
        yield return type;
        switch (type) {
            case INamedTypeSymbol { IsGenericType: true } named:
                foreach (var argument in named.TypeArguments)
                foreach (var nested in Flatten(argument))
                    yield return nested;
                break;
            case IArrayTypeSymbol array:
                foreach (var nested in Flatten(array.ElementType))
                    yield return nested;
                break;
        }
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol? attribute) {
        if (attribute is null)
            return false;

        foreach (var data in symbol.GetAttributes())
            if (SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute))
                return true;

        return false;
    }

    // The modules whose contract assembly this compilation references: their implementation assemblies export
    // nothing else (ELMOD011).
    private static ImmutableHashSet<string> ModulesWithContractAssembly(Compilation compilation) {
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            if (ModuleMembership.ReadAssemblyModule(assembly) is { IsContracts: true } contracts)
                names.Add(contracts.Name);

        return names.ToImmutable();
    }

    private static List<ModuleScanner.Module> CollectModules(Compilation compilation, INamedTypeSymbol appModule,
        CancellationToken ct) {
        var modules = new List<ModuleScanner.Module>();
        Walk(compilation.Assembly.GlobalNamespace, appModule, modules, ct);
        return modules;
    }

    private static void Walk(INamespaceSymbol namespaceSymbol, INamedTypeSymbol appModule,
        List<ModuleScanner.Module> modules, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();

        foreach (var type in namespaceSymbol.GetTypeMembers())
            Inspect(type, appModule, modules);

        foreach (var nested in namespaceSymbol.GetNamespaceMembers())
            Walk(nested, appModule, modules, ct);
    }

    private static void Inspect(INamedTypeSymbol type, INamedTypeSymbol appModule, List<ModuleScanner.Module> modules) {
        foreach (var data in type.GetAttributes()) {
            if (!SymbolEqualityComparer.Default.Equals(data.AttributeClass, appModule))
                continue;

            if (data.ConstructorArguments.Length > 0 && data.ConstructorArguments[0].Value is string name) {
                var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing
                    ? containing.ToDisplayString()
                    : string.Empty;
                modules.Add(new ModuleScanner.Module(name, ns, string.Empty, string.Empty));
            }

            break;
        }

        foreach (var nested in type.GetTypeMembers())
            Inspect(nested, appModule, modules);
    }

    private sealed record BoundaryState(
        IAssemblySymbol Assembly,
        ModuleMembership.AssemblyModule? AssemblyModule,
        IReadOnlyList<ModuleScanner.Module> Modules,
        INamedTypeSymbol? ContractAttribute,
        INamedTypeSymbol AppModuleAttribute,
        INamedTypeSymbol? ModuleEndpointsAttribute,
        ImmutableHashSet<string> ModulesWithContractAssembly) {
        /// <summary>The module a type of this assembly belongs to: the one the assembly names, or the module whose
        /// namespace contains it.</summary>
        public string? OwnerOfLocal(INamedTypeSymbol type) {
            if (AssemblyModule is { } named)
                return named.Name;

            var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing
                ? containing.ToDisplayString()
                : string.Empty;
            return ModuleScanner.FindBest(ns, Modules)?.Name;
        }
    }
}
