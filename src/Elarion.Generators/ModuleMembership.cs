using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// The one membership rule of the module model (ADR-0140): a type belongs to the module whose <c>[AppModule]</c>
/// namespace contains it, inside the assembly that declares the module, or to the module its assembly names with
/// <c>[assembly: ModulePart]</c> or <c>[assembly: ModuleContracts]</c>. Namespaces never match across assemblies.
/// </summary>
/// <remarks>
/// A contract assembly references only <c>Elarion.Abstractions</c> and bundles no generator, so nothing writes a
/// manifest for it: the assembly attributes are read from the referenced assembly's metadata here. A module of a
/// referenced implementation assembly is read from that assembly's Elarion manifest, which lists its modules with
/// their namespaces.
/// </remarks>
internal static class ModuleMembership {
    /// <summary>The module an assembly names, and whether it names it as its contract.</summary>
    internal sealed record AssemblyModule(string Name, bool IsContracts);

    private static readonly ConditionalWeakTable<IAssemblySymbol, Owners> Cache = new();

    /// <summary>
    /// The module an assembly names with <c>[assembly: ModulePart]</c> or <c>[assembly: ModuleContracts]</c>, or
    /// <see langword="null"/> when it names none. A part wins over a contract when an assembly (wrongly) names both,
    /// which <c>ELMOD015</c> reports.
    /// </summary>
    public static AssemblyModule? ReadAssemblyModule(IAssemblySymbol assembly) {
        AssemblyModule? contracts = null;
        foreach (var attribute in assembly.GetAttributes()) {
            if (attribute.ConstructorArguments.Length != 1 ||
                attribute.ConstructorArguments[0].Kind == TypedConstantKind.Array ||
                attribute.ConstructorArguments[0].Value is not string name ||
                name.Length == 0)
                continue;

            switch (attribute.AttributeClass?.ToDisplayString()) {
                case ElarionGeneratorConventions.ModulePartAttribute:
                    return new AssemblyModule(name, false);
                case ElarionGeneratorConventions.ModuleContractsAttribute:
                    contracts ??= new AssemblyModule(name, true);
                    break;
            }
        }

        return contracts;
    }

    /// <summary>
    /// The module a type of another assembly belongs to: the module its assembly names, or the module of that
    /// assembly's manifest whose namespace contains it. <see langword="null"/> for a type under no module.
    /// </summary>
    public static string? OwnerOfReferencedType(INamedTypeSymbol type) {
        if (type.ContainingAssembly is not { } assembly)
            return null;

        var owners = Cache.GetValue(assembly, static symbol => Owners.Read(symbol));
        if (owners.AssemblyModule is { } named)
            return named.Name;

        if (owners.Modules.Count == 0)
            return null;

        var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : string.Empty;
        return ModuleScanner.FindBest(ns, owners.Modules)?.Name;
    }

    /// <summary>
    /// The modules a referenced assembly is an implementation assembly of: the module a part names, or the modules its
    /// manifest declares. Empty for a contract assembly and for an assembly under no module.
    /// </summary>
    public static IReadOnlyList<string> ImplementationModulesOf(IAssemblySymbol assembly) {
        var owners = Cache.GetValue(assembly, static symbol => Owners.Read(symbol));
        if (owners.AssemblyModule is { } named)
            return named.IsContracts ? [] : [named.Name];

        return owners.Modules.Select(static m => m.Name).Distinct(StringComparer.Ordinal)
            .OrderBy(static n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>Whether a referenced assembly declares <paramref name="module"/> as opt-in (ADR-0317).</summary>
    public static bool IsOptIn(IAssemblySymbol assembly, string module) {
        return Cache.GetValue(assembly, static symbol => Owners.Read(symbol)).OptInModules.Contains(module);
    }

    /// <summary>
    /// Whether a type of another assembly is a published contract of its module: a type of a
    /// <c>[assembly: ModuleContracts]</c> assembly, or a type marked <c>[ModuleContract]</c>.
    /// </summary>
    public static bool IsReferencedContract(INamedTypeSymbol type) {
        if (type.ContainingAssembly is not { } assembly)
            return false;

        if (Cache.GetValue(assembly, static symbol => Owners.Read(symbol)).AssemblyModule is { IsContracts: true })
            return true;

        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == ElarionGeneratorConventions.ModuleContractAttribute)
                return true;

        return false;
    }

    /// <summary>
    /// The types of the referenced contract assemblies of <paramref name="module"/>, a module this compilation declares: none
    /// for a part, whose module's own assembly reads them.
    /// </summary>
    public static IEnumerable<INamedTypeSymbol> ContractTypesOf(string module, Compilation compilation) {
        if (ReadAssemblyModule(compilation.Assembly) is not null) return [];

        return compilation.SourceModule.ReferencedAssemblySymbols
            .Where(assembly => Cache.GetValue(assembly, static symbol => Owners.Read(symbol)).AssemblyModule is { IsContracts: true } named
                               && named.Name == module)
            .SelectMany(static assembly => JsonMetadataEmitter.AllTypes(assembly.GlobalNamespace));
    }

    /// <summary>What a referenced assembly says about membership: the module it names, and its manifest's modules.</summary>
    private sealed class Owners(
        AssemblyModule? assemblyModule, IReadOnlyList<ModuleScanner.Module> modules, HashSet<string> optIn) {
        public AssemblyModule? AssemblyModule { get; } = assemblyModule;

        public IReadOnlyList<ModuleScanner.Module> Modules { get; } = modules;

        public HashSet<string> OptInModules { get; } = optIn;

        public static Owners Read(IAssemblySymbol assembly) {
            var named = ReadAssemblyModule(assembly);
            if (named is not null)
                return new Owners(named, [], []);

            var modules = new List<ModuleScanner.Module>();
            var optIn = new HashSet<string>(StringComparer.Ordinal);
            foreach (var attribute in assembly.GetAttributes()) {
                if (attribute.AttributeClass is not { Name: "AssemblyMetadataAttribute" } ||
                    attribute.ConstructorArguments.Length != 2 ||
                    attribute.ConstructorArguments[0].Value is not ElarionManifest.ModuleKey ||
                    attribute.ConstructorArguments[1].Value is not string value ||
                    !ElarionManifest.TryDecodeModule(value, out var module) || module is null)
                    continue;

                modules.Add(new ModuleScanner.Module(module.ModuleName, module.Namespace, string.Empty, string.Empty));
                if (module.OptIn)
                    optIn.Add(module.ModuleName);
            }

            return new Owners(null, modules, optIn);
        }
    }
}
