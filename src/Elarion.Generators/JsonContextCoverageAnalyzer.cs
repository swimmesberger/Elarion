using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// ELRPC016: a <c>[Handler]</c>'s request or response type that no <c>JsonSerializerContext</c> of its assembly
/// lists or reaches. Under the AOT-strict default (ADR-0023) such a type has no JSON metadata, so the call fails
/// when it is first made, or when the schema is exported; this reports it where the handler is written.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="DiagnosticAnalyzer"/>, not a generator: a source generator cannot add the missing
/// <c>[JsonSerializable]</c>, because System.Text.Json's own generator does not see generated attributes. The
/// context stays hand-written; this only says what it lacks.
/// </para>
/// <para>
/// It is a suggestion (<see cref="DiagnosticSeverity.Info"/>) by default, because the assembly that declares a handler
/// cannot see which transports its host maps: a host that serves a handler over HTTP only, binding its request from
/// the route and the query string, rightly lists neither. An application whose handlers are called over JSON-RPC
/// raises it (<c>dotnet_diagnostic.ELRPC016.severity = warning</c>).
/// </para>
/// <para>
/// It errs on the side of silence. It reports nothing in an assembly without a context (a host on the reflection
/// fallback, or contexts kept elsewhere), checks only types this assembly declares (a framework or shared-kernel
/// type belongs to another context), and counts as covered every type a listed type reaches the way the
/// System.Text.Json generator does: through public properties and fields, type arguments, array elements, base
/// types and <c>[JsonDerivedType]</c>.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JsonContextCoverageAnalyzer : DiagnosticAnalyzer {
    private const string HandlerAttributeMetadataName = "Elarion.Abstractions.HandlerAttribute";
    private const string HandlerInterfaceMetadataName = "Elarion.Abstractions.IHandler`2";
    private const string ResultMetadataName = "Elarion.Abstractions.Result`1";
    private const string JsonContextMetadataName = "System.Text.Json.Serialization.JsonSerializerContext";

    private const string JsonSerializableMetadataName =
        "System.Text.Json.Serialization.JsonSerializableAttribute";

    private const string JsonDerivedTypeMetadataName =
        "System.Text.Json.Serialization.JsonDerivedTypeAttribute";

    private static readonly DiagnosticDescriptor TypeNotInJsonContext = new(
        "ELRPC016",
        "Handler request or response type is in no JSON context",
        "Handler '{0}' has the {1} type '{2}', which no JsonSerializerContext of this assembly lists or reaches, so "
        + "it has no JSON metadata and a call over JSON-RPC, MCP or a connection fails at run time; add "
        + "[JsonSerializable(typeof({2}))] to the module's context",
        "Elarion.JsonRpc",
        DiagnosticSeverity.Info,
        true);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(TypeNotInJsonContext);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start => {
            var compilation = start.Compilation;
            var handlerAttribute = compilation.GetTypeByMetadataName(HandlerAttributeMetadataName);
            var handlerInterface = compilation.GetTypeByMetadataName(HandlerInterfaceMetadataName);
            var jsonContext = compilation.GetTypeByMetadataName(JsonContextMetadataName);
            var jsonSerializable = compilation.GetTypeByMetadataName(JsonSerializableMetadataName);
            if (handlerAttribute is null || handlerInterface is null || jsonContext is null || jsonSerializable is null)
                return;

            var known = new KnownTypes(
                handlerAttribute,
                handlerInterface,
                compilation.GetTypeByMetadataName(ResultMetadataName),
                jsonContext,
                jsonSerializable,
                compilation.GetTypeByMetadataName(JsonDerivedTypeMetadataName));

            // Computed once, by the first handler analyzed: every type the assembly's contexts list or reach, or
            // null when the assembly has no context.
            var covered = new Lazy<HashSet<ITypeSymbol>?>(
                () => CollectCoveredTypes(compilation, known), LazyThreadSafetyMode.ExecutionAndPublication);

            start.RegisterSymbolAction(
                symbolContext => AnalyzeHandler(symbolContext, known, covered), SymbolKind.NamedType);
        });
    }

    private sealed record KnownTypes(
        INamedTypeSymbol HandlerAttribute,
        INamedTypeSymbol HandlerInterface,
        INamedTypeSymbol? Result,
        INamedTypeSymbol JsonContext,
        INamedTypeSymbol JsonSerializable,
        INamedTypeSymbol? JsonDerivedType);

    private static void AnalyzeHandler(
        SymbolAnalysisContext context, KnownTypes known, Lazy<HashSet<ITypeSymbol>?> covered) {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || !IsOnATransport(type, known))
            return;

        foreach (var contract in type.AllInterfaces) {
            if (!SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, known.HandlerInterface))
                continue;

            var response = contract.TypeArguments[1];
            if (response is INamedTypeSymbol { TypeArguments.Length: 1 } result
                && SymbolEqualityComparer.Default.Equals(result.OriginalDefinition, known.Result))
                response = result.TypeArguments[0];

            Check(context, type, contract.TypeArguments[0], "request", covered);
            Check(context, type, response, "response", covered);
        }
    }

    // [Handler] with no name-routed transport left (Transports = 0) is dispatched in process only.
    private static bool IsOnATransport(INamedTypeSymbol type, KnownTypes known) {
        foreach (var attribute in type.GetAttributes()) {
            if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, known.HandlerAttribute))
                continue;

            foreach (var argument in attribute.NamedArguments)
                if (argument.Key == "Transports" && argument.Value.Value is int transports)
                    return transports != 0;

            return true;
        }

        return false;
    }

    private static void Check(
        SymbolAnalysisContext context,
        INamedTypeSymbol handler,
        ITypeSymbol type,
        string role,
        Lazy<HashSet<ITypeSymbol>?> covered) {
        // Only a concrete type this assembly declares: a framework, shared-kernel or collection type is another
        // context's to list (or the framework's), and a type parameter is checked where it is bound.
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface } named
            || !SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, context.Compilation.Assembly)
            || ContainsTypeParameter(named))
            return;

        if (covered.Value is not { } types || types.Contains(named))
            return;

        context.ReportDiagnostic(Diagnostic.Create(
            TypeNotInJsonContext,
            handler.Locations[0],
            handler.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            role,
            named.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));
    }

    private static bool ContainsTypeParameter(INamedTypeSymbol type) {
        for (var current = type; current is not null; current = current.ContainingType)
            foreach (var argument in current.TypeArguments)
                if (argument is ITypeParameterSymbol
                    || (argument is INamedTypeSymbol named && ContainsTypeParameter(named)))
                    return true;

        return false;
    }

    private static HashSet<ITypeSymbol>? CollectCoveredTypes(Compilation compilation, KnownTypes known) {
        var pending = new Stack<ITypeSymbol>();
        var anyContext = false;
        CollectListedTypes(compilation.Assembly.GlobalNamespace, known, pending, ref anyContext);
        if (!anyContext)
            return null;

        var covered = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        while (pending.Count > 0) {
            var type = pending.Pop();
            if (!covered.Add(type))
                continue;

            switch (type) {
                case IArrayTypeSymbol array:
                    pending.Push(array.ElementType);
                    break;
                case INamedTypeSymbol named:
                    Expand(named, known, pending);
                    break;
            }
        }

        return covered;
    }

    private static void CollectListedTypes(
        INamespaceOrTypeSymbol container, KnownTypes known, Stack<ITypeSymbol> listed, ref bool anyContext) {
        foreach (var member in container.GetMembers()) {
            if (member is INamespaceSymbol @namespace) {
                CollectListedTypes(@namespace, known, listed, ref anyContext);
                continue;
            }

            if (member is not INamedTypeSymbol type)
                continue;

            if (DerivesFrom(type, known.JsonContext)) {
                anyContext = true;
                foreach (var attribute in type.GetAttributes())
                    if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, known.JsonSerializable)
                        && attribute.ConstructorArguments.Length > 0
                        && attribute.ConstructorArguments[0].Value is ITypeSymbol root)
                        listed.Push(root);
            }

            CollectListedTypes(type, known, listed, ref anyContext);
        }
    }

    private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol ancestor) {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, ancestor))
                return true;

        return false;
    }

    // What the System.Text.Json generator generates metadata for once a type is listed. Broader is safe here: a
    // type wrongly counted as covered is a missed warning, never a false one.
    private static void Expand(INamedTypeSymbol type, KnownTypes known, Stack<ITypeSymbol> pending) {
        foreach (var argument in type.TypeArguments)
            pending.Push(argument);

        if (known.JsonDerivedType is not null)
            foreach (var attribute in type.GetAttributes())
                if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, known.JsonDerivedType)
                    && attribute.ConstructorArguments.Length > 0
                    && attribute.ConstructorArguments[0].Value is ITypeSymbol derived)
                    pending.Push(derived);

        // System types contribute their type arguments (a collection's element) but not their own members.
        if (IsSystemType(type))
            return;

        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
            foreach (var member in current.GetMembers())
                switch (member) {
                    case IPropertySymbol { IsStatic: false, IsIndexer: false } property:
                        pending.Push(property.Type);
                        break;
                    case IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } field:
                        pending.Push(field.Type);
                        break;
                }
    }

    private static bool IsSystemType(INamedTypeSymbol type) {
        var @namespace = type.ContainingNamespace;
        while (@namespace is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
            @namespace = @namespace.ContainingNamespace;

        return @namespace is { IsGlobalNamespace: false, Name: "System" };
    }
}
