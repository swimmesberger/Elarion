using System.Text;
using Microsoft.CodeAnalysis;
using static Elarion.Generators.JsonMetadataPlanner;

namespace Elarion.Generators;

/// <summary>
/// Writes the JSON metadata of a module's contract types (ADR-0149, stage two): one
/// <c>{ModuleType}ElarionJsonMetadata</c> class per module, a <c>JsonSerializerContext</c> that answers for the types
/// <see cref="JsonMetadataPlanner"/> describes, built with the same <c>JsonMetadataServices</c> calls System.Text.Json's
/// generator writes for them. An assembly marked <c>[assembly: SharedJsonMetadata]</c> also gets one
/// <see cref="SharedClassName"/> class for its shared-kernel types, which the modules leave out of theirs (ADR-0180).
/// </summary>
internal static class JsonMetadataEmitter {
    public const string ClassSuffix = "ElarionJsonMetadata";

    private const string Metadata = "global::System.Text.Json.Serialization.Metadata.";
    private const string Services = Metadata + "JsonMetadataServices.";
    private const string Serialization = "global::System.Text.Json.Serialization.";
    private const string Options = "global::System.Text.Json.JsonSerializerOptions";

    /// <summary>The class name of an assembly's shared metadata (ADR-0180), in its root namespace.</summary>
    public const string SharedClassName = "ElarionSharedJsonMetadata";

    private const string SharedJsonContextFqn = "global::Elarion.Abstractions.Serialization.SharedJsonContext";

    private const string MemberInitializers = "global::Elarion.Abstractions.Serialization.IJsonMemberInitializers";

    /// <summary>The metadata a module's registration contributes.</summary>
    /// <param name="ModuleName">The module's name.</param>
    /// <param name="Namespace">The namespace of the module type (or of a module part's generated type).</param>
    /// <param name="TypeName">The module's simple type name.</param>
    /// <param name="Source">The generated class, or <see langword="null"/> when shared contexts cover every type the
    /// module reaches.</param>
    /// <param name="SharedContexts">The shared contexts that cover a type the module reaches, sorted by name.</param>
    public sealed record Output(
        string ModuleName, string Namespace, string TypeName, string? Source, EquatableArray<string> SharedContexts) {
        public string? ClassFqn => Source is null
            ? null
            : "global::" + (Namespace.Length == 0 ? string.Empty : Namespace + ".") + TypeName + ClassSuffix;
    }

    /// <summary>The assembly's shared metadata (ADR-0180): its generated class, which announces itself.</summary>
    public sealed record SharedOutput(string Namespace, string Source);

    /// <summary>What the generator writes: the metadata of each module, and the assembly's shared metadata.</summary>
    public sealed record Plan(EquatableArray<Output> Modules, SharedOutput? Shared) {
        public static readonly Plan Empty = new(EquatableArray<Output>.Empty, null);
    }

    /// <summary>
    /// Plans and writes the metadata of the compilation. When the assembly asks for shared metadata
    /// (<c>[assembly: SharedJsonMetadata]</c>), the closure of its shared roots goes into one
    /// <see cref="SharedClassName"/> class. For each module, the closure of each root
    /// <see cref="JsonMetadataPlanner.Describe"/> accepts, without the types a shared context covers; a module with no
    /// type of its own to describe gets no class. The state types of the jobs' saved state (<paramref name="jobStates"/>,
    /// spec 0082) are roots of the module the call is written in.
    /// </summary>
    public static Plan Build(
        Compilation compilation, EquatableArray<ModuleScanner.Module> modules, string rootNamespace,
        EquatableArray<JobStateDiscovery.Use> jobStates = default) {
        if (JsonMetadataPlanner.Create(compilation) is not { } planner)
            return Plan.Empty;

        var moduleList = modules.ToList();
        var shared = BuildShared(compilation, planner, moduleList, rootNamespace);
        if (moduleList.Count == 0)
            return new Plan(EquatableArray<Output>.Empty, shared);

        var closures = new Dictionary<string, HashSet<ITypeSymbol>>(StringComparer.Ordinal);
        var contexts = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace)) {
            if (ModuleScanner.FindBest(JsonContextDiscovery.NamespaceOf(type), moduleList) is not { } module)
                continue;

            foreach (var root in planner.RootsOf(type))
                Describe(module.Name, root.Type);
        }

        // Spec 0127, FR-014: what the module declares in its contract assembly, which has no generator that writes metadata.
        foreach (var module in moduleList)
        foreach (var type in ModuleMembership.ContractTypesOf(module.Name, compilation))
        foreach (var root in planner.RootsOf(type))
            Describe(module.Name, root.Type);

        // Spec 0082: a job's saved state, found at its SaveAsync<T> and LoadAsync<T> calls.
        foreach (var use in jobStates) {
            if (ModuleScanner.FindBest(use.Namespace, moduleList) is not { } module
                || JobStateDiscovery.Resolve(use, compilation) is not { } state)
                continue;

            Describe(module.Name, state);
        }

        var outputs = new List<Output>();
        foreach (var module in moduleList) {
            if (!closures.TryGetValue(module.Name, out var closure))
                continue;

            var used = contexts[module.Name];
            if (closure.Count == 0 && used.Count == 0)
                continue;

            outputs.Add(new Output(
                module.Name,
                module.Namespace,
                module.TypeName,
                closure.Count == 0 ? null : Emit(module.Namespace, module.TypeName + ClassSuffix, closure, planner, null),
                used.ToEquatableArray()));
        }

        return new Plan(outputs.ToEquatableArray(), shared);

        void Describe(string moduleName, ITypeSymbol root) {
            if (!closures.TryGetValue(moduleName, out var closure)) {
                closure = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
                closures[moduleName] = closure;
                contexts[moduleName] = new SortedSet<string>(StringComparer.Ordinal);
            }

            planner.Describe(root, closure, contexts[moduleName]);
        }
    }

    /// <summary>The fully qualified name of the shared metadata class of an assembly with this root namespace.</summary>
    public static string SharedClassFqn(string rootNamespace) =>
        "global::" + (rootNamespace.Length == 0 ? string.Empty : rootNamespace + ".") + SharedClassName;

    /// <summary>
    /// The closure of the assembly's shared roots (<see cref="JsonMetadataPlanner.SharedRoots"/>), every type of it
    /// described, including those another shared context covers: a shared metadata class depends on no other one, so
    /// a module that contributes it needs nothing more. The planner then counts the types it announces as covered.
    /// </summary>
    private static SharedOutput? BuildShared(
        Compilation compilation, JsonMetadataPlanner planner, List<ModuleScanner.Module> modules, string rootNamespace) {
        if (CoverShared(compilation, planner, modules, SharedClassFqn(rootNamespace)) is not { } closure)
            return null;

        var announced = JsonMetadataPlanner.AnnouncedTypes(closure, compilation.Assembly)
            .Select(Fqn)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToList();
        return new SharedOutput(rootNamespace, Emit(rootNamespace, SharedClassName, closure, planner, announced));
    }

    /// <summary>
    /// The closure of the assembly's shared roots, which <paramref name="planner"/> then counts as covered by
    /// <paramref name="contextFqn"/>; <see langword="null"/> when the assembly asks for no shared metadata or has none
    /// to describe. One rule for the generator and for <c>ELRPC016</c>. An assembly with modules shares the types its
    /// modules reach (<see cref="JsonMetadataPlanner.ReachedSharedRoots"/>); one without shares every type under no
    /// module that can be a contract (<see cref="JsonMetadataPlanner.SharedRoots"/>, ADR-0187).
    /// </summary>
    public static HashSet<ITypeSymbol>? CoverShared(
        Compilation compilation,
        JsonMetadataPlanner planner,
        IReadOnlyList<ModuleScanner.Module> modules,
        string contextFqn) {
        if (compilation.GetTypeByMetadataName(JsonMetadataPlanner.SharedJsonContextAttribute) is null
            || !JsonMetadataPlanner.AsksForSharedMetadata(compilation.Assembly))
            return null;

        var roots = modules.Count == 0
            ? planner.SharedRoots(type => IsUnderAModule(type, modules))
            : planner.ReachedSharedRoots(ModuleRoots(compilation, planner, modules), type => IsUnderAModule(type, modules));
        var closure = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var root in roots.ToList())
            planner.Describe(root, closure);
        if (closure.Count == 0)
            return null;

        planner.CoverOwnShared(closure, contextFqn);
        return closure;
    }

    // The roots of the assembly's modules, as Build and ELRPC016 walk them. A generated type is skipped: the analyzer sees
    // generator output, the generator does not, and both must find the same shared roots.
    private static IEnumerable<ITypeSymbol> ModuleRoots(
        Compilation compilation, JsonMetadataPlanner planner, IReadOnlyList<ModuleScanner.Module> modules) {
        foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace))
            if (IsUnderAModule(type, modules) && !JsonMetadataPlanner.IsGenerated(type))
                foreach (var root in planner.RootsOf(type))
                    yield return root.Type;
    }

    /// <summary>Whether <paramref name="type"/> belongs to one of <paramref name="modules"/>.</summary>
    public static bool IsUnderAModule(INamedTypeSymbol type, IReadOnlyList<ModuleScanner.Module> modules) =>
        ModuleScanner.FindBest(JsonContextDiscovery.NamespaceOf(type), modules) is not null;

    /// <summary>Every type declared in <paramref name="container"/>, nested types included.</summary>
    public static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceOrTypeSymbol container) {
        foreach (var member in container.GetMembers()) {
            if (member is INamespaceSymbol ns) {
                foreach (var type in AllTypes(ns))
                    yield return type;
            } else if (member is INamedTypeSymbol type) {
                yield return type;
                foreach (var nested in AllTypes(type))
                    yield return nested;
            }
        }
    }

    /// <summary>
    /// The methods that set init-only and non-public properties. A generic type's stand in a generic class that repeats
    /// the parameters of its definition, one class per definition: the runtime matches an accessor of a generic type by
    /// the definition's signature, so one written for the closed type throws an <c>InvalidProgramException</c>.
    /// </summary>
    private sealed class SetterAccessors {
        private const string Attribute =
            "[global::System.Runtime.CompilerServices.UnsafeAccessorAttribute(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"set_";

        private readonly StringBuilder _methods = new();
        private readonly List<Holder> _holders = [];
        private readonly Dictionary<INamedTypeSymbol, Holder> _byDefinition = new(SymbolEqualityComparer.Default);

        /// <summary>Adds the setter of a property of a type that is not generic; returns the call's target.</summary>
        public string Add(string name, PropertyShape property) {
            _methods.AppendLine();
            _methods.Append("    ").Append(Attribute).Append(property.Name).AppendLine("\")]");
            _methods.Append("    private static extern void ").Append(name).Append('(').Append(Fqn(property.DeclaringType))
                .Append(" obj, ").Append(Fqn(property.Property.Type)).AppendLine(" value);");
            return name;
        }

        /// <summary>Adds the setter of a property of a generic type, once per definition; returns the call's target.</summary>
        public string AddGeneric(PropertyShape property) {
            var definition = property.DeclaringType.OriginalDefinition;
            if (!_byDefinition.TryGetValue(definition, out var holder)) {
                holder = new Holder("Setters_" + _holders.Count, definition);
                _byDefinition[definition] = holder;
                _holders.Add(holder);
            }

            if (holder.Properties.Add(property.Name)) {
                holder.Methods.AppendLine();
                holder.Methods.Append("        ").Append(Attribute).Append(property.Name).AppendLine("\")]");
                holder.Methods.Append("        public static extern void ").Append(property.Name).Append('(')
                    .Append(Fqn(definition)).Append(" obj, ").Append(Fqn(property.Property.OriginalDefinition.Type))
                    .AppendLine(" value);");
            }

            return holder.Name + "<" + string.Join(", ", TypeArgumentsOf(property.DeclaringType).Select(Fqn)) + ">."
                   + property.Name;
        }

        public void AppendTo(StringBuilder sb) {
            sb.Append(_methods);
            foreach (var holder in _holders) {
                var parameters = TypeParametersOf(holder.Definition);
                sb.AppendLine();
                sb.Append("    private static class ").Append(holder.Name).Append('<')
                    .Append(string.Join(", ", parameters.Select(static p => p.Name))).Append('>');
                foreach (var parameter in parameters) {
                    var constraints = Constraints(parameter);
                    if (constraints.Length > 0)
                        sb.AppendLine().Append("        where ").Append(parameter.Name).Append(" : ").Append(constraints);
                }

                sb.AppendLine().Append("    {");
                sb.Append(holder.Methods).AppendLine("    }");
            }
        }

        private static string Constraints(ITypeParameterSymbol parameter) {
            var constraints = new List<string>();
            if (parameter.HasUnmanagedTypeConstraint)
                constraints.Add("unmanaged");
            else if (parameter.HasValueTypeConstraint)
                constraints.Add("struct");
            else if (parameter.HasReferenceTypeConstraint)
                constraints.Add(parameter.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated
                    ? "class?"
                    : "class");
            else if (parameter.HasNotNullConstraint)
                constraints.Add("notnull");
            constraints.AddRange(parameter.ConstraintTypes.Select(Fqn));
            if (parameter.HasConstructorConstraint)
                constraints.Add("new()");
            return string.Join(", ", constraints);
        }

        private sealed class Holder(string name, INamedTypeSymbol definition) {
            public string Name { get; } = name;
            public INamedTypeSymbol Definition { get; } = definition;
            public HashSet<string> Properties { get; } = new(StringComparer.Ordinal);
            public StringBuilder Methods { get; } = new();
        }
    }

    private static string Fqn(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    /// <param name="namespace">The namespace of the class.</param>
    /// <param name="className">The class name.</param>
    /// <param name="closure">The types the class describes.</param>
    /// <param name="planner">The planner that described them.</param>
    /// <param name="announced">For shared metadata, the types its <c>[assembly: SharedJsonContext]</c> announces as
    /// covered (fully qualified, sorted); <see langword="null"/> for a module's.</param>
    private static string Emit(
        string @namespace,
        string className,
        HashSet<ITypeSymbol> closure,
        JsonMetadataPlanner planner,
        IReadOnlyList<string>? announced) {
        var types = closure.Select(t => (Name: Fqn(t), Shape: planner.ShapeOf(t)))
            .OrderBy(static t => t.Name, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ModuleDefaultServicesGenerator");
        sb.AppendLine("// Do not edit this file manually.");
        sb.AppendLine("#nullable enable annotations");
        sb.AppendLine("#nullable disable warnings");
        sb.AppendLine("#pragma warning disable CS0612, CS0618, CS1591");
        sb.AppendLine();
        if (announced is not null) {
            // Read from this assembly's metadata by the generator of every assembly that references it (ADR-0180).
            sb.Append("[assembly: ").Append(SharedJsonContextFqn).Append("(typeof(")
                .Append(SharedClassFqn(@namespace)).Append(')');
            foreach (var name in announced)
                sb.AppendLine(",").Append("    typeof(").Append(name).Append(')');
            sb.AppendLine(")]");
            sb.AppendLine();
        }

        if (@namespace.Length > 0) {
            sb.Append("namespace ").Append(@namespace).AppendLine(";");
            sb.AppendLine();
        }

        if (announced is null) {
            sb.AppendLine("/// <summary>The JSON metadata Elarion's generator writes for the module's contract types (ADR-0149). The");
            sb.AppendLine("/// module's registration contributes <see cref=\"Default\"/>; a host that composes the module's JSON alone may too.</summary>");
        } else {
            sb.AppendLine("/// <summary>The JSON metadata Elarion's generator writes once for this assembly's shared-kernel types (ADR-0180). A");
            sb.AppendLine("/// module that reaches one of them leaves it out of its own metadata and contributes <see cref=\"Default\"/>.</summary>");
        }
        sb.Append("public sealed class ").Append(className).Append(" : ").Append(Serialization)
            .Append("JsonSerializerContext, ").Append(Metadata).Append("IJsonTypeInfoResolver, ")
            .AppendLine(MemberInitializers);
        sb.AppendLine("{");
        sb.AppendLine("    private const global::System.Reflection.BindingFlags InstanceMemberBindingFlags =");
        sb.AppendLine("        global::System.Reflection.BindingFlags.Instance |");
        sb.AppendLine("        global::System.Reflection.BindingFlags.Public |");
        sb.AppendLine("        global::System.Reflection.BindingFlags.NonPublic;");
        sb.AppendLine();
        sb.Append("    public static ").Append(className).Append(" Default { get; } = new ").Append(className)
            .Append("(new ").Append(Options).AppendLine("());");
        sb.AppendLine();
        sb.Append("    private ").Append(className).Append('(').Append(Options).AppendLine(" options) : base(options)");
        sb.AppendLine("    {");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.Append("    protected override ").Append(Options).AppendLine("? GeneratedSerializerOptions => null;");
        sb.AppendLine();
        sb.Append("    public override ").Append(Metadata).AppendLine("JsonTypeInfo? GetTypeInfo(global::System.Type type)");
        sb.AppendLine("    {");
        sb.Append("        Options.TryGetTypeInfo(type, out ").Append(Metadata).AppendLine("JsonTypeInfo? typeInfo);");
        sb.AppendLine("        return typeInfo;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.Append("    ").Append(Metadata).Append("JsonTypeInfo? ").Append(Metadata)
            .Append("IJsonTypeInfoResolver.GetTypeInfo(global::System.Type type, ").Append(Options).AppendLine(" options)");
        sb.AppendLine("    {");
        for (var i = 0; i < types.Count; i++) {
            sb.Append("        if (type == typeof(").Append(types[i].Name).AppendLine("))");
            sb.Append("            return Create_").Append(i).AppendLine("(options);");
        }

        sb.AppendLine("        return null;");
        sb.AppendLine("    }");
        EmitMemberInitializers(sb, types);
        EmitHelpers(sb);

        var accessors = new SetterAccessors();
        for (var i = 0; i < types.Count; i++)
            EmitType(sb, accessors, i, types[i].Name, types[i].Shape);

        accessors.AppendTo(sb);
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// The members declared with an initializer that states a value, per described type: the schema export reads them
    /// from the type's originating resolver, so such a request member is optional even when its initializer equals the
    /// CLR default (ADR-0184). Declarations that are not in source are left out; the export probes those.
    /// </summary>
    private static void EmitMemberInitializers(StringBuilder sb, List<(string Name, TypeShape Shape)> types) {
        sb.AppendLine();
        sb.Append("    bool ").Append(MemberInitializers)
            .AppendLine(".HasInitializer(global::System.Type type, string property)");
        sb.AppendLine("    {");
        foreach (var (name, shape) in types) {
            if (shape is not { Kind: ShapeKind.Object, Object: { } data }) continue;

            var initialized = data.Properties
                .Where(static p => RequestMemberDefaults.HasInitializer(p.Property) == true)
                .Select(static p => "\"" + p.Name + "\"")
                .ToList();
            if (initialized.Count == 0) continue;

            sb.Append("        if (type == typeof(").Append(name).AppendLine("))");
            sb.Append("            return property is ").Append(string.Join(" or ", initialized)).AppendLine(";");
        }

        sb.AppendLine("        return false;");
        sb.AppendLine("    }");
    }

    private static void EmitHelpers(StringBuilder sb) {
        sb.AppendLine();
        sb.Append("    private static bool TryGetTypeInfoForRuntimeCustomConverter<TJsonMetadataType>(").Append(Options)
            .Append(" options, out ").Append(Metadata).AppendLine("JsonTypeInfo<TJsonMetadataType> jsonTypeInfo)");
        sb.AppendLine("    {");
        sb.AppendLine("        for (int i = 0; i < options.Converters.Count; i++)");
        sb.AppendLine("        {");
        sb.Append("            ").Append(Serialization).AppendLine("JsonConverter? converter = options.Converters[i];");
        sb.AppendLine("            if (converter?.CanConvert(typeof(TJsonMetadataType)) == true)");
        sb.AppendLine("            {");
        sb.Append("                jsonTypeInfo = ").Append(Services)
            .AppendLine("CreateValueInfo<TJsonMetadataType>(options, ExpandConverter(typeof(TJsonMetadataType), converter, options, validateCanConvert: false));");
        sb.AppendLine("                return true;");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        jsonTypeInfo = null;");
        sb.AppendLine("        return false;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.Append("    private static ").Append(Serialization).Append("JsonConverter ExpandConverter(global::System.Type type, ")
            .Append(Serialization).Append("JsonConverter converter, ").Append(Options)
            .AppendLine(" options, bool validateCanConvert = true)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (validateCanConvert && !converter.CanConvert(type))");
        sb.AppendLine("            throw new global::System.InvalidOperationException(string.Format(\"The converter '{0}' is not compatible with the type '{1}'.\", converter.GetType(), type));");
        sb.AppendLine();
        sb.Append("        if (converter is ").Append(Serialization).AppendLine("JsonConverterFactory factory)");
        sb.AppendLine("        {");
        sb.AppendLine("            converter = factory.CreateConverter(type, options);");
        sb.Append("            if (converter is null || converter is ").Append(Serialization).AppendLine("JsonConverterFactory)");
        sb.AppendLine("                throw new global::System.InvalidOperationException(string.Format(\"The converter '{0}' cannot return null or a JsonConverterFactory instance.\", factory.GetType()));");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        return converter;");
        sb.AppendLine("    }");
    }

    private static void EmitType(StringBuilder sb, SetterAccessors accessors, int index, string type, TypeShape shape) {
        sb.AppendLine();
        sb.Append("    private ").Append(Metadata).Append("JsonTypeInfo<").Append(type).Append("> Create_").Append(index)
            .Append('(').Append(Options).AppendLine(" options)");
        sb.AppendLine("    {");
        sb.Append("        if (!TryGetTypeInfoForRuntimeCustomConverter<").Append(type).Append(">(options, out ")
            .Append(Metadata).Append("JsonTypeInfo<").Append(type).AppendLine("> jsonTypeInfo))");
        sb.AppendLine("        {");
        switch (shape.Kind) {
            case ShapeKind.Value:
                sb.Append("            jsonTypeInfo = ").Append(Services).Append("CreateValueInfo<").Append(type)
                    .Append(">(options, ").Append(Services).Append(shape.ConverterProperty).AppendLine(");");
                break;
            case ShapeKind.Enum:
                sb.Append("            jsonTypeInfo = ").Append(Services).Append("CreateValueInfo<").Append(type)
                    .Append(">(options, ").Append(Services).Append("GetEnumConverter<").Append(type).AppendLine(">(options));");
                break;
            case ShapeKind.Nullable:
                sb.Append("            jsonTypeInfo = ").Append(Services).Append("CreateValueInfo<").Append(type)
                    .Append(">(options, ").Append(Services).Append("GetNullableConverter<").Append(Fqn(shape.Element!))
                    .AppendLine(">(options));");
                break;
            case ShapeKind.Converter:
                sb.Append("            jsonTypeInfo = ").Append(Services).Append("CreateValueInfo<").Append(type)
                    .Append(">(options, ExpandConverter(typeof(").Append(type).Append("), ")
                    .Append(NewConverter(shape.ConverterType!, shape.Type)).AppendLine(", options));");
                break;
            case ShapeKind.Collection:
                EmitCollection(sb, type, shape);
                break;
            case ShapeKind.Object:
                EmitObject(sb, accessors, index, type, shape.Object!);
                break;
        }

        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        jsonTypeInfo.OriginatingResolver = this;");
        sb.AppendLine("        return jsonTypeInfo;");
        sb.AppendLine("    }");
        if (shape.Kind == ShapeKind.Object)
            EmitObjectMembers(sb, accessors, index, type, shape.Object!);
    }

    // A non-generic JsonStringEnumConverter creates its generic sibling through reflection; on an enum it is the same
    // as JsonStringEnumConverter<TEnum>, which needs none.
    private static string NewConverter(INamedTypeSymbol converter, ITypeSymbol target) {
        var underlying = target is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n
            ? n.TypeArguments[0]
            : target;
        if (converter.ToDisplayString() == "System.Text.Json.Serialization.JsonStringEnumConverter"
            && underlying.TypeKind == TypeKind.Enum)
            return "new " + Serialization + "JsonStringEnumConverter<" + Fqn(underlying) + ">()";
        return "new " + Fqn(converter) + "()";
    }

    private static void EmitCollection(StringBuilder sb, string type, TypeShape shape) {
        sb.Append("            var info = new ").Append(Metadata).Append("JsonCollectionInfoValues<").Append(type)
            .AppendLine(">");
        sb.AppendLine("            {");
        sb.Append("                ObjectCreator = ").Append(shape.Creator is null ? "null" : "static () => " + shape.Creator)
            .AppendLine(",");
        sb.AppendLine("                SerializeHandler = null,");
        sb.Append("                PolymorphismOptions = new ").Append(Metadata).AppendLine("JsonPolymorphismOptions(),");
        sb.AppendLine("                TypeClassifierFactory = null,");
        sb.AppendLine("            };");
        sb.AppendLine();
        sb.Append("            jsonTypeInfo = ").Append(Services).Append(shape.Factory).Append('<');
        if (shape.Factory == "CreateArrayInfo") {
            sb.Append(Fqn(shape.Element!));
        } else {
            sb.Append(type).Append(", ");
            if (shape.Key is not null)
                sb.Append(Fqn(shape.Key)).Append(", ");
            sb.Append(Fqn(shape.Element!));
        }

        sb.AppendLine(">(options, info);");
        sb.AppendLine("            jsonTypeInfo.NumberHandling = null;");
    }

    private static void EmitObject(StringBuilder sb, SetterAccessors accessors, int index, string type, ObjectShapeData data) {
        var constructor = data.Constructor;
        var parameterized = constructor is not null
                            && (constructor.Parameters.Length > 0 || data.MemberInitializers.Count > 0);
        sb.Append("            var objectInfo = new ").Append(Metadata).Append("JsonObjectInfoValues<").Append(type)
            .AppendLine(">");
        sb.AppendLine("            {");
        sb.Append("                ObjectCreator = ")
            .Append(constructor is not null && !parameterized ? "static () => new " + type + "()" : "null")
            .AppendLine(",");
        sb.Append("                ObjectWithParameterizedConstructorCreator = ");
        if (parameterized) {
            sb.Append("static args => new ").Append(type).Append('(');
            var position = 0;
            foreach (var parameter in constructor!.Parameters) {
                if (position > 0)
                    sb.Append(", ");
                sb.Append('(').Append(Fqn(parameter.Type)).Append(")args[").Append(position++).Append(']');
            }

            sb.Append(')');
            if (data.MemberInitializers.Count > 0) {
                sb.Append("{ ");
                for (var i = 0; i < data.MemberInitializers.Count; i++) {
                    var member = data.MemberInitializers[i];
                    if (i > 0)
                        sb.Append(", ");
                    sb.Append(member.Name).Append(" = (").Append(Fqn(member.Property.Type)).Append(")args[")
                        .Append(position++).Append(']');
                }

                sb.Append(" }");
            }

            sb.AppendLine(",");
        } else {
            sb.AppendLine("null,");
        }

        sb.Append("                PropertyMetadataInitializer = _ => PropInit_").Append(index).AppendLine("(options),");
        sb.Append("                ConstructorParameterMetadataInitializer = ")
            .Append(parameterized ? "CtorParams_" + index : "null").AppendLine(",");
        sb.Append("                ConstructorAttributeProviderFactory = ");
        if (constructor is null) {
            sb.AppendLine("null,");
        } else {
            sb.Append("static () => typeof(").Append(type)
                .Append(").GetConstructor(InstanceMemberBindingFlags, binder: null, ");
            if (constructor.Parameters.Length == 0)
                sb.Append("global::System.Array.Empty<global::System.Type>()");
            else
                sb.Append("new[] {").Append(string.Join(", ", constructor.Parameters.Select(p => "typeof(" + Fqn(p.Type) + ")")))
                    .Append('}');
            sb.AppendLine(", modifiers: null),");
        }

        sb.AppendLine("                SerializeHandler = null,");
        sb.Append("                PolymorphismOptions = new ").Append(Metadata).Append("JsonPolymorphismOptions");
        if (data.Polymorphism is null) {
            sb.AppendLine("(),");
        } else {
            sb.AppendLine();
            sb.AppendLine("                {");
            foreach (var setting in data.Polymorphism.Settings)
                sb.Append("                    ").Append(setting.Key).Append(" = ").Append(setting.Value).AppendLine(",");
            sb.AppendLine("                    DerivedTypes =");
            sb.AppendLine("                    {");
            foreach (var (derived, discriminator) in data.Polymorphism.Derived) {
                sb.Append("                        new ").Append(Metadata).Append("JsonDerivedType(typeof(").Append(Fqn(derived))
                    .Append(')');
                if (discriminator is not null)
                    sb.Append(", ").Append(discriminator);
                sb.AppendLine("),");
            }

            sb.AppendLine("                    },");
            sb.AppendLine("                },");
        }

        sb.AppendLine("                TypeClassifierFactory = null,");
        sb.AppendLine("            };");
        sb.AppendLine();
        sb.Append("            jsonTypeInfo = ").Append(Services).Append("CreateObjectInfo<").Append(type)
            .AppendLine(">(options, objectInfo);");
        sb.Append("            jsonTypeInfo.NumberHandling = ").Append(data.NumberHandling ?? "null").AppendLine(";");
    }

    private static void EmitObjectMembers(
        StringBuilder sb, SetterAccessors accessors, int index, string type, ObjectShapeData data) {
        sb.AppendLine();
        sb.Append("    private static ").Append(Metadata).Append("JsonPropertyInfo[] PropInit_").Append(index).Append('(')
            .Append(Options).AppendLine(" options)");
        sb.AppendLine("    {");
        sb.Append("        var properties = new ").Append(Metadata).Append("JsonPropertyInfo[").Append(data.Properties.Count)
            .AppendLine("];");
        for (var i = 0; i < data.Properties.Count; i++) {
            var property = data.Properties[i];
            var propertyType = Fqn(property.Property.Type);
            var declaring = Fqn(property.DeclaringType);
            sb.AppendLine();
            sb.Append("        var info").Append(i).Append(" = new ").Append(Metadata).Append("JsonPropertyInfoValues<")
                .Append(propertyType).AppendLine(">");
            sb.AppendLine("        {");
            sb.AppendLine("            IsProperty = true,");
            sb.AppendLine("            IsPublic = true,");
            sb.Append("            IsVirtual = ")
                .Append(property.Property.IsVirtual || property.Property.IsOverride || property.Property.IsAbstract
                    ? "true"
                    : "false").AppendLine(",");
            sb.Append("            DeclaringType = typeof(").Append(declaring).AppendLine("),");
            sb.Append("            Converter = ");
            if (property.ConverterFqn is null)
                sb.AppendLine("null,");
            else
                sb.Append('(').Append(Serialization).Append("JsonConverter<").Append(propertyType)
                    .Append(">)ExpandConverter(typeof(").Append(propertyType).Append("), ")
                    .Append(NewConverter(property.ConverterFqn, property.Property.Type)).AppendLine(", options),");
            sb.Append("            Getter = ")
                .Append(property.HasGetter ? $"static obj => (({declaring})obj).{property.Name}" : "null").AppendLine(",");
            sb.Append("            Setter = ");
            switch (property.Setter) {
                case SetterKind.Direct:
                    sb.Append("static (obj, value) => ((").Append(declaring).Append(")obj).").Append(property.Name)
                        .AppendLine(" = value!,");
                    break;
                case SetterKind.Accessor:
                    var accessor = property.DeclaringType.IsGenericType
                        ? accessors.AddGeneric(property)
                        : accessors.Add($"__set_{index}_{property.Name}", property);
                    sb.Append("static (obj, value) => ").Append(accessor).Append("((").Append(declaring)
                        .AppendLine(")obj, value!),");
                    break;
                default:
                    sb.AppendLine("null,");
                    break;
            }

            sb.Append("            IgnoreCondition = ").Append(property.IgnoreCondition ?? "null").AppendLine(",");
            sb.Append("            HasJsonInclude = ").Append(property.HasJsonInclude ? "true" : "false").AppendLine(",");
            sb.AppendLine("            IsExtensionData = false,");
            sb.Append("            NumberHandling = ").Append(property.NumberHandling ?? "null").AppendLine(",");
            sb.Append("            PropertyName = \"").Append(property.Name).AppendLine("\",");
            sb.Append("            JsonPropertyName = ")
                .Append(property.JsonName is null
                    ? "null"
                    : Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(property.JsonName, true))
                .AppendLine(",");
            sb.Append("            AttributeProviderFactory = static () => typeof(").Append(declaring).Append(").GetProperty(\"")
                .Append(property.Name).Append("\", InstanceMemberBindingFlags, null, typeof(").Append(propertyType)
                .AppendLine("), global::System.Array.Empty<global::System.Type>(), null),");
            sb.AppendLine("        };");
            sb.AppendLine();
            sb.Append("        properties[").Append(i).Append("] = ").Append(Services).Append("CreatePropertyInfo<")
                .Append(propertyType).Append(">(options, info").Append(i).AppendLine(");");
            if (property.Required)
                sb.Append("        properties[").Append(i).AppendLine("].IsRequired = true;");
            if (property.Order is { } order)
                sb.Append("        properties[").Append(i).Append("].Order = ").Append(order).AppendLine(";");
            if (!property.GetNullable)
                sb.Append("        properties[").Append(i).AppendLine("].IsGetNullable = false;");
            if (!property.SetNullable)
                sb.Append("        properties[").Append(i).AppendLine("].IsSetNullable = false;");
        }

        sb.AppendLine();
        sb.AppendLine("        return properties;");
        sb.AppendLine("    }");

        var constructor = data.Constructor;
        if (constructor is null || constructor.Parameters.Length == 0 && data.MemberInitializers.Count == 0)
            return;

        sb.AppendLine();
        sb.Append("    private static ").Append(Metadata).Append("JsonParameterInfoValues[] CtorParams_").Append(index)
            .Append("() => new ").Append(Metadata).AppendLine("JsonParameterInfoValues[]");
        sb.AppendLine("    {");
        var position = 0;
        foreach (var parameter in constructor.Parameters) {
            sb.AppendLine("        new()");
            sb.AppendLine("        {");
            sb.Append("            Name = ").Append(Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(parameter.Name, true))
                .AppendLine(",");
            sb.Append("            ParameterType = typeof(").Append(Fqn(parameter.Type)).AppendLine("),");
            sb.Append("            Position = ").Append(position++).AppendLine(",");
            sb.Append("            HasDefaultValue = ").Append(parameter.HasExplicitDefaultValue ? "true" : "false").AppendLine(",");
            sb.Append("            DefaultValue = ").Append(JsonMetadataPlanner.DefaultLiteral(parameter)).AppendLine(",");
            sb.Append("            IsNullable = ")
                .Append(JsonMetadataPlanner.IsParameterNullable(parameter)
                    ? "true"
                    : "false").AppendLine(",");
            sb.AppendLine("        },");
        }

        foreach (var member in data.MemberInitializers) {
            sb.AppendLine("        new()");
            sb.AppendLine("        {");
            sb.Append("            Name = \"").Append(member.Name).AppendLine("\",");
            sb.Append("            ParameterType = typeof(").Append(Fqn(member.Property.Type)).AppendLine("),");
            sb.Append("            Position = ").Append(position++).AppendLine(",");
            var memberType = member.Property.Type;
            var nullable = memberType.IsValueType
                ? memberType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
                : member.SetNullable;
            sb.Append("            IsNullable = ").Append(nullable ? "true" : "false").AppendLine(",");
            sb.AppendLine("            IsMemberInitializer = true,");
            sb.AppendLine("        },");
        }

        sb.AppendLine("    };");
    }
}
