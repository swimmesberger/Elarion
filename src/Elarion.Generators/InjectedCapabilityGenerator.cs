using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Records the capabilities a module uses by injection: every type of a module that injects an interface with
/// <c>[UsesCapability]</c> through a constructor, such as <c>IColumnProtector</c> (spec 0056) or <c>IMailer</c> (spec 0158),
/// becomes an <c>ElarionCapabilityUse</c> in the module's default registration. The composition entry then registers the provider of
/// a referenced package and refuses a host that has none, naming the type.
/// </summary>
/// <remarks>
/// Only constructor parameters count, as in <see cref="ModuleDependencyDiscovery"/>: they are what the container
/// resolves. A type outside every module records nothing.
/// </remarks>
[Generator]
public sealed class InjectedCapabilityGenerator : IIncrementalGenerator {
    private const string AttributeName = "global::Elarion.Abstractions.Hosting.UsesCapabilityAttribute";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var uses = context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => IsCandidate(node), static (ctx, ct) => Read(ctx, ct))
            .Where(static uses => !uses.IsEmpty)
            .Collect()
            .Select(static (all, _) => all
                .SelectMany(static uses => uses)
                .Distinct()
                .OrderBy(static use => use.Namespace, StringComparer.Ordinal)
                .ThenBy(static use => use.TypeName, StringComparer.Ordinal)
                .ThenBy(static use => use.Capability, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("InjectedCapabilityUses");

        var source = uses
            .Combine(ModuleProviders.CollectModules(context))
            .Combine(ModuleProviders.GenerationEnabled(context))
            .WithTrackingName("InjectedCapabilityModules");

        context.RegisterSourceOutput(source, static (spc, pair) => {
            var ((found, modules), enabled) = pair;
            if (!enabled || found.IsEmpty || modules.IsEmpty)
                return;

            Emit(spc, found, modules);
        });
    }

    /// <summary>A type that uses a capability by injection: its namespace, its name and the member of <c>ElarionCapability</c>.</summary>
    internal sealed record Use(string Namespace, string TypeName, string Capability);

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

    private static EquatableArray<Use> Read(GeneratorSyntaxContext ctx, CancellationToken ct) {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol type)
            return EquatableArray<Use>.Empty;

        List<Use>? uses = null;
        foreach (var constructor in type.InstanceConstructors) {
            if (constructor.IsImplicitlyDeclared)
                continue;

            foreach (var parameter in constructor.Parameters)
                if (CapabilityOf(parameter.Type) is { } capability)
                    (uses ??= []).Add(new Use(
                        type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
                        type.Name, capability));
        }

        return uses is null ? EquatableArray<Use>.Empty : uses.ToEquatableArray();
    }

    // The member's name rather than its number, so the generated code says what it registers.
    private static string? CapabilityOf(ITypeSymbol type) {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Interface }) return null;

        foreach (var attribute in type.OriginalDefinition.GetAttributes())
            if (attribute is { AttributeClass: { } name, ConstructorArguments.Length: 1 }
                && name.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == AttributeName
                && attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Enum, Type: { } members } argument)
                return members.GetMembers().OfType<IFieldSymbol>()
                    .FirstOrDefault(member => member.HasConstantValue && Equals(member.ConstantValue, argument.Value))?.Name;

        return null;
    }

    private static readonly IComparer<(string Capability, string Type)> ByCapability =
        Comparer<(string Capability, string Type)>.Create(static (left, right) =>
            string.CompareOrdinal(left.Capability, right.Capability) is var order && order != 0
                ? order
                : string.CompareOrdinal(left.Type, right.Type));

    private static void Emit(
        SourceProductionContext spc, EquatableArray<Use> uses, EquatableArray<ModuleScanner.Module> modules) {
        var byModule = new SortedDictionary<string, (ModuleScanner.Module Module, SortedSet<(string Capability, string Type)> Uses)>(
            StringComparer.Ordinal);
        foreach (var use in uses) {
            if (ModuleScanner.FindBest(use.Namespace, modules) is not { } module)
                continue;

            if (!byModule.TryGetValue(module.Name, out var entry)) {
                entry = (module, new SortedSet<(string Capability, string Type)>(ByCapability));
                byModule[module.Name] = entry;
            }

            entry.Uses.Add((use.Capability, use.TypeName));
        }

        foreach (var (module, injected) in byModule.Values) {
            var lines = injected.Select(use =>
                "global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, "
                + "new global::Elarion.Abstractions.Hosting.ElarionCapabilityUse { "
                + $"Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.{use.Capability}, "
                + $"Module = {SymbolDisplay.FormatLiteral(module.Name, true)}, "
                + $"Handler = {SymbolDisplay.FormatLiteral(use.Type, true)} }});");
            ModuleDefaultsEmitter.EmitFiller(
                spc, module.Namespace, module.TypeName, ModuleDefaultsEmitter.AddInjectedCapabilitiesMethod,
                "InjectedCapabilities", string.Join("\n        ", lines));
        }
    }
}
