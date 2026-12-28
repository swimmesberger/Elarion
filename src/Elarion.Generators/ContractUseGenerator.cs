using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Records what the types of an application use by injecting it (ADR-0306): a constructor parameter whose type names its
/// capability (<c>[UsesCapability]</c>) becomes an <c>ElarionCapabilityUse</c>, so the composition entry registers the
/// default of the package that provides the capability and refuses a host without one, naming the type.
/// </summary>
/// <remarks>
/// <para>
/// Three kinds of type count: a type of a module, whose uses go into the module's <c>RecordUses</c>; a kernel service
/// (<c>[Service]</c> outside every module) of any assembly; and every other class of the host's own assembly. The uses
/// of the last two go into the assembly's services. A class of a library without a module counts only when it is a
/// kernel service, because nothing says which host registers it.
/// </para>
/// <para>
/// Only constructor parameters count, as in <see cref="ModuleDependencyDiscovery"/>: they are what the container
/// resolves. The attribute is read from the definition of a generic contract, and through <c>IEnumerable&lt;T&gt;</c>, which
/// the container would resolve to nothing without a word. Each contract is a use of its own, and an optional one
/// when every parameter of its type may be missing. A SQL resource filter with shares uses the table of grants, although it injects nothing.
/// </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class ContractUseGenerator : IIncrementalGenerator {
    private const string AttributeName = "Elarion.Abstractions.Hosting.UsesCapabilityAttribute";
    private const string ServiceAttributeName = "Elarion.Abstractions.ServiceAttribute";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var injected = context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => IsCandidate(node), static (ctx, ct) => Read(ctx, ct))
            .Where(static uses => !uses.IsEmpty)
            .SelectMany(static (uses, _) => uses.AsImmutableArray);

        var shares = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ElarionGeneratorConventions.ResourceFilterAttribute,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => ReadShares(ctx))
            .Where(static use => use is not null)
            .Select(static (use, _) => use!);

        var uses = injected.Collect()
            .Combine(shares.Collect())
            .Select(static (all, _) => all.Left.Concat(all.Right)
                .Distinct()
                .OrderBy(static use => use.Namespace, StringComparer.Ordinal)
                .ThenBy(static use => use.TypeName, StringComparer.Ordinal)
                .ThenBy(static use => use.Capability, StringComparer.Ordinal)
                .ThenBy(static use => use.Contract, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("ContractUses");

        var source = uses
            .Combine(ModuleProviders.CollectModules(context))
            .Combine(ModuleProviders.GenerationEnabled(context))
            .Combine(ModuleProviders.IsHost(context))
            .Combine(ModuleProviders.RootNamespace(context))
            .WithTrackingName("ContractUseModules");

        context.RegisterSourceOutput(source, static (spc, input) => {
            var ((((found, modules), enabled), isHost), rootNamespace) = input;
            if (!enabled || found.IsEmpty)
                return;

            Emit(spc, found, modules, isHost, rootNamespace);
        });
    }

    /// <summary>One type's use of one capability.</summary>
    /// <param name="Namespace">The type's namespace, which places it in a module.</param>
    /// <param name="TypeName">The type's simple name.</param>
    /// <param name="Capability">The member's name in <c>ElarionCapability</c>.</param>
    /// <param name="Contract">The contract injected, as <c>typeof</c> takes it; null for a filter with shares.</param>
    /// <param name="IsOptional">Every parameter of the contract may be missing.</param>
    /// <param name="IsRegistered">The host registers the type from any assembly: a kernel service or a resource filter.</param>
    internal sealed record Use(string Namespace, string TypeName, string Capability, string? Contract, bool IsOptional, bool IsRegistered);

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

        // By contract: a host that implements one of them itself still needs the others.
        SortedDictionary<string, (string Capability, bool IsOptional)>? contracts = null;
        foreach (var constructor in type.InstanceConstructors) {
            if (constructor.IsImplicitlyDeclared)
                continue;

            foreach (var parameter in constructor.Parameters) {
                if (CapabilityOf(parameter.Type) is not { } injected)
                    continue;

                var isOptional = parameter.HasExplicitDefaultValue
                                 || parameter.Type.NullableAnnotation == NullableAnnotation.Annotated;
                contracts ??= new SortedDictionary<string, (string, bool)>(StringComparer.Ordinal);
                if (!contracts.TryGetValue(injected.Contract, out var known) || (known.IsOptional && !isOptional))
                    contracts[injected.Contract] = (injected.Capability, isOptional);
            }
        }

        if (contracts is null)
            return EquatableArray<Use>.Empty;

        var isService = type.GetAttributes()
            .Any(static attribute => attribute.AttributeClass?.ToDisplayString() == ServiceAttributeName);
        return contracts
            .Select(pair => new Use(NamespaceOf(type), type.Name, pair.Value.Capability, pair.Key, pair.Value.IsOptional, isService))
            .ToEquatableArray();
    }

    // The capability the parameter's type names, as the member of the enum the attribute holds, and the type as typeof takes it.
    private static (string Capability, string Contract)? CapabilityOf(ITypeSymbol type) {
        if (type is not INamedTypeSymbol named)
            return null;

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            return CapabilityOf(named.TypeArguments[0]);

        foreach (var attribute in named.OriginalDefinition.GetAttributes()) {
            if (attribute.ConstructorArguments.Length != 1
                || attribute.AttributeClass?.ToDisplayString() != AttributeName
                || attribute.ConstructorArguments[0] is not { Type: INamedTypeSymbol capabilities, Value: { } value })
                continue;

            foreach (var member in capabilities.GetMembers())
                if (member is IFieldSymbol { HasConstantValue: true } field && Equals(field.ConstantValue, value))
                    return (field.Name, (named.IsGenericType ? named.ConstructUnboundGenericType() : named)
                        .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }

        return null;
    }

    // A filter whose rule reads shares, also a building block the application composes itself: the statement that applies it
    // reads the table of grants. On EF Core the shares are in the application's own context.
    private static Use? ReadShares(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
            return null;

        foreach (var attribute in ctx.Attributes)
            if (attribute.AttributeClass is { TypeArguments.Length: 1 } generic
                && generic.TypeArguments[0] is INamedTypeSymbol entity
                && ElarionGeneratorConventions.IsSqlRecord(entity)
                && attribute.NamedArguments.Any(static named => named is { Key: "Shared", Value.Value: true }))
                return new Use(NamespaceOf(type), type.Name, "ResourceGrants", null, false, true);

        return null;
    }

    private static string NamespaceOf(INamedTypeSymbol type) {
        return type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;
    }

    private static void Emit(SourceProductionContext spc, EquatableArray<Use> uses,
        EquatableArray<ModuleScanner.Module> modules, bool isHost, string rootNamespace) {
        var byModule = new SortedDictionary<string, (ModuleScanner.Module Module, List<string> Lines)>(StringComparer.Ordinal);
        var outside = new List<string>();
        foreach (var use in uses) {
            if (ModuleScanner.FindBest(use.Namespace, modules) is not { } module) {
                if (isHost || use.IsRegistered)
                    outside.Add(CapabilityUseEmission.OfHost(use.Capability, use.TypeName, use.IsOptional, use.Contract));
                continue;
            }

            if (!byModule.TryGetValue(module.Name, out var entry)) {
                entry = (module, []);
                byModule[module.Name] = entry;
            }

            entry.Lines.Add(CapabilityUseEmission.OfModule(
                use.Capability, module.Name, use.TypeName, use.IsOptional, contract: use.Contract));
        }

        foreach (var (module, lines) in byModule.Values)
            ModuleDefaultsEmitter.EmitUses(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.RecordContractUsesMethod, "ContractUses", lines.Distinct());

        if (outside.Count > 0)
            spc.AddSource($"{AssemblyServices.TypeName}.Uses.g.cs",
                SourceText.From(AssemblyServices.BuildUses(rootNamespace, outside.Distinct()), Encoding.UTF8));
    }
}
