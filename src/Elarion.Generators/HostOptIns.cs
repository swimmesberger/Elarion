using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// The opt-in modules a host names in <c>[assembly: OptInModules]</c> (ADR-0317), and the one rule by which a generator
/// that reads the references' manifests leaves the others out. An opt-in module that is not named is not composed, so no
/// generator may see an entry of it: every generator that aggregates manifests in the host passes them through
/// <see cref="Compose"/> first.
/// </summary>
/// <param name="IsHost">Whether the compilation is a host; any other assembly composes nothing and sees every module.</param>
/// <param name="Named">The names, sorted.</param>
internal sealed record HostOptIns(bool IsHost, EquatableArray<string> Named) {
    /// <summary>The names of the current compilation, projected to an equatable value.</summary>
    public static IncrementalValueProvider<HostOptIns> Collect(IncrementalGeneratorInitializationContext context) {
        return context.CompilationProvider
            .Select(static (compilation, _) =>
                ReadNames(compilation, ElarionGeneratorConventions.OptInModulesAttribute))
            .Combine(ModuleProviders.IsHost(context))
            .Select(static (source, _) => new HostOptIns(source.Right, source.Left))
            .WithTrackingName("HostOptIns");
    }

    /// <summary>The module names an assembly attribute with a <c>params string[]</c> constructor lists, sorted and distinct.</summary>
    public static EquatableArray<string> ReadNames(Compilation compilation, string attributeName) {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var attribute in compilation.Assembly.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != attributeName)
                continue;

            foreach (var argument in attribute.ConstructorArguments) {
                if (argument.Kind == TypedConstantKind.Array) {
                    if (argument.Values.IsDefault)
                        continue;
                    foreach (var value in argument.Values)
                        if (value.Value is string { Length: > 0 } name)
                            names.Add(name);
                }
                else if (argument.Value is string { Length: > 0 } single) {
                    names.Add(single);
                }
            }
        }

        return names.ToEquatableArray();
    }

    /// <summary>Whether the host composes a module, given whether its author declared it opt-in.</summary>
    public bool Composes(string module, bool optIn) {
        return !IsHost || !optIn || Named.AsImmutableArray.Contains(module, StringComparer.Ordinal);
    }

    /// <summary>The opt-in modules of the references the host does not name, by name.</summary>
    public IReadOnlyList<string> Available(ImmutableArray<ManifestReadResult> manifests) {
        return manifests.SelectMany(static result => result.Data.Modules)
            .Where(module => !Composes(module.ModuleName, module.OptIn))
            .Select(static module => module.ModuleName)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The references' manifests without the modules the host does not compose: neither their entries nor those of their
    /// parts and endpoint contributors. The settings an assembly defines stay, since the package reads them with or
    /// without its module.
    /// </summary>
    /// <param name="manifests">One result per reference, each with the entries of one assembly.</param>
    /// <param name="ownModules">
    /// The modules the host declares itself. An application's own module may have the name of an opt-in module it does not
    /// name, and keeps its parts.
    /// </param>
    public ImmutableArray<ManifestReadResult> Compose(
        ImmutableArray<ManifestReadResult> manifests, IEnumerable<string> ownModules) {
        var available = Available(manifests);
        if (available.Count == 0)
            return manifests;

        var composed = new HashSet<string>(ownModules, StringComparer.Ordinal);
        composed.UnionWith(manifests.SelectMany(static result => result.Data.Modules)
            .Where(module => Composes(module.ModuleName, module.OptIn))
            .Select(static module => module.ModuleName));
        // A part names its module across assemblies, so it is left out by name, unless another module has the name.
        var absent = new HashSet<string>(available.Where(name => !composed.Contains(name)), StringComparer.Ordinal);

        return manifests.Select(result => {
            var data = result.Data;
            var left = new HashSet<string>(absent, StringComparer.Ordinal);
            left.UnionWith(data.Modules
                .Where(module => !Composes(module.ModuleName, module.OptIn))
                .Select(static module => module.ModuleName));
            return result with { Data = data.Without(left) };
        }).ToImmutableArray();
    }
}
