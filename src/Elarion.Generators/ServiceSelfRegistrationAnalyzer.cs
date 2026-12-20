using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// Reports a constructor parameter of a DI-created class (a <c>[Service]</c>, <c>[Operation]</c> or handler class) whose
/// type is a <c>[Service]</c> class that is registered only under its interfaces (<c>ELSG020</c>).
/// </summary>
/// <remarks>
/// <c>[Service]</c> registers a class under its directly implemented interfaces and falls back to the class itself
/// only when it has none. A class that gains an interface therefore stops being resolvable as itself, and every
/// constructor that injects the class fails at resolution time, not at build time. The check reads the injected
/// type's own <c>[Service]</c> attribute, so it covers a service from a referenced assembly as well; a class that is
/// registered by hand as itself is the false positive, suppressed where it is injected.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ServiceSelfRegistrationAnalyzer : DiagnosticAnalyzer {
    private const string OperationAttributeMetadataName = "Elarion.Abstractions.OperationAttribute";
    private const string HandlerInterfaceMetadataName = "Elarion.Abstractions.IHandler`2";

    private static readonly DiagnosticDescriptor InjectedServiceNotRegisteredAsSelf = new(
        "ELSG020",
        "Injected [Service] class is not registered as itself",
        "'{0}' injects '{1}', which [Service] registers only as {2}; inject that instead, or set " +
        "[Service(AsSelf = true)] on '{1}'",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true,
        "[Service] registers a class under its directly implemented interfaces, and as itself only when it has none. " +
        "A class that gains an interface is then no longer resolvable as itself, and a constructor that injects the " +
        "class fails when the container resolves it. AsSelf registers the class too, with the interfaces forwarding " +
        "to the same instance.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(InjectedServiceNotRegisteredAsSelf);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            var serviceAttribute = start.Compilation.GetTypeByMetadataName(ServiceContractResolver.ServiceAttributeMetadataName);
            if (serviceAttribute is null) return;

            var handlerAttribute = start.Compilation.GetTypeByMetadataName(OperationAttributeMetadataName);
            var handlerInterface = start.Compilation.GetTypeByMetadataName(HandlerInterfaceMetadataName);
            start.RegisterSymbolAction(
                symbolContext => Analyze(symbolContext, serviceAttribute, handlerAttribute, handlerInterface),
                SymbolKind.NamedType);
        });
    }

    private static void Analyze(
        SymbolAnalysisContext context,
        INamedTypeSymbol serviceAttribute,
        INamedTypeSymbol? handlerAttribute,
        INamedTypeSymbol? handlerInterface) {
        if (context.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } type) return;
        if (!IsCreatedByTheContainer(type, serviceAttribute, handlerAttribute, handlerInterface)) return;

        foreach (var constructor in type.InstanceConstructors) {
            if (constructor.DeclaredAccessibility != Accessibility.Public) continue;

            foreach (var parameter in constructor.Parameters) {
                if (parameter.Type is not INamedTypeSymbol { TypeKind: TypeKind.Class } injected) continue;
                if (FindAttribute(injected, serviceAttribute) is not { } injectedService) continue;
                if (ServiceContractResolver.RegistersSelf(injected, injectedService)) continue;

                var contracts = ServiceContractResolver.ResolveContractFqns(
                    injected, injectedService, SymbolDisplayFormat.MinimallyQualifiedFormat);
                var location = parameter.Locations.FirstOrDefault(l => l.IsInSource) ?? type.Locations.FirstOrDefault();
                context.ReportDiagnostic(Diagnostic.Create(
                    InjectedServiceNotRegisteredAsSelf,
                    location,
                    type.Name,
                    injected.Name,
                    string.Join(", ", contracts.Select(c => $"'{c}'"))));
            }
        }
    }

    private static bool IsCreatedByTheContainer(
        INamedTypeSymbol type,
        INamedTypeSymbol serviceAttribute,
        INamedTypeSymbol? handlerAttribute,
        INamedTypeSymbol? handlerInterface) {
        if (FindAttribute(type, serviceAttribute) is not null) return true;
        if (handlerAttribute is not null && FindAttribute(type, handlerAttribute) is not null) return true;

        return handlerInterface is not null && type.AllInterfaces.Any(i =>
            SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, handlerInterface));
    }

    private static AttributeData? FindAttribute(INamedTypeSymbol type, INamedTypeSymbol attribute) {
        return type.GetAttributes().FirstOrDefault(a =>
            SymbolEqualityComparer.Default.Equals(a.AttributeClass, attribute));
    }
}
