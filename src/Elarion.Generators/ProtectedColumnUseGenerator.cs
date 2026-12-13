using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Records that a module protects columns (spec 0056, ADR-0206): every type of a module that injects
/// <c>IColumnProtector</c> through a constructor becomes an <c>ElarionCapabilityUse</c> of
/// <c>ElarionCapability.ProtectedColumns</c> in the module's default registration, so the composition entry registers
/// the protector of a referenced package and refuses a host that has none, naming the type.
/// </summary>
/// <remarks>
/// Only constructor parameters count, as in <see cref="ModuleDependencyDiscovery"/>: they are what the container
/// resolves. A type outside every module records nothing.
/// </remarks>
[Generator]
public sealed class ProtectedColumnUseGenerator : IIncrementalGenerator {
    private const string ProtectorMetadataName = "Elarion.Abstractions.Protection.IColumnProtector";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var uses = context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => IsCandidate(node), static (ctx, ct) => Read(ctx, ct))
            .Where(static use => use is not null)
            .Select(static (use, _) => use!)
            .Collect()
            .Select(static (all, _) => all
                .Distinct()
                .OrderBy(static use => use.Namespace, StringComparer.Ordinal)
                .ThenBy(static use => use.TypeName, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("ProtectedColumnUses");

        var source = uses
            .Combine(ModuleProviders.CollectModules(context))
            .Combine(ModuleProviders.GenerationEnabled(context))
            .WithTrackingName("ProtectedColumnModules");

        context.RegisterSourceOutput(source, static (spc, pair) => {
            var ((found, modules), enabled) = pair;
            if (!enabled || found.IsEmpty || modules.IsEmpty)
                return;

            Emit(spc, found, modules);
        });
    }

    /// <summary>A type that injects the protector: its namespace and its name.</summary>
    internal sealed record Use(string Namespace, string TypeName);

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

    private static Use? Read(GeneratorSyntaxContext ctx, CancellationToken ct) {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol type)
            return null;

        foreach (var constructor in type.InstanceConstructors) {
            if (constructor.IsImplicitlyDeclared)
                continue;

            foreach (var parameter in constructor.Parameters)
                if (parameter.Type is INamedTypeSymbol parameterType &&
                    parameterType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                    == "global::" + ProtectorMetadataName)
                    return new Use(
                        type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
                        type.Name);
        }

        return null;
    }

    private static void Emit(
        SourceProductionContext spc, EquatableArray<Use> uses, EquatableArray<ModuleScanner.Module> modules) {
        var byModule = new SortedDictionary<string, (ModuleScanner.Module Module, SortedSet<string> Types)>(
            StringComparer.Ordinal);
        foreach (var use in uses) {
            if (ModuleScanner.FindBest(use.Namespace, modules) is not { } module)
                continue;

            if (!byModule.TryGetValue(module.Name, out var entry)) {
                entry = (module, new SortedSet<string>(StringComparer.Ordinal));
                byModule[module.Name] = entry;
            }

            entry.Types.Add(use.TypeName);
        }

        foreach (var (module, types) in byModule.Values) {
            var lines = types.Select(type =>
                "global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, "
                + "new global::Elarion.Abstractions.Hosting.ElarionCapabilityUse { "
                + "Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.ProtectedColumns, "
                + $"Module = {SymbolDisplay.FormatLiteral(module.Name, true)}, "
                + $"Handler = {SymbolDisplay.FormatLiteral(type, true)} }});");
            ModuleDefaultsEmitter.EmitFiller(
                spc, module.Namespace, module.TypeName, ModuleDefaultsEmitter.AddProtectedColumnsMethod,
                "ProtectedColumns", string.Join("\n        ", lines));
        }
    }
}
