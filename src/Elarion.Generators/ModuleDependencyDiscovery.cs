using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Derives the dependencies between modules (ADR-0140): a module depends on every other module a type of it injects a
/// type of, through a constructor parameter, generic arguments included. The manifest generator publishes the result
/// per module and per module part; the host bootstrapper orders the modules by it and refuses to start a composition
/// in which an enabled module depends on a disabled or missing one.
/// </summary>
/// <remarks>
/// Only constructor parameters count: they are what the container resolves, so they are what fails when the owning
/// module is switched off. Membership follows <see cref="ModuleMembership"/>: a type of this assembly belongs to the
/// module whose namespace contains it (or to the part this assembly is); a type of another assembly to the module its
/// assembly names, or to the module of that assembly's manifest whose namespace contains it.
/// </remarks>
internal static class ModuleDependencyDiscovery {
    /// <summary>What one type declaration injects: the namespaces of this assembly's types, and the modules of other
    /// assemblies' types, and the shared ports among those, each sorted and distinct.</summary>
    internal sealed record Injection(
        string ConsumerNamespace,
        EquatableArray<string> LocalNamespaces,
        EquatableArray<string> ForeignModules,
        EquatableArray<string> SharedPorts);

    /// <summary>A module and the modules it depends on, sorted by name.</summary>
    internal sealed record ModuleDependencies(string Module, EquatableArray<string> DependsOn);

    /// <summary>
    /// The derived dependencies of every module of this compilation (the attributed modules, or the one module a part
    /// belongs to), sorted by module name. A module that depends on nothing is absent.
    /// </summary>
    public static IncrementalValueProvider<EquatableArray<ModuleDependencies>> Collect(
        IncrementalGeneratorInitializationContext context,
        IncrementalValueProvider<EquatableArray<ModuleScanner.Module>> modules) {
        return Injections(context)
            .Collect()
            .Combine(modules)
            .Select(static (source, _) => Resolve(source.Left, source.Right))
            .WithTrackingName("ModuleDependencies");
    }

    /// <summary>
    /// The shared ports the modules of this compilation inject (ADR-0204): interfaces marked <c>[RequiredPort]</c> in
    /// a referenced assembly that belongs to no module, such as <c>IPeopleDirectory</c>. Each is a required port of
    /// every module that injects it, sorted by module and type.
    /// </summary>
    public static IncrementalValueProvider<EquatableArray<PortDiscovery.Port>> CollectSharedPorts(
        IncrementalGeneratorInitializationContext context,
        IncrementalValueProvider<EquatableArray<ModuleScanner.Module>> modules) {
        return Injections(context)
            .Where(static injection => !injection.SharedPorts.IsEmpty)
            .Collect()
            .Combine(modules)
            .Select(static (source, _) => ResolveSharedPorts(source.Left, source.Right))
            .WithTrackingName("ModuleSharedPorts");
    }

    private static IncrementalValuesProvider<Injection> Injections(IncrementalGeneratorInitializationContext context) {
        return context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => IsCandidate(node), static (ctx, ct) => Read(ctx, ct))
            .Where(static injection => injection is not null)
            .Select(static (injection, _) => injection!);
    }

    /// <summary>The dependencies of <paramref name="module"/> in <paramref name="all"/>, or none.</summary>
    public static EquatableArray<string> Of(EquatableArray<ModuleDependencies> all, string module) {
        foreach (var entry in all)
            if (entry.Module == module)
                return entry.DependsOn;

        return EquatableArray<string>.Empty;
    }

    private static bool IsCandidate(SyntaxNode node) {
        if (node is not TypeDeclarationSyntax type || node is InterfaceDeclarationSyntax)
            return false;

        if (type.ParameterList is { Parameters.Count: > 0 })
            return true;

        foreach (var member in type.Members)
            if (member is ConstructorDeclarationSyntax { ParameterList.Parameters.Count: > 0 } constructor &&
                !constructor.Modifiers.Any(static modifier => modifier.ValueText == "static"))
                return true;

        return false;
    }

    private static Injection? Read(GeneratorSyntaxContext ctx, CancellationToken ct) {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol type)
            return null;

        var assembly = ctx.SemanticModel.Compilation.Assembly;
        var injected = new Injected();
        foreach (var constructor in type.InstanceConstructors) {
            if (constructor.IsImplicitlyDeclared)
                continue;

            foreach (var parameter in constructor.Parameters)
                Add(parameter.Type, assembly, injected);
        }

        if (injected.Local.Count == 0 && injected.Foreign.Count == 0 && injected.SharedPorts.Count == 0)
            return null;

        return new Injection(
            NamespaceOf(type),
            injected.Local.ToEquatableArray(),
            injected.Foreign.ToEquatableArray(),
            injected.SharedPorts.ToEquatableArray());
    }

    private sealed class Injected {
        public SortedSet<string> Local { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Foreign { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> SharedPorts { get; } = new(StringComparer.Ordinal);
    }

    private static void Add(ITypeSymbol type, IAssemblySymbol assembly, Injected injected) {
        switch (type) {
            case IArrayTypeSymbol array:
                Add(array.ElementType, assembly, injected);
                return;
            case INamedTypeSymbol named:
                foreach (var argument in named.TypeArguments)
                    Add(argument, assembly, injected);

                if (named.SpecialType != SpecialType.None || named.ContainingAssembly is null)
                    return;

                if (SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, assembly))
                    injected.Local.Add(NamespaceOf(named));
                else if (ModuleMembership.OwnerOfReferencedType(named) is { } owner)
                    injected.Foreign.Add(owner);
                else if (IsRequiredPort(named))
                    injected.SharedPorts.Add(named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

                return;
        }
    }

    // A [RequiredPort] interface of a referenced assembly no module owns: a shared port (ADR-0204).
    private static bool IsRequiredPort(INamedTypeSymbol type) {
        if (type.TypeKind != TypeKind.Interface || type.IsGenericType)
            return false;

        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == PortDiscovery.RequiredPortAttribute)
                return true;

        return false;
    }

    private static EquatableArray<PortDiscovery.Port> ResolveSharedPorts(
        System.Collections.Immutable.ImmutableArray<Injection> injections,
        EquatableArray<ModuleScanner.Module> modules) {
        if (modules.IsEmpty)
            return EquatableArray<PortDiscovery.Port>.Empty;

        var ports = new HashSet<PortDiscovery.Port>();
        foreach (var injection in injections) {
            if (ModuleScanner.FindBest(injection.ConsumerNamespace, modules) is not { } consumer)
                continue;

            foreach (var port in injection.SharedPorts)
                ports.Add(new PortDiscovery.Port(consumer.Name, true, port));
        }

        return ports
            .OrderBy(static port => port.Module, StringComparer.Ordinal)
            .ThenBy(static port => port.TypeFqn, StringComparer.Ordinal)
            .ToEquatableArray();
    }

    private static EquatableArray<ModuleDependencies> Resolve(
        System.Collections.Immutable.ImmutableArray<Injection> injections,
        EquatableArray<ModuleScanner.Module> modules) {
        if (modules.IsEmpty)
            return EquatableArray<ModuleDependencies>.Empty;

        var byModule = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var injection in injections) {
            if (ModuleScanner.FindBest(injection.ConsumerNamespace, modules) is not { } consumer)
                continue;

            var dependencies = new List<string>(injection.ForeignModules);
            foreach (var ns in injection.LocalNamespaces)
                if (ModuleScanner.FindBest(ns, modules) is { } owner)
                    dependencies.Add(owner.Name);

            foreach (var dependency in dependencies) {
                if (dependency == consumer.Name)
                    continue;

                if (!byModule.TryGetValue(consumer.Name, out var set)) {
                    set = new SortedSet<string>(StringComparer.Ordinal);
                    byModule[consumer.Name] = set;
                }

                set.Add(dependency);
            }
        }

        return byModule
            .Select(static pair => new ModuleDependencies(pair.Key, pair.Value.ToEquatableArray()))
            .ToEquatableArray();
    }

    private static string NamespaceOf(INamedTypeSymbol type) {
        return type.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : string.Empty;
    }
}
