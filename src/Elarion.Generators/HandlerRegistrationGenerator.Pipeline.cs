using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

public sealed partial class HandlerRegistrationGenerator {
    /// <summary>
    /// Builds the module [ElarionAuditDefaults] and [HandlerTelemetry] maps once per resolution pass, by re-resolving
    /// each discovered [AppModule] type from the CURRENT compilation (a symbol-table lookup per module — never a tree
    /// scan) and reading its attributes fresh.
    /// </summary>
    internal static (List<(string Namespace, bool Reads)> AuditDefaults,
        List<(string Namespace, int TelemetryMode)> TelemetryDefaults) BuildModuleMaps(
            Compilation compilation,
            EquatableArray<ModuleScanner.Module> modules,
            CancellationToken ct) {
        var auditDefaults = new List<(string, bool)>();
        var telemetryDefaults = new List<(string, int)>();
        var auditDefaultsAttr = compilation.GetTypeByMetadataName(AuditDefaultsAttributeMetadataName);
        var telemetryAttr = compilation.GetTypeByMetadataName(HandlerTelemetryAttributeMetadataName);
        if (auditDefaultsAttr is null && telemetryAttr is null)
            return (auditDefaults, telemetryDefaults);

        // Deterministic order: modules sorted by namespace then name, matching ELMOD001's documented
        // "alphabetically first" ownership tie-break for modules sharing a namespace.
        foreach (var module in modules.OrderBy(static m => m.Namespace, StringComparer.Ordinal)
                     .ThenBy(static m => m.Name, StringComparer.Ordinal)) {
            ct.ThrowIfCancellationRequested();
            if (ModuleScanner.ResolveType(compilation, module) is not { } moduleSymbol)
                continue;

            var attributes = moduleSymbol.GetAttributes();
            if (auditDefaultsAttr is not null && ReadAuditDefault(attributes, auditDefaultsAttr) is { } reads)
                auditDefaults.Add((module.Namespace, reads));

            if (telemetryAttr is not null &&
                ReadTelemetryMode(attributes, telemetryAttr) is { } moduleMode)
                telemetryDefaults.Add((module.Namespace, moduleMode));
        }

        return (auditDefaults, telemetryDefaults);
    }

    /// <summary>
    /// Reads [ElarionAuditDefaults] from an attribute list: null when undeclared, otherwise whether the defaults also
    /// cover read access (<c>Reads = true</c>, ADR-0228).
    /// </summary>
    private static bool? ReadAuditDefault(ImmutableArray<AttributeData> attributes, INamedTypeSymbol auditDefaultsAttr) {
        foreach (var attribute in attributes) {
            if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, auditDefaultsAttr))
                continue;

            foreach (var named in attribute.NamedArguments)
                if (named.Key == "Reads" && named.Value.Value is true)
                    return true;

            return false;
        }

        return null;
    }

    /// <summary>Reads the [HandlerTelemetry] mode from an attribute list; null when undeclared.</summary>
    private static int? ReadTelemetryMode(ImmutableArray<AttributeData> attributes, INamedTypeSymbol telemetryAttr) {
        foreach (var attribute in attributes) {
            if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, telemetryAttr))
                continue;

            if (attribute.ConstructorArguments.Length == 1 &&
                attribute.ConstructorArguments[0].Value is int mode)
                return mode;
        }

        return null;
    }

    /// <summary>
    /// Resolves the effective [HandlerTelemetry] mode for one handler: the handler's own declaration wins,
    /// else the owning module's (longest namespace in scope), else the assembly's, else Full (0).
    /// </summary>
    private static int ResolveTelemetryMode(
        INamedTypeSymbol classSymbol,
        Compilation compilation,
        IReadOnlyList<(string Namespace, int TelemetryMode)> moduleTelemetryDefaults) {
        var telemetryAttr = compilation.GetTypeByMetadataName(HandlerTelemetryAttributeMetadataName);
        if (telemetryAttr is null)
            return 0;

        if (ReadTelemetryMode(classSymbol.GetAttributes(), telemetryAttr) is { } handlerMode)
            return handlerMode;

        var handlerNamespace = classSymbol.ContainingNamespace?.ToDisplayString() ?? "";
        int? bestMode = null;
        var bestNamespaceLength = -1;
        foreach (var (moduleNamespace, mode) in moduleTelemetryDefaults) {
            if (!IsNamespaceInScope(handlerNamespace, moduleNamespace) ||
                moduleNamespace.Length <= bestNamespaceLength)
                continue;

            bestMode = mode;
            bestNamespaceLength = moduleNamespace.Length;
        }

        if (bestMode is { } moduleScoped)
            return moduleScoped;

        return ReadTelemetryMode(compilation.Assembly.GetAttributes(), telemetryAttr) ?? 0;
    }

    internal static readonly DiagnosticDescriptor NonPublicAppliesToPredicate = new(
        "ELPIPE001",
        "Decorator AppliesTo predicate must be public",
        "Decorator '{0}' declares an 'AppliesTo' predicate that is not public; make it a "
        + "'public static bool AppliesTo({1} handler)' so the generated registration can call it",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor UnsupportedAppliesToSignature = new(
        "ELPIPE002",
        "Decorator AppliesTo predicate has an unsupported signature",
        "Decorator '{0}' declares an 'AppliesTo' method with an unsupported signature; the only attachment "
        + "predicate is 'public static bool AppliesTo({1} handler)' "
        + "(use handler.RequestType for request-based checks)",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// The application decorators that wrap one handler (ADR-0146), outermost first within each slot: every
    /// <c>[HandlerDecorator]</c> in the handler's scope whose generic constraints its request and response satisfy. A
    /// decorator with an <c>AppliesTo</c> predicate attaches through the cached predicate; one whose predicate is
    /// malformed is left out here and reported once, on the decorator (ELPIPE001/ELPIPE002).
    /// </summary>
    private static ImmutableArray<DecoratorInfo> ResolveDecorators(
        EquatableArray<HandlerDecoratorDiscovery.Declaration> declarations,
        string handlerNamespace,
        EquatableArray<ModuleScanner.Module> modules,
        bool isHost,
        ITypeSymbol requestType,
        ITypeSymbol responseType,
        Compilation compilation,
        SymbolDisplayFormat fmt) {
        var builder = ImmutableArray.CreateBuilder<DecoratorInfo>();
        if (declarations.IsEmpty)
            return builder.ToImmutable();

        foreach (var declaration in HandlerDecoratorDiscovery.Candidates(
                     declarations, HandlerDecoratorDiscovery.DecoratorKind.Handler, handlerNamespace,
                     modules.AsImmutableArray, isHost)) {
            if (HandlerDecoratorDiscovery.Resolve(compilation, declaration) is not { } definition)
                continue;

            // Compile-time narrowing: a decorator whose constraints the handler's request and response do not satisfy
            // (e.g. `where TRequest : ICommand` on a query handler) is not part of its pipeline at all.
            if (!SatisfiesConstraints(definition, requestType, responseType))
                continue;

            var predicate = DecoratorPredicate.Detect(definition, compilation, out _);
            if (predicate is DecoratorPredicate.Result.NotPublic or DecoratorPredicate.Result.UnsupportedSignature)
                continue;

            var closedType = definition.Construct(requestType, responseType);
            var decoratorFqn = closedType.ToDisplayString(fmt);
            // The open generic definition for `typeof(Foo<,>)`: a decorator always has two type parameters.
            var openGenericFqn = decoratorFqn.Substring(0, decoratorFqn.IndexOf('<')) + "<,>";

            builder.Add(new DecoratorInfo(
                decoratorFqn,
                openGenericFqn,
                GetDecoratorExtraDependencies(closedType, fmt),
                predicate == DecoratorPredicate.Result.Conditional,
                declaration.Slot));
        }

        return builder.ToImmutable();
    }

    internal static ImmutableArray<DecoratorDependency> GetDecoratorExtraDependencies(
        INamedTypeSymbol closedType,
        SymbolDisplayFormat fmt) {
        var extraDeps = ImmutableArray.CreateBuilder<DecoratorDependency>();
        var constructors = closedType.Constructors;
        if (constructors.Length == 0)
            return extraDeps.ToImmutable();

        foreach (var param in constructors[0].Parameters) {
            if (param.Type is INamedTypeSymbol paramType &&
                paramType.OriginalDefinition.ToDisplayString() == "Elarion.Abstractions.IHandler<TRequest, TResponse>")
                continue;

            // A HandlerMetadata parameter is supplied by the generator (with the concrete handler type),
            // not resolved from DI — this is what makes attribute-driven decorators position-independent.
            // An optional `HandlerMetadata? handler = null` (a decorator that is also constructed by hand) counts too.
            var isHandlerMetadata = param.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString()
                                    == HandlerMetadataTypeName;
            // An optional reference-type service (`ILoggerFactory? loggerFactory = null`) is resolved with GetService:
            // the decorator declared that it works without it.
            var isOptional = param is { HasExplicitDefaultValue: true, ExplicitDefaultValue: null }
                             && param.Type.IsReferenceType;
            extraDeps.Add(new DecoratorDependency(
                param.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(fmt),
                isHandlerMetadata, isOptional));
        }

        return extraDeps.ToImmutable();
    }

    // A decorator is `Decorator<TRequest, TResponse>`; it applies to a handler only if the handler's request
    // (TRequest) and response (TResponse) satisfy the decorator's type-parameter constraints.
    internal static bool SatisfiesConstraints(INamedTypeSymbol definition, ITypeSymbol requestType,
        ITypeSymbol responseType) {
        var typeParameters = definition.TypeParameters;
        if (typeParameters.Length != 2)
            return true; // Not the expected shape; stay permissive rather than drop the decorator.

        return SatisfiesParameter(typeParameters[0], requestType)
               && SatisfiesParameter(typeParameters[1], responseType);
    }

    private static bool SatisfiesParameter(ITypeParameterSymbol parameter, ITypeSymbol argument) {
        if (parameter.HasReferenceTypeConstraint && argument.IsValueType)
            return false;
        if (parameter.HasValueTypeConstraint && !argument.IsValueType)
            return false;

        foreach (var constraint in parameter.ConstraintTypes) {
            // Substitute the *self* parameter with the concrete argument so a self-referential constraint
            // like `where TResponse : IResultFailureFactory<TResponse>` is honored (it scopes a decorator to
            // Result-returning handlers). A constraint that references a *different* type parameter (e.g.
            // `where TRequest : IFoo<TResponse>`) can't be resolved here, so stay permissive and never drop it.
            var resolved = ResolveConstraint(constraint, parameter, argument);
            if (resolved is null)
                continue;
            if (!SatisfiesType(argument, resolved))
                return false;
        }

        return true;
    }

    // Replaces occurrences of the constrained type parameter (self) with the concrete argument inside the
    // constraint type. Returns null when the constraint references a *different* type parameter, which cannot
    // be resolved in this single-parameter check.
    private static ITypeSymbol? ResolveConstraint(
        ITypeSymbol constraint,
        ITypeParameterSymbol self,
        ITypeSymbol argument) {
        if (constraint is ITypeParameterSymbol)
            return SymbolEqualityComparer.Default.Equals(constraint, self) ? argument : null;

        if (constraint is INamedTypeSymbol { IsGenericType: true } named) {
            var resolvedArgs = new ITypeSymbol[named.TypeArguments.Length];
            for (var i = 0; i < named.TypeArguments.Length; i++) {
                var resolvedArg = ResolveConstraint(named.TypeArguments[i], self, argument);
                if (resolvedArg is null)
                    return null;
                resolvedArgs[i] = resolvedArg;
            }

            return named.OriginalDefinition.Construct(resolvedArgs);
        }

        return constraint;
    }

    private static bool SatisfiesType(ITypeSymbol argument, ITypeSymbol constraint) {
        if (constraint.TypeKind == TypeKind.Interface) {
            if (SymbolEqualityComparer.Default.Equals(argument, constraint))
                return true;
            foreach (var iface in argument.AllInterfaces)
                if (SymbolEqualityComparer.Default.Equals(iface, constraint))
                    return true;

            return false;
        }

        for (var current = argument; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, constraint))
                return true;

        return false;
    }

    private static bool IsNamespaceInScope(string candidateNamespace, string scopeNamespace) {
        return candidateNamespace == scopeNamespace ||
               candidateNamespace.StartsWith(scopeNamespace + ".", StringComparison.Ordinal);
    }
}
