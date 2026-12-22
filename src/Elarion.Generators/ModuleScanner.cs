using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Shared module model and longest-prefix namespace association, used by generators that group
/// transport- or runtime-registrations by owning module. Discovery is an incremental provider:
/// see <see cref="ModuleProviders.CollectModules(IncrementalGeneratorInitializationContext)"/>.
/// </summary>
internal static class ModuleScanner {
    /// <summary>
    /// Two <c>[AppModule]</c> declarations share one module name. Module names key the generated hint names,
    /// the per-module extension methods, the bootstrapper's switch cases, and configuration gating — a duplicate
    /// either crashes a generator (duplicate AddSource hint) or emits uncompilable code (CS0111/CS0152), so it
    /// is reported and only one deterministic winner is generated.
    /// </summary>
    public static readonly DiagnosticDescriptor DuplicateModuleName = new(
        "ELMOD006",
        "Duplicate [AppModule] name",
        "Modules '{0}' and '{1}' both declare the [AppModule] name '{2}'; module names must be unique across the "
        + "application — only '{0}' (ordinal-first by type name) is generated",
        "Elarion.Modules",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Collapses same-named module entries to one deterministic winner per name (ordinal-first by the entry's
    /// type identity), optionally reporting one <see cref="DuplicateModuleName"/> per discarded loser. Winner
    /// selection is independent of input order, so every generator that aggregates modules picks the same one.
    /// </summary>
    public static List<T> DeduplicateByName<T>(
        IEnumerable<T> entries,
        Func<T, string> nameSelector,
        Func<T, string> typeIdSelector,
        List<DiagnosticInfo>? diagnostics = null) {
        var order = new List<string>();
        var groups = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        foreach (var entry in entries) {
            var name = nameSelector(entry);
            if (!groups.TryGetValue(name, out var group)) {
                group = [];
                groups[name] = group;
                order.Add(name);
            }

            group.Add(entry);
        }

        var result = new List<T>(order.Count);
        foreach (var name in order) {
            var group = groups[name];
            group.Sort((left, right) =>
                string.Compare(typeIdSelector(left), typeIdSelector(right), StringComparison.Ordinal));
            result.Add(group[0]);

            if (diagnostics is null)
                continue;

            for (var i = 1; i < group.Count; i++)
                diagnostics.Add(DiagnosticInfo.Create(
                    DuplicateModuleName,
                    (Location?)null,
                    typeIdSelector(group[0]),
                    typeIdSelector(group[i]),
                    name));
        }

        return result;
    }

    /// <param name="Name">The module name from the <c>[AppModule]</c> attribute.</param>
    /// <param name="Namespace">
    /// The module type's containing namespace (empty for the global namespace). For a module part, the assembly's root
    /// namespace, which only places the generated registrations; the part's scope is the whole assembly.
    /// </param>
    /// <param name="TypeName">
    /// The module type's simple name. For a module part, a generated name (<see cref="PartTypeName"/>) whose
    /// <c>ElarionModuleServices</c> sibling the host bootstrapper calls.
    /// </param>
    /// <param name="MetadataName">
    /// The CLR metadata name (namespace-qualified, nested types joined with <c>+</c>, arity suffixes kept), so a
    /// later pipeline stage can re-resolve the module type from the current compilation via
    /// <c>IAssemblySymbol.GetTypeByMetadataName</c> without carrying the symbol through the (value-equatable)
    /// incremental model. Empty for a module part, which has no module type.
    /// </param>
    /// <param name="IsPart">
    /// The assembly is a part of the named module (<c>[assembly: ModulePart]</c>, ADR-0140): every type of the
    /// compilation belongs to it, whatever its namespace.
    /// </param>
    public sealed record Module(string Name, string Namespace, string TypeName, string MetadataName, bool IsPart = false);

    /// <summary>
    /// The generated type name of a module part (<c>[assembly: ModulePart("Name")]</c>): the sanitized module name plus
    /// <c>ModulePart</c>, so its registration sibling is <c>{Root}.{Name}ModulePartElarionModuleServices</c>.
    /// </summary>
    public static string PartTypeName(string moduleName) {
        var sb = new System.Text.StringBuilder(moduleName.Length + 10);
        foreach (var ch in moduleName)
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        if (sb.Length == 0 || char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb + "ModulePart";
    }

    /// <summary>Creates the module a part assembly belongs to, scoped to the whole compilation.</summary>
    public static Module CreatePart(string moduleName, string rootNamespace) {
        return new Module(moduleName, rootNamespace, PartTypeName(moduleName), string.Empty, true);
    }

    /// <summary>
    /// Re-resolves the module type from the current compilation, to read the attributes declared on it. A module part
    /// has no module type, so it resolves to <see langword="null"/>.
    /// </summary>
    public static INamedTypeSymbol? ResolveType(Compilation compilation, Module module) {
        return module.IsPart || module.MetadataName.Length == 0
            ? null
            : compilation.Assembly.GetTypeByMetadataName(module.MetadataName);
    }

    /// <summary>Whether <paramref name="module"/> contains a type of <paramref name="candidateNamespace"/>.</summary>
    public static bool Contains(Module module, string candidateNamespace) {
        return module.IsPart || IsInScope(candidateNamespace, module.Namespace);
    }

    /// <summary>
    /// Builds the <c>GetTypeByMetadataName</c>-compatible name for a source-declared type: namespace-qualified,
    /// nested types joined with <c>+</c>, generic arity suffixes preserved.
    /// </summary>
    public static string BuildMetadataName(INamedTypeSymbol type) {
        var parts = new List<string>();
        for (var current = type; current is not null; current = current.ContainingType)
            parts.Insert(0, current.MetadataName);

        var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString() + "."
            : string.Empty;
        return ns + string.Join("+", parts);
    }

    public static Module? FindBest(string handlerNamespace, IReadOnlyList<Module> modules) {
        Module? best = null;
        foreach (var module in modules) {
            if (!Contains(module, handlerNamespace))
                continue;
            if (best is null || module.Namespace.Length > best.Namespace.Length)
                best = module;
        }

        return best;
    }

    public static bool IsInScope(string candidateNamespace, string moduleNamespace) {
        return moduleNamespace.Length == 0 ||
               candidateNamespace == moduleNamespace ||
               candidateNamespace.StartsWith(moduleNamespace + ".", StringComparison.Ordinal);
    }
}
