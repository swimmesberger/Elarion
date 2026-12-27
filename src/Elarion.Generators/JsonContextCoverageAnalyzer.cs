using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// ELRPC016: a contract type of a module that has no JSON metadata: Elarion's generator does not describe it, and no
/// JSON context of the module lists or reaches it. Under the AOT-strict default (ADR-0023) it fails when it is first
/// serialized, or when the schema is exported; this refuses the build where it is declared (ADR-0149).
/// </summary>
/// <remarks>
/// <para>
/// The roots are those of <see cref="JsonMetadataPlanner"/>: the request and response of a handler on a transport (a
/// <c>[Operation]</c> whose <c>Transports</c> is not <c>OperationTransports.None</c>), the request and item of a stream handler, an integration or client
/// event, an actor's state, a <c>[SqlJson]</c> property, and a job's saved state at its <c>IJobContext.SaveAsync&lt;T&gt;</c>
/// or <c>LoadAsync&lt;T&gt;</c> call, of a module of this assembly (by namespace, or the whole assembly for a
/// <c>[assembly: ModulePart]</c>). A root is checked when it, or a type argument or array element of
/// it, is declared in this assembly or in the module's <c>[assembly: ModuleContracts]</c> assembly; a framework or
/// shared-kernel type belongs to another context.
/// </para>
/// <para>
/// A root is covered when the generator describes it (it then writes its metadata into the module's registration), or
/// when a context the module registration discovers (<see cref="JsonContextDiscovery"/>) lists it or reaches it the
/// way the System.Text.Json generator does: through public properties and fields, type arguments, array elements,
/// base types and <c>[JsonDerivedType]</c>. The message says why the generator does not describe it; the code fix in
/// <c>Elarion.Generators.CodeFixes</c> adds the line to the module's context (or creates it).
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

    private const string OperationAttributeMetadataName = OperationDefaults.OperationAttribute;

    private const string JsonDerivedTypeMetadataName =
        "System.Text.Json.Serialization.JsonDerivedTypeAttribute";

    private static readonly DiagnosticDescriptor TypeNotInJsonContext = new(
        DiagnosticId,
        "Contract type has no JSON metadata",
        "'{0}' has the {1} type '{2}', which Elarion's generator does not describe ({4}) and no JSON context of module "
        + "'{3}' lists or reaches, so it has no JSON metadata and fails at run time; add "
        + "[JsonSerializable(typeof({2}))] to the module's context",
        "Elarion.Operations",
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
            var jsonContext = compilation.GetTypeByMetadataName(JsonContextDiscovery.JsonSerializerContext);
            var jsonSerializable = compilation.GetTypeByMetadataName(JsonContextDiscovery.JsonSerializableAttribute);
            if (jsonContext is null || jsonSerializable is null
                || compilation.GetTypeByMetadataName(OperationAttributeMetadataName) is null)
                return;

            var known = new KnownTypes(
                jsonSerializable,
                compilation.GetTypeByMetadataName(JsonDerivedTypeMetadataName));

            // Computed once, by the first type analyzed: the modules of the assembly, their contexts, every type those
            // contexts list or reach, and what Elarion's generator says about every root of every module. The planner
            // is not thread-safe, so nothing calls it after this.
            var scope = new Lazy<Scope>(
                () => Scope.Collect(compilation, known), LazyThreadSafetyMode.ExecutionAndPublication);

            start.RegisterSymbolAction(
                symbolContext => AnalyzeType(symbolContext, scope), SymbolKind.NamedType);

            // A job's saved state (spec 0082) is named only at a call in a method body.
            if (compilation.GetTypeByMetadataName(JsonMetadataPlanner.JobContextMetadataName) is not null)
                start.RegisterOperationAction(
                    operationContext => AnalyzeJobState(operationContext, scope), OperationKind.Invocation);
        });
    }

    private sealed record KnownTypes(INamedTypeSymbol JsonSerializable, INamedTypeSymbol? JsonDerivedType);

    /// <summary>A module of this assembly, with the class that declares it (none for a module part).</summary>
    private sealed record OwnModule(ModuleScanner.Module Module, INamedTypeSymbol? Type);

    private sealed class Scope(
        IReadOnlyList<OwnModule> modules,
        IReadOnlyDictionary<string, INamedTypeSymbol> firstContextByModule,
        HashSet<ITypeSymbol> covered,
        JsonMetadataPlanner? planner = null) {
        private readonly object _gate = new();

        public IReadOnlyList<OwnModule> Modules { get; } = modules;

        public IReadOnlyDictionary<string, INamedTypeSymbol> FirstContextByModule { get; } = firstContextByModule;

        public HashSet<ITypeSymbol> Covered { get; } = covered;

        /// <summary>The roots each type of the assembly contributes, keyed by the type.</summary>
        public Dictionary<ISymbol, List<JsonMetadataPlanner.Root>> RootsByType { get; } =
            new(SymbolEqualityComparer.Default);

        /// <summary>Why Elarion's generator does not describe a root, or null when it does.</summary>
        public Dictionary<ITypeSymbol, string?> Descriptions { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Whether Elarion's generator describes <paramref name="type"/>, and why not: a root found after the scope was
        /// collected, such as a job's state at a call. The planner is not thread-safe, so the calls take turns.
        /// </summary>
        public bool TryDescribe(ITypeSymbol type, out string? reason) {
            lock (_gate) {
                if (!Descriptions.TryGetValue(type, out reason)) {
                    if (planner is null)
                        return false;

                    reason = planner.Describe(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default),
                        new HashSet<string>(StringComparer.Ordinal));
                    Descriptions[type] = reason;
                }

                return true;
            }
        }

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

            var planner = JsonMetadataPlanner.Create(compilation);
            var result = new Scope(modules, firstByModule, covered, planner);
            if (planner is null)
                return result;

            // The assembly's own shared metadata covers what the generator leaves out of its modules (ADR-0180); the
            // name of its class does not matter here.
            JsonMetadataEmitter.CoverShared(
                compilation, planner, modules.Select(static m => m.Module).ToList(), "shared");

            foreach (var type in JsonMetadataEmitter.AllTypes(compilation.Assembly.GlobalNamespace)) {
                if (result.ModuleOf(type) is null)
                    continue;

                var roots = planner.RootsOf(type).ToList();
                Add(type, roots);
            }

            // What a module declares in its contract assembly is reported at the module: that assembly is not compiled here.
            foreach (var module in modules)
                if (module.Type is { } declaration)
                    Add(declaration, [
                        .. ModuleMembership.ContractTypesOf(module.Module.Name, compilation).SelectMany(planner.RootsOf)
                            .Select(root => root with { Site = declaration })
                    ]);

            return result;

            void Add(INamedTypeSymbol owner, List<JsonMetadataPlanner.Root> roots) {
                if (roots.Count == 0) return;

                if (result.RootsByType.TryGetValue(owner, out var others)) others.AddRange(roots);
                else result.RootsByType[owner] = roots;
                foreach (var root in roots)
                    if (!result.Descriptions.ContainsKey(root.Type))
                        result.Descriptions[root.Type] = planner.Describe(
                            root.Type,
                            new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default),
                            new HashSet<string>(StringComparer.Ordinal));
            }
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

    private static void AnalyzeType(SymbolAnalysisContext context, Lazy<Scope> scope) {
        var type = (INamedTypeSymbol)context.Symbol;
        if (!scope.Value.RootsByType.TryGetValue(type, out var roots) || scope.Value.ModuleOf(type) is not { } module)
            return;

        // A handler on no transport (OperationTransports.None) is reached by its type only: its types are described when
        // they can be, and not checked.
        foreach (var root in roots)
            if (root.Checked)
                Check(context, type, root, module, scope.Value);
    }

    // Spec 0082: the T of IJobContext.SaveAsync<T> or LoadAsync<T>, a root of the module the call is written in. A T the
    // build cannot know is ELJOB014's.
    private static void AnalyzeJobState(OperationAnalysisContext context, Lazy<Scope> scope) {
        var invocation = (IInvocationOperation)context.Operation;
        if (JsonMetadataPlanner.JobStateType(invocation.TargetMethod) is not { } state || JsonMetadataPlanner.IsOpen(state))
            return;

        INamedTypeSymbol? owner = null;
        for (var symbol = context.ContainingSymbol; symbol is not null && owner is null; symbol = symbol.ContainingSymbol)
            owner = symbol as INamedTypeSymbol;
        if (owner is null || scope.Value.ModuleOf(owner) is not { } module)
            return;

        // Reported at the call, naming the type it is written in.
        Check(context.Compilation, context.ReportDiagnostic, owner,
            new JsonMetadataPlanner.Root(state, JsonMetadataPlanner.JobStateRole, owner, true), module, scope.Value,
            invocation.Syntax.GetLocation());
    }

    private static void Check(
        SymbolAnalysisContext context,
        INamedTypeSymbol owner,
        JsonMetadataPlanner.Root root,
        OwnModule module,
        Scope scope) {
        Check(context.Compilation, context.ReportDiagnostic, owner, root, module, scope, null);
    }

    private static void Check(
        Compilation compilation,
        Action<Diagnostic> report,
        INamedTypeSymbol owner,
        JsonMetadataPlanner.Root root,
        OwnModule module,
        Scope scope,
        Location? at) {
        var type = root.Type;
        if (ContainsTypeParameter(type) || !MentionsModuleType(type, module.Module.Name, compilation)
            || scope.Covered.Contains(type)
            || !scope.TryDescribe(type, out var reason) || reason is null)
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
            ? JsonContextDiscovery.NamespaceOf(owner)
            : module.Module.Namespace;
        if (module.Type is not null)
            properties[ModuleTypeProperty] = module.Module.MetadataName;
        if (scope.FirstContextByModule.TryGetValue(module.Module.Name, out var target))
            properties[ContextProperty] = ModuleScanner.BuildMetadataName(target);

        var site = root.Site;
        report(Diagnostic.Create(
            TypeNotInJsonContext,
            at ?? site.Locations.FirstOrDefault(static l => l.IsInSource) ?? owner.Locations[0],
            properties.ToImmutable(),
            site is IPropertySymbol property
                ? owner.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + "." + property.Name
                : site.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            root.Role,
            type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
            module.Module.Name,
            reason));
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
