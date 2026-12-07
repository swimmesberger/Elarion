using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// ELRPC016: a <c>[Handler]</c>'s request or response type that no JSON context of its module lists or reaches.
/// Under the AOT-strict default (ADR-0023) such a type has no JSON metadata, so the call fails when it is first made,
/// or when the schema is exported; this refuses the build where the handler is written (ADR-0149).
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="DiagnosticAnalyzer"/>, not a generator: a source generator cannot add the missing
/// <c>[JsonSerializable]</c>, because System.Text.Json's own generator does not see generated attributes. The
/// context stays hand-written; this says what it lacks, and the code fix in <c>Elarion.Generators.CodeFixes</c> adds
/// the line (or creates the module's context).
/// </para>
/// <para>
/// It checks a handler of a module (its namespace lies under an <c>[AppModule]</c> of this assembly, or the assembly
/// is a <c>[assembly: ModulePart]</c>) that is on a transport (a <c>[Handler]</c> without <c>Transports = 0</c>). A
/// type is checked when it, or a type argument or array element of it, is declared in this assembly or in the
/// module's <c>[assembly: ModuleContracts]</c> assembly; a framework or shared-kernel type belongs to another context.
/// A type is covered when a context the module registration discovers (<see cref="JsonContextDiscovery"/>) lists it
/// or reaches it the way the System.Text.Json generator does: through public properties and fields, type arguments,
/// array elements, base types and <c>[JsonDerivedType]</c>. A context under no module is not registered by anything
/// the generator writes, so it covers nothing.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JsonContextCoverageAnalyzer : DiagnosticAnalyzer {
    /// <summary>The diagnostic's id.</summary>
    public const string DiagnosticId = "ELRPC016";

    /// <summary>Property: the metadata name of the type to list (<c>Compilation.GetTypeByMetadataName</c>), or
    /// absent when the type is an array or a constructed generic, whose display string is in
    /// <see cref="ContractTypeDisplayProperty"/>.</summary>
    public const string ContractTypeProperty = "ContractType";

    /// <summary>Property: the type to list, as C# with fully qualified names.</summary>
    public const string ContractTypeDisplayProperty = "ContractTypeDisplay";

    /// <summary>Property: the type to list, as the message names it (<c>CreateInvoice.Command</c>).</summary>
    public const string ContractTypeShortProperty = "ContractTypeShort";

    /// <summary>Property: the property name System.Text.Json gives the type's metadata, set for a nested type, whose
    /// simple name (<c>Command</c>, <c>Response</c>) other handlers share.</summary>
    public const string TypeInfoPropertyNameProperty = "TypeInfoPropertyName";

    /// <summary>Property: the metadata name of the module's context to add the line to, absent when it has none.</summary>
    public const string ContextProperty = "Context";

    /// <summary>Property: the module's name.</summary>
    public const string ModuleNameProperty = "ModuleName";

    /// <summary>Property: the namespace a new context is declared in (the module's namespace, or for a module part
    /// the handler's).</summary>
    public const string NamespaceProperty = "Namespace";

    /// <summary>Property: the metadata name of the module class, whose folder a new context is created in; absent in
    /// a module part.</summary>
    public const string ModuleTypeProperty = "ModuleType";

    private const string HandlerAttributeMetadataName = "Elarion.Abstractions.HandlerAttribute";
    private const string HandlerInterfaceMetadataName = "Elarion.Abstractions.IHandler`2";
    private const string ResultMetadataName = "Elarion.Abstractions.Result`1";

    private const string JsonDerivedTypeMetadataName =
        "System.Text.Json.Serialization.JsonDerivedTypeAttribute";

    private static readonly DiagnosticDescriptor TypeNotInJsonContext = new(
        DiagnosticId,
        "Handler request or response type is in no JSON context",
        "Handler '{0}' has the {1} type '{2}', which no JSON context of module '{3}' lists or reaches, so it has no "
        + "JSON metadata and a call fails at run time; add [JsonSerializable(typeof({2}))] to the module's context",
        "Elarion.JsonRpc",
        DiagnosticSeverity.Error,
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
            var jsonContext = compilation.GetTypeByMetadataName(JsonContextDiscovery.JsonSerializerContext);
            var jsonSerializable = compilation.GetTypeByMetadataName(JsonContextDiscovery.JsonSerializableAttribute);
            if (handlerAttribute is null || handlerInterface is null || jsonContext is null || jsonSerializable is null)
                return;

            var known = new KnownTypes(
                handlerAttribute,
                handlerInterface,
                compilation.GetTypeByMetadataName(ResultMetadataName),
                jsonSerializable,
                compilation.GetTypeByMetadataName(JsonDerivedTypeMetadataName));

            // Computed once, by the first handler analyzed: the modules of the assembly, their contexts, and every
            // type those contexts list or reach.
            var scope = new Lazy<Scope>(
                () => Scope.Collect(compilation, known), LazyThreadSafetyMode.ExecutionAndPublication);

            start.RegisterSymbolAction(
                symbolContext => AnalyzeHandler(symbolContext, known, scope), SymbolKind.NamedType);
        });
    }

    private sealed record KnownTypes(
        INamedTypeSymbol HandlerAttribute,
        INamedTypeSymbol HandlerInterface,
        INamedTypeSymbol? Result,
        INamedTypeSymbol JsonSerializable,
        INamedTypeSymbol? JsonDerivedType);

    /// <summary>A module of this assembly, with the class that declares it (none for a module part).</summary>
    private sealed record OwnModule(ModuleScanner.Module Module, INamedTypeSymbol? Type);

    private sealed class Scope(
        IReadOnlyList<OwnModule> modules,
        IReadOnlyDictionary<string, INamedTypeSymbol> firstContextByModule,
        HashSet<ITypeSymbol> covered) {
        public IReadOnlyList<OwnModule> Modules { get; } = modules;

        public IReadOnlyDictionary<string, INamedTypeSymbol> FirstContextByModule { get; } = firstContextByModule;

        public HashSet<ITypeSymbol> Covered { get; } = covered;

        public OwnModule? ModuleOf(INamedTypeSymbol type) {
            var ns = JsonContextDiscovery.NamespaceOf(type);
            OwnModule? best = null;
            foreach (var candidate in Modules) {
                if (!ModuleScanner.Contains(candidate.Module, ns))
                    continue;
                if (best is null || candidate.Module.Namespace.Length > best.Module.Namespace.Length)
                    best = candidate;
            }

            return best;
        }

        public static Scope Collect(Compilation compilation, KnownTypes known) {
            var modules = new List<OwnModule>();
            var contexts = new List<INamedTypeSymbol>();
            if (ModuleMembership.ReadAssemblyModule(compilation.Assembly) is { IsContracts: false } part) {
                modules.Add(new OwnModule(ModuleScanner.CreatePart(part.Name, string.Empty), null));
                CollectTypes(compilation.Assembly.GlobalNamespace, null, contexts);
            } else {
                CollectTypes(compilation.Assembly.GlobalNamespace, modules, contexts);
            }

            var scope = new Scope(modules, new Dictionary<string, INamedTypeSymbol>(), []);
            var firstByModule = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
            var pending = new Stack<ITypeSymbol>();
            contexts.Sort(static (a, b) => string.CompareOrdinal(a.ToDisplayString(), b.ToDisplayString()));
            foreach (var context in contexts) {
                if (scope.ModuleOf(context) is not { } owner)
                    continue;

                if (!firstByModule.ContainsKey(owner.Module.Name))
                    firstByModule[owner.Module.Name] = context;

                foreach (var attribute in context.GetAttributes())
                    if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, known.JsonSerializable)
                        && attribute.ConstructorArguments.Length > 0
                        && attribute.ConstructorArguments[0].Value is ITypeSymbol root)
                        pending.Push(root);
            }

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

            return new Scope(modules, firstByModule, covered);
        }

        private static void CollectTypes(
            INamespaceOrTypeSymbol container, List<OwnModule>? modules, List<INamedTypeSymbol> contexts) {
            foreach (var member in container.GetMembers()) {
                if (member is INamespaceSymbol @namespace) {
                    CollectTypes(@namespace, modules, contexts);
                    continue;
                }

                if (member is not INamedTypeSymbol type)
                    continue;

                if (JsonContextDiscovery.IsDiscoverable(type))
                    contexts.Add(type);

                if (modules is not null && ReadModuleName(type) is { } name)
                    modules.Add(new OwnModule(
                        new ModuleScanner.Module(
                            name, JsonContextDiscovery.NamespaceOf(type), type.Name, ModuleScanner.BuildMetadataName(type)),
                        type));

                CollectTypes(type, modules, contexts);
            }
        }

        private static string? ReadModuleName(INamedTypeSymbol type) {
            foreach (var attribute in type.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == ElarionGeneratorConventions.AppModuleAttribute
                    && attribute.ConstructorArguments.Length > 0
                    && attribute.ConstructorArguments[0].Value is string name)
                    return name;

            return null;
        }
    }

    private static void AnalyzeHandler(SymbolAnalysisContext context, KnownTypes known, Lazy<Scope> scope) {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || !IsOnATransport(type, known))
            return;

        if (scope.Value.ModuleOf(type) is not { } module)
            return;

        foreach (var contract in type.AllInterfaces) {
            if (!SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, known.HandlerInterface))
                continue;

            var response = contract.TypeArguments[1];
            if (response is INamedTypeSymbol { TypeArguments.Length: 1 } result
                && SymbolEqualityComparer.Default.Equals(result.OriginalDefinition, known.Result))
                response = result.TypeArguments[0];

            Check(context, type, contract.TypeArguments[0], "request", module, scope.Value);
            Check(context, type, response, "response", module, scope.Value);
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
        OwnModule module,
        Scope scope) {
        if (ContainsTypeParameter(type) || !MentionsModuleType(type, module.Module.Name, context.Compilation)
            || scope.Covered.Contains(type))
            return;

        var properties = ImmutableDictionary.CreateBuilder<string, string?>();
        properties[ContractTypeDisplayProperty] = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        properties[ContractTypeShortProperty] = type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
        if (type is INamedTypeSymbol { IsGenericType: false } named) {
            properties[ContractTypeProperty] = ModuleScanner.BuildMetadataName(named);
            if (named.ContainingType is not null)
                properties[TypeInfoPropertyNameProperty] = NestedName(named);
        }

        properties[ModuleNameProperty] = module.Module.Name;
        properties[NamespaceProperty] = module.Type is null
            ? JsonContextDiscovery.NamespaceOf(handler)
            : module.Module.Namespace;
        if (module.Type is not null)
            properties[ModuleTypeProperty] = module.Module.MetadataName;
        if (scope.FirstContextByModule.TryGetValue(module.Module.Name, out var target))
            properties[ContextProperty] = ModuleScanner.BuildMetadataName(target);

        context.ReportDiagnostic(Diagnostic.Create(
            TypeNotInJsonContext,
            handler.Locations[0],
            properties.ToImmutable(),
            handler.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            role,
            type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
            module.Module.Name));
    }

    /// <summary>The name System.Text.Json's metadata property gets for a nested type: its containing types' names and
    /// its own, joined (<c>CreateInvoice.Command</c> becomes <c>CreateInvoiceCommand</c>).</summary>
    private static string NestedName(INamedTypeSymbol type) {
        var name = type.Name;
        for (var current = type.ContainingType; current is not null; current = current.ContainingType)
            name = current.Name + name;
        return name;
    }

    // Whether the type, a type argument or an array element of it is declared by the module: in this assembly, or in
    // the module's contract assembly. A type the module does not declare is another context's to list.
    private static bool MentionsModuleType(ITypeSymbol type, string moduleName, Compilation compilation) {
        switch (type) {
            case IArrayTypeSymbol array:
                return MentionsModuleType(array.ElementType, moduleName, compilation);
            case INamedTypeSymbol named:
                if (named.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface or TypeKind.Enum
                    && named.ContainingAssembly is { } assembly
                    && (SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly)
                        || ModuleMembership.ReadAssemblyModule(assembly) is { IsContracts: true } contracts
                        && contracts.Name == moduleName))
                    return true;

                foreach (var argument in named.TypeArguments)
                    if (MentionsModuleType(argument, moduleName, compilation))
                        return true;

                return false;
            default:
                return false;
        }
    }

    private static bool ContainsTypeParameter(ITypeSymbol type) {
        switch (type) {
            case ITypeParameterSymbol:
                return true;
            case IArrayTypeSymbol array:
                return ContainsTypeParameter(array.ElementType);
            case INamedTypeSymbol named:
                for (var current = named; current is not null; current = current.ContainingType)
                    foreach (var argument in current.TypeArguments)
                        if (ContainsTypeParameter(argument))
                            return true;
                return false;
            default:
                return false;
        }
    }

    // What the System.Text.Json generator generates metadata for once a type is listed. Broader is safe here: a
    // type wrongly counted as covered is a missed error, never a false one.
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
