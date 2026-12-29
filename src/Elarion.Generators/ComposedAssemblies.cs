using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// The assemblies of a composition as the host's build sees them (ADR-0163): the host's own assembly, and every
/// referenced assembly that has a module role (it declares modules, is a part, or is a contract assembly), each with
/// its name and version. The bootstrapper describes the composition with them, so the composition document names the
/// assembly and the version of every composed module without reflection at run time.
/// </summary>
internal sealed record ComposedAssemblies(ComposedAssemblies.Assembly Application, EquatableArray<ComposedAssemblies.ModuleAssembly> References) {
    public static readonly ComposedAssemblies Empty = new(new Assembly(string.Empty, string.Empty), EquatableArray<ModuleAssembly>.Empty);

    /// <summary>An assembly's simple name and version.</summary>
    internal sealed record Assembly(string Name, string Version);

    /// <summary>The role an assembly has for a module (ADR-0140).</summary>
    internal enum Role {
        Declares,
        Part,
        Contracts
    }

    /// <summary>
    /// An assembly in one role for one module; an assembly that declares two modules is listed twice.
    /// <paramref name="IsOptIn"/>: it declares the module as opt-in (ADR-0317).
    /// </summary>
    internal sealed record ModuleAssembly(Assembly Assembly, string Module, Role Role, bool IsOptIn = false);

    private const string InformationalVersionAttribute = "System.Reflection.AssemblyInformationalVersionAttribute";

    /// <summary>The composition's assemblies; empty unless the compilation gets the bootstrapper.</summary>
    public static IncrementalValueProvider<ComposedAssemblies> Collect(IncrementalGeneratorInitializationContext context) {
        return context.CompilationProvider
            .Combine(ModuleProviders.IsHost(context))
            .Select(static (source, ct) => source.Right ? Read(source.Left, ct) : Empty)
            .WithTrackingName("BootstrapperComposedAssemblies");
    }

    /// <summary>The assembly of <paramref name="module"/> in <paramref name="role"/>, if a reference has one.</summary>
    public IEnumerable<Assembly> Of(string module, Role role) {
        foreach (var entry in References)
            if (entry.Role == role && string.Equals(entry.Module, module, StringComparison.Ordinal))
                yield return entry.Assembly;
    }

    /// <summary>These assemblies without the declarations of the opt-in modules the host does not name.</summary>
    public ComposedAssemblies Compose(HostOptIns optIns) {
        return this with {
            References = References.Where(entry => optIns.Composes(entry.Module, entry.IsOptIn)).ToEquatableArray()
        };
    }

    /// <summary>The opt-in modules the host references and does not name, with the assembly that declares each, by name.</summary>
    public IReadOnlyList<ModuleAssembly> Available(HostOptIns optIns) {
        return References.Where(entry => !optIns.Composes(entry.Module, entry.IsOptIn))
            .OrderBy(static entry => entry.Module, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Assembly.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static ComposedAssemblies Read(Compilation compilation, CancellationToken ct) {
        var references = new List<ModuleAssembly>();
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols) {
            ct.ThrowIfCancellationRequested();
            var named = ModuleMembership.ReadAssemblyModule(assembly);
            if (named is { IsContracts: true }) {
                references.Add(new ModuleAssembly(Describe(assembly), named.Name, Role.Contracts));
                continue;
            }

            var role = named is null ? Role.Declares : Role.Part;
            foreach (var module in ModuleMembership.ImplementationModulesOf(assembly))
                references.Add(new ModuleAssembly(
                    Describe(assembly), module, role, ModuleMembership.IsOptIn(assembly, module)));
        }

        references.Sort(static (a, b) => {
            var byName = string.Compare(a.Assembly.Name, b.Assembly.Name, StringComparison.Ordinal);
            return byName != 0 ? byName : string.Compare(a.Module, b.Module, StringComparison.Ordinal);
        });
        return new ComposedAssemblies(Describe(compilation.Assembly), references.ToEquatableArray());
    }

    // The informational version the SDK writes (the package version, with the commit when SourceLink adds it), or the
    // assembly version.
    private static Assembly Describe(IAssemblySymbol assembly) {
        foreach (var attribute in assembly.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == InformationalVersionAttribute &&
                attribute.ConstructorArguments.Length == 1 &&
                attribute.ConstructorArguments[0].Value is string { Length: > 0 } version)
                return new Assembly(assembly.Identity.Name, version);

        return new Assembly(assembly.Identity.Name, assembly.Identity.Version.ToString());
    }
}
