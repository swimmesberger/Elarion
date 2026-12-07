using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// The application decorators of a compilation (<c>[HandlerDecorator]</c>, ADR-0146): discovered per node, carried as
/// value-equatable declarations, and re-resolved from the current compilation where a pipeline is built. One
/// definition for the handler, stream, manifest and bootstrapper generators, so the pipeline, the error contract and
/// the host's contributor agree on which decorators wrap which handler.
/// </summary>
internal static class HandlerDecoratorDiscovery {
    public const string AttributeMetadataName = "Elarion.Abstractions.Pipeline.HandlerDecoratorAttribute";

    private const string HandlerInterface = "Elarion.Abstractions.IHandler<TRequest, TResponse>";
    private const string StreamInterface = "Elarion.Abstractions.IStreamHandler<TRequest, TItem>";
    private const string HandlerMetadataName = "Elarion.Abstractions.Pipeline.HandlerMetadata";
    private const string StreamMetadataName = "Elarion.Abstractions.Pipeline.StreamHandlerMetadata";

    /// <summary>The slot values of <c>PipelineSlot</c>.</summary>
    public const int SlotOuter = 0;

    public const int SlotAdmitted = 1;
    public const int SlotInner = 2;

    /// <summary>What a declared decorator wraps.</summary>
    public enum DecoratorKind {
        /// <summary>Not a usable decorator; its declaration carries the diagnostic.</summary>
        Invalid,

        /// <summary>An <c>IHandler&lt;TRequest, TResponse&gt;</c> decorator.</summary>
        Handler,

        /// <summary>An <c>IStreamHandler&lt;TRequest, TItem&gt;</c> decorator.</summary>
        Stream
    }

    /// <summary>One <c>[HandlerDecorator]</c> class of the current compilation.</summary>
    /// <param name="MetadataName">The metadata name the decorator is re-resolved by.</param>
    /// <param name="FullName">The display name: the tie-break of the order within a slot, and the diagnostics' name.</param>
    /// <param name="Namespace">The decorator's namespace, which decides its module scope.</param>
    /// <param name="Slot">The <c>PipelineSlot</c> value.</param>
    /// <param name="Order">The position within the slot, the lowest outermost.</param>
    /// <param name="HostWide">Whether it wraps the handlers of every assembly the host composes.</param>
    /// <param name="Kind">What it wraps, or <see cref="DecoratorKind.Invalid"/>.</param>
    /// <param name="HasConstraints">Whether a type parameter is constrained (not allowed on a host-wide decorator).</param>
    /// <param name="Location">The declaration, for the host-wide check that needs the assembly's trigger.</param>
    /// <param name="Diagnostics">The shape diagnostics, reported once by the handler generator.</param>
    public sealed record Declaration(
        string MetadataName,
        string FullName,
        string Namespace,
        int Slot,
        int Order,
        bool HostWide,
        DecoratorKind Kind,
        bool HasConstraints,
        LocationInfo Location,
        EquatableArray<DiagnosticInfo> Diagnostics);

    internal static readonly DiagnosticDescriptor InvalidDecorator = new(
        "ELPIPE005",
        "Invalid handler decorator",
        "'{0}' is marked [HandlerDecorator] but {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor ConstrainedHostWideDecorator = new(
        "ELPIPE006",
        "Host-wide decorator carries generic constraints",
        "Host-wide decorator '{0}' constrains its type parameters; the host constructs it for every request and response "
        + "type, so remove the constraints and narrow it with 'public static bool AppliesTo(HandlerMetadata handler)'",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor HostWideOutsideHost = new(
        "ELPIPE007",
        "Host-wide decorator outside the host",
        "'{0}' is host-wide, but this assembly has no generated bootstrapper ([assembly: GenerateModuleBootstrapper]); "
        + "declare it in the host's assembly, or drop HostWide to wrap the handlers of this assembly",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    /// <summary>Every <c>[HandlerDecorator]</c> class of the compilation, ordered by metadata name.</summary>
    public static IncrementalValueProvider<EquatableArray<Declaration>> Collect(
        IncrementalGeneratorInitializationContext context) {
        return context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => Create(ctx))
            .Where(static declaration => declaration is not null)
            .Select(static (declaration, _) => declaration!)
            .Collect()
            .Select(static (declarations, _) => declarations
                .OrderBy(static d => d.MetadataName, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("HandlerDecorators");
    }

    private static Declaration? Create(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0)
            return null;

        var attribute = ctx.Attributes[0];
        var slot = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int s
            ? s
            : SlotOuter;
        var order = 0;
        var hostWide = false;
        foreach (var named in attribute.NamedArguments)
            switch (named.Key) {
                case "Order" when named.Value.Value is int value:
                    order = value;
                    break;
                case "HostWide" when named.Value.Value is bool value:
                    hostWide = value;
                    break;
            }

        var fullName = type.ToDisplayString();
        var location = LocationInfo.From(type);
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var kind = ReadKind(type, out var problem);
        if (kind == DecoratorKind.Stream && hostWide) {
            kind = DecoratorKind.Invalid;
            problem = "a host-wide decorator wraps IHandler<TRequest, TResponse> handlers, not streams";
        }

        if (kind == DecoratorKind.Invalid)
            diagnostics.Add(DiagnosticInfo.Create(InvalidDecorator, location, fullName, problem!));

        var hasConstraints = type.TypeParameters.Any(static p =>
            p.HasReferenceTypeConstraint || p.HasValueTypeConstraint || p.HasUnmanagedTypeConstraint
            || p.HasNotNullConstraint || p.HasConstructorConstraint || p.ConstraintTypes.Length > 0);
        if (kind != DecoratorKind.Invalid && hostWide && hasConstraints)
            diagnostics.Add(DiagnosticInfo.Create(ConstrainedHostWideDecorator, location, fullName));

        // The attachment predicate is checked once per decorator, not once per handler it could wrap.
        if (kind != DecoratorKind.Invalid) {
            var predicate = DecoratorPredicate.Detect(
                type, ctx.SemanticModel.Compilation,
                kind == DecoratorKind.Stream ? StreamMetadataName : HandlerMetadataName, out var predicateLocation);
            var metadataType = kind == DecoratorKind.Stream ? "StreamHandlerMetadata" : "HandlerMetadata";
            if (predicate == DecoratorPredicate.Result.NotPublic)
                diagnostics.Add(DiagnosticInfo.Create(
                    HandlerRegistrationGenerator.NonPublicAppliesToPredicate, predicateLocation, type.Name, metadataType));
            else if (predicate == DecoratorPredicate.Result.UnsupportedSignature)
                diagnostics.Add(DiagnosticInfo.Create(
                    HandlerRegistrationGenerator.UnsupportedAppliesToSignature, predicateLocation, type.Name,
                    metadataType));
        }

        var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : string.Empty;
        return new Declaration(
            ModuleScanner.BuildMetadataName(type), fullName, ns, slot, order, hostWide, kind, hasConstraints, location,
            diagnostics.ToImmutable());
    }

    private static DecoratorKind ReadKind(INamedTypeSymbol type, out string? problem) {
        problem = null;
        if (type.IsAbstract || type.IsStatic) {
            problem = "is abstract; a decorator is a class the pipeline constructs";
            return DecoratorKind.Invalid;
        }

        if (type.TypeParameters.Length != 2 || type.ContainingType is not null) {
            problem = "is not a top-level generic class with two type parameters (TRequest and TResponse)";
            return DecoratorKind.Invalid;
        }

        foreach (var candidate in type.AllInterfaces) {
            var definition = candidate.OriginalDefinition.ToDisplayString();
            if (definition != HandlerInterface && definition != StreamInterface)
                continue;

            if (!SymbolEqualityComparer.Default.Equals(candidate.TypeArguments[0], type.TypeParameters[0])
                || !SymbolEqualityComparer.Default.Equals(candidate.TypeArguments[1], type.TypeParameters[1]))
                continue;

            return definition == HandlerInterface ? DecoratorKind.Handler : DecoratorKind.Stream;
        }

        problem = "does not implement IHandler<TRequest, TResponse> or IStreamHandler<TRequest, TItem> over its own "
                  + "type parameters";
        return DecoratorKind.Invalid;
    }

    /// <summary>
    /// Whether a decorator that is not host-wide wraps a handler of <paramref name="handlerNamespace"/>: one in a
    /// module wraps that module's handlers, any other every handler of its assembly.
    /// </summary>
    public static bool InScope(
        Declaration decorator, string handlerNamespace, IReadOnlyList<ModuleScanner.Module> modules) {
        if (ModuleScanner.FindBest(decorator.Namespace, modules) is not { } owner)
            return true;

        return Equals(ModuleScanner.FindBest(handlerNamespace, modules), owner);
    }

    /// <summary>
    /// The decorators of <paramref name="kind"/> that may wrap a handler of <paramref name="handlerNamespace"/>,
    /// outermost first within each slot: the host-wide ones (in the host's assembly only) by order and name, then the
    /// assembly's own by order and name. Generic constraints and <c>AppliesTo</c> are the caller's to apply.
    /// </summary>
    public static List<Declaration> Candidates(
        EquatableArray<Declaration> declarations,
        DecoratorKind kind,
        string handlerNamespace,
        IReadOnlyList<ModuleScanner.Module> modules,
        bool isHost) {
        var result = new List<Declaration>();
        foreach (var declaration in declarations) {
            if (declaration.Kind != kind)
                continue;

            if (declaration.HostWide) {
                // A constrained host-wide decorator is an error (ELPIPE006); outside the host, ELPIPE007.
                if (isHost && !declaration.HasConstraints)
                    result.Add(declaration);
            }
            else if (InScope(declaration, handlerNamespace, modules)) {
                result.Add(declaration);
            }
        }

        result.Sort(CompareWithinSlot);
        return result;
    }

    /// <summary>Orders outermost first: by slot, host-wide before the assembly's own, then order, then full name.</summary>
    public static int CompareWithinSlot(Declaration left, Declaration right) {
        var bySlot = left.Slot.CompareTo(right.Slot);
        if (bySlot != 0) return bySlot;

        var byScope = left.HostWide.CompareTo(right.HostWide);
        if (byScope != 0) return -byScope;

        var byOrder = left.Order.CompareTo(right.Order);
        return byOrder != 0 ? byOrder : string.CompareOrdinal(left.FullName, right.FullName);
    }

    /// <summary>The decorator's open definition in the current compilation.</summary>
    public static INamedTypeSymbol? Resolve(Compilation compilation, Declaration declaration) {
        return compilation.Assembly.GetTypeByMetadataName(declaration.MetadataName);
    }
}
