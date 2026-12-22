using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Writes the typed surface of the classes with <c>[DurableObject]</c> (spec 0074, FR-001 to FR-006, FR-015): per class an
/// interface <c>I{Class}</c> with its public methods except <c>OnAlarmAsync</c>, an internal handle that passes each call
/// to <c>IDurableObjectCalls.CallAsync</c> with a static lambda that calls the method on the instance the runtime created,
/// and a <c>DurableObjectDescriptor&lt;TKey, TState&gt;</c> that creates the instance with the caller's services, reads
/// the state's JSON metadata from the canonical options and lists the methods with their <c>[ReadsOnly]</c>. The
/// descriptors are content of the class's module, with the use of the capability <c>DurableObjects</c>, so an object
/// exists only while its module is switched on, and a host without <c>Elarion.DurableObjects</c> is refused at start.
/// </summary>
/// <remarks>
/// A class the build cannot make an object of is <c>ELDUR001</c> (also a missing, invalid or repeated name, and a key that
/// is not a string, a <see cref="Guid"/> or an integral type), a public method that cannot be called through the interface
/// <c>ELDUR002</c>, and a field or property that can change after construction the warning <c>ELDUR003</c>. What a method
/// body does (<c>ELDUR004</c>, <c>ELDUR005</c>) is <see cref="DurableObjectMethodAnalyzer"/>'s.
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class DurableObjectRegistrationGenerator : IIncrementalGenerator {
    internal const string DurableObjectAttributeMetadataName = "Elarion.Abstractions.DurableObjects.DurableObjectAttribute";
    internal const string ContextMetadataName = "Elarion.Abstractions.DurableObjects.IDurableObjectContext`2";
    internal const string AlarmMetadataName = "Elarion.Abstractions.DurableObjects.IDurableAlarm";
    internal const string ReadsOnlyMetadataName = "Elarion.Abstractions.DurableObjects.ReadsOnlyAttribute";
    internal const string AlarmMethodName = "OnAlarmAsync";

    // What an object's name is followed by in the name of its alarm's job, as DurableObjectCatalog.AlarmJobName.
    internal const string AlarmSuffix = ".alarm";

    // The longest name of a job, as the store keeps it.
    private const int MaxJobNameLength = 128;

    private const string Abstractions = "global::Elarion.Abstractions.DurableObjects";
    private const string CancellationTokenFqn = "global::System.Threading.CancellationToken";

    // Signatures keep their nullable annotations: a method answering Result<Shape?> gets an interface method of Shape?.
    private static readonly SymbolDisplayFormat TypeFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    internal static readonly DiagnosticDescriptor InvalidDurableObject = new(
        "ELDUR001",
        "[DurableObject] cannot be used",
        "Durable object '{0}' cannot be used: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor InvalidMethod = new(
        "ELDUR002",
        "A durable object's method cannot be called through its interface",
        "Method '{0}' of durable object '{1}' cannot be called through its interface: {2}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor MutableMember = new(
        "ELDUR003",
        "A durable object keeps nothing in its fields",
        "{0} '{1}' of durable object '{2}' can change after construction, but an object keeps nothing in its fields: each "
        + "call creates the instance anew. Keep what the object remembers in its state (IDurableObjectContext.State), and "
        + "make the member readonly or init-only.",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    // How the constructor gets a parameter: the call's context, the caller's service provider, or a service from it.
    private enum ArgumentKind {
        Context,
        Services,
        Required,
        Optional
    }

    private sealed record ConstructorArgument(ArgumentKind Kind, string TypeFqn);

    private sealed record ParameterInfo(string Name, string TypeFqn, bool IsCancellationToken, string? Default);

    // A public method: its answer is a Result (Answer null) or a Result<T>; IsTask when it returns a Task.
    private sealed record MethodInfo(
        string Name,
        bool ReadsOnly,
        bool IsTask,
        string ResultFqn,
        EquatableArray<ParameterInfo> Parameters);

    // A class as the generator emits it; Location is where a diagnostic of the whole set points.
    private sealed record ObjectInfo(
        string Name,
        string Namespace,
        string ClassName,
        string TypeFqn,
        bool IsPublic,
        string KeyFqn,
        string StateFqn,
        bool HasAlarm,
        EquatableArray<ConstructorArgument> Constructor,
        EquatableArray<MethodInfo> Methods,
        string HintName,
        LocationInfo Location) {
        public string InterfaceName => "I" + ClassName;

        public string HandleName => ClassName + "DurableObjectHandle";
    }

    // A discovered class: an emission model, or null when it was refused, and its diagnostics.
    private sealed record ObjectResult(ObjectInfo? Object, EquatableArray<DiagnosticInfo> Diagnostics);

    private static class TrackingNames {
        public const string Objects = "DurableObjects";
        public const string Combined = "DurableObjectsCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var results = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                DurableObjectAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (ctx, ct) => CreateResult(ctx, ct))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Objects);

        var modules = ModuleProviders.CollectModules(context);
        var enabled = ModuleProviders.GenerationEnabled(context);
        var combined = results.Combine(modules).Combine(enabled).WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var ((results, modules), enabled) = source;
            if (!enabled) return;

            var objects = new List<ObjectInfo>();
            foreach (var result in results) {
                foreach (var diagnostic in result.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                if (result.Object is not null)
                    objects.Add(result.Object);
            }

            Emit(spc, modules, Distinct(spc, objects));
        });
    }

    private static ObjectResult? CreateResult(GeneratorAttributeSyntaxContext ctx, CancellationToken ct) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0) return null;

        var compilation = ctx.SemanticModel.Compilation;
        var contextType = compilation.GetTypeByMetadataName(ContextMetadataName);
        if (contextType is null) return null;

        var display = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty);
        var location = (ctx.TargetNode as TypeDeclarationSyntax)?.Identifier.GetLocation();
        var attribute = ctx.Attributes[0];
        var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        var diagnostics = new List<DiagnosticInfo>();

        var problem = NameProblem(name) ?? TypeProblem(type);
        ITypeSymbol? key = null, state = null;
        var constructor = new List<ConstructorArgument>();
        if (problem is null)
            problem = ConstructorProblem(type, contextType, constructor, out key, out state);
        if (problem is not null) {
            diagnostics.Add(DiagnosticInfo.Create(InvalidDurableObject, location, display, problem));
            return new ObjectResult(null, diagnostics.ToEquatableArray());
        }

        var alarm = compilation.GetTypeByMetadataName(AlarmMetadataName);
        var hasAlarm = alarm is not null && type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, alarm));
        var methods = Methods(type, display, compilation, alarm, diagnostics, ct);
        MutableMembers(type, display, diagnostics);

        if (diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error))
            return new ObjectResult(null, diagnostics.ToEquatableArray());

        var info = new ObjectInfo(
            name!,
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
            type.Name,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            type.DeclaredAccessibility == Accessibility.Public,
            key!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            state!.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            hasAlarm,
            constructor.ToEquatableArray(),
            methods.ToEquatableArray(),
            HintName(type),
            LocationInfo.From(location));
        return new ObjectResult(info, diagnostics.ToEquatableArray());
    }

    // Why the name cannot be an object's stored name, or null when it can: the rules of a job's name, since the alarm's job
    // is named after it, with room for ".alarm" behind it, so a class can implement IDurableAlarm later without a new name.
    private static string? NameProblem(string? name) {
        if (HandlerRegistrationGenerator.JobNameProblem(name) is { } problem)
            return $"the name '{name}' cannot be used: {problem}";

        return name!.Length + AlarmSuffix.Length > MaxJobNameLength
            ? $"the name '{name}' is longer than {MaxJobNameLength - AlarmSuffix.Length} characters; the job of its alarm is "
              + $"named '{name}{AlarmSuffix}', at most {MaxJobNameLength} characters"
            : null;
    }

    // Why the runtime could not make an instance of the class for every call, or null when it can (FR-001).
    private static string? TypeProblem(INamedTypeSymbol type) {
        if (type.TypeKind != TypeKind.Class)
            return "it is not a class";

        if (type.ContainingType is not null)
            return $"it is nested in '{type.ContainingType.Name}'; declare it at the top level of a namespace, where the "
                   + "build writes its interface beside it";

        if (type.TypeParameters.Length > 0)
            return "it is generic; the store keeps the objects of one class under one name";

        if (type.IsAbstract || type.IsStatic)
            return "it is abstract or static; the runtime creates an instance of the class for every call";

        return null;
    }

    // The one public constructor and its context: the key and state types, and how each parameter is filled. Answers why
    // the constructor cannot be used, or null.
    private static string? ConstructorProblem(INamedTypeSymbol type, INamedTypeSymbol contextType,
        List<ConstructorArgument> arguments, out ITypeSymbol? key, out ITypeSymbol? state) {
        key = state = null;
        var constructors = type.InstanceConstructors
            .Where(static constructor => constructor.DeclaredAccessibility == Accessibility.Public
                                         && !IsRecordCopyConstructor(constructor))
            .ToList();
        if (constructors.Count != 1)
            return $"it has {constructors.Count} public constructors; the runtime creates it with its one public "
                   + "constructor, which takes an IDurableObjectContext<TKey, TState> and the services it needs";

        var contexts = 0;
        foreach (var parameter in constructors[0].Parameters) {
            if (parameter.Type is INamedTypeSymbol named
                && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, contextType)) {
                contexts++;
                key = named.TypeArguments[0];
                state = named.TypeArguments[1];
                arguments.Add(new ConstructorArgument(ArgumentKind.Context, string.Empty));
            } else if (parameter.RefKind != RefKind.None) {
                return $"its constructor takes '{parameter.Name}' by reference; it takes the services the object needs";
            } else if (parameter.Type.ToDisplayString() == "System.IServiceProvider") {
                arguments.Add(new ConstructorArgument(ArgumentKind.Services, string.Empty));
            } else {
                // A service with the default null is optional, as the container treats it; any other is required.
                var kind = parameter is { HasExplicitDefaultValue: true, ExplicitDefaultValue: null, Type.IsReferenceType: true }
                    ? ArgumentKind.Optional
                    : ArgumentKind.Required;
                arguments.Add(new ConstructorArgument(kind,
                    parameter.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                        .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
            }
        }

        if (contexts != 1)
            return contexts == 0
                ? "its constructor takes no IDurableObjectContext<TKey, TState>; the context gives the object its key and "
                  + "state, and its types name them"
                : "its constructor takes more than one IDurableObjectContext<TKey, TState>; an object has one key and one state";

        if (KeyProblem(key!) is { } keyProblem)
            return keyProblem;

        return state is ITypeParameterSymbol ? "its state is a type parameter; the store keeps the state of one type" : null;
    }

    // FR-005: a string, a Guid or an integral value, as the store formats it (DurableObjectKeys).
    private static string? KeyProblem(ITypeSymbol key) {
        var allowed = key.SpecialType is SpecialType.System_String or SpecialType.System_Int64 or SpecialType.System_Int32
                          or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_SByte
                          or SpecialType.System_UInt64 or SpecialType.System_UInt32 or SpecialType.System_UInt16
                      || key.ToDisplayString() == "System.Guid";
        return allowed
            ? null
            : $"its key '{key.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' is not a string, a Guid or an "
              + "integral type; the store keeps the key as text and finds the object by it";
    }

    private static bool IsRecordCopyConstructor(IMethodSymbol constructor) {
        return constructor.ContainingType.IsRecord && constructor.Parameters.Length == 1
               && SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, constructor.ContainingType);
    }

    // The public instance methods the interface carries, in declaration order (FR-003, FR-004): each refused one adds its
    // ELDUR002.
    private static List<MethodInfo> Methods(INamedTypeSymbol type, string display, Compilation compilation,
        INamedTypeSymbol? alarm, List<DiagnosticInfo> diagnostics, CancellationToken ct) {
        var token = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
        var task = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
        var valueTask = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");
        var result = compilation.GetTypeByMetadataName("Elarion.Abstractions.Result");
        var resultOf = compilation.GetTypeByMetadataName("Elarion.Abstractions.Result`1");
        var readsOnly = compilation.GetTypeByMetadataName(ReadsOnlyMetadataName);
        var onAlarm = alarm?.GetMembers(AlarmMethodName).FirstOrDefault();
        var alarmImplementation = onAlarm is null ? null : type.FindImplementationForInterfaceMember(onAlarm);

        var methods = new List<MethodInfo>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in type.GetMembers()) {
            ct.ThrowIfCancellationRequested();
            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false, IsImplicitlyDeclared: false } method
                || method.DeclaredAccessibility != Accessibility.Public || method.IsOverride)
                continue;

            // The alarm's method is the runtime's to call (FR-024), and no caller's.
            if (SymbolEqualityComparer.Default.Equals(method, alarmImplementation)) continue;

            var location = method.Locations.FirstOrDefault();
            string? problem = null;
            if (!names.Add(method.Name))
                problem = $"it overloads another public method '{method.Name}'; a call is traced and counted by the method's "
                          + "name, so give each method a name of its own";
            else if (method.IsGenericMethod)
                problem = "it is generic; a call passes values of the types the interface names";

            // ValueTask<Result>, ValueTask<Result<T>>, Task<Result> or Task<Result<T>>: whether the call takes effect is what
            // its result says (FR-009).
            var returned = method.ReturnType as INamedTypeSymbol;
            var isTask = returned is not null && SymbolEqualityComparer.Default.Equals(returned.OriginalDefinition, task);
            var isValueTask = returned is not null && SymbolEqualityComparer.Default.Equals(returned.OriginalDefinition, valueTask);
            var answer = isTask || isValueTask ? returned!.TypeArguments[0] as INamedTypeSymbol : null;
            var isResult = answer is not null
                           && (SymbolEqualityComparer.Default.Equals(answer, result)
                               || SymbolEqualityComparer.Default.Equals(answer.OriginalDefinition, resultOf));
            if (problem is null && !isResult)
                problem = "it does not return ValueTask<Result>, ValueTask<Result<T>>, Task<Result> or Task<Result<T>>; a "
                          + "call takes effect as a whole or not at all, as its result says";

            if (problem is null && answer!.TypeArguments.Length == 1 && ValueProblem(answer.TypeArguments[0], token) is { } answerProblem)
                problem = $"its answer {answerProblem}";

            var parameters = new List<ParameterInfo>();
            var tokens = 0;
            foreach (var parameter in method.Parameters) {
                if (problem is not null) break;

                if (parameter.RefKind != RefKind.None) {
                    problem = $"its parameter '{parameter.Name}' is passed by reference; a call passes values";
                    break;
                }

                var isToken = token is not null && SymbolEqualityComparer.Default.Equals(parameter.Type, token);
                if (isToken && ++tokens > 1) {
                    problem = "it takes more than one CancellationToken";
                    break;
                }

                if (!isToken && ValueProblem(parameter.Type, token) is { } parameterProblem) {
                    problem = $"its parameter '{parameter.Name}' {parameterProblem}";
                    break;
                }

                parameters.Add(new ParameterInfo(
                    parameter.Name,
                    parameter.Type.ToDisplayString(TypeFormat),
                    isToken,
                    DefaultOf(parameter)));
            }

            if (problem is not null) {
                diagnostics.Add(DiagnosticInfo.Create(InvalidMethod, location, method.Name, display, problem));
                continue;
            }

            methods.Add(new MethodInfo(
                method.Name,
                readsOnly is not null && method.GetAttributes()
                    .Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, readsOnly)),
                isTask,
                answer!.ToDisplayString(TypeFormat),
                parameters.ToEquatableArray()));
        }

        return methods;
    }

    // The default value of a parameter as the interface repeats it, or null without one: `default` for a struct's.
    private static string? DefaultOf(IParameterSymbol parameter) {
        if (!parameter.HasExplicitDefaultValue) return null;

        if (parameter.ExplicitDefaultValue is null && parameter.Type.IsValueType
                                                   && parameter.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
            return "default";

        return JsonMetadataPlanner.DefaultLiteral(parameter) ?? "default";
    }

    // Why a value of the type cannot cross a module's contract (FR-004), or null when it can: an object's code runs as its
    // own module's (FR-015), so a call passes data, never code, a stream or a service of the caller's.
    private static string? ValueProblem(ITypeSymbol type, INamedTypeSymbol? token) {
        switch (type) {
            case IArrayTypeSymbol array:
                return ValueProblem(array.ElementType, token);
            case IPointerTypeSymbol or IFunctionPointerTypeSymbol:
                return "is a pointer; a call passes values";
            case ITypeParameterSymbol:
                return "is of a type parameter; a call passes values of the types the interface names";
            case IDynamicTypeSymbol:
                return "is dynamic; a call passes values of the types the interface names";
        }

        var shown = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        if (type.IsRefLikeType)
            return $"is the ref struct '{shown}', which cannot be held while the call waits for the object";

        if (type.SpecialType == SpecialType.System_Object)
            return "is an object, which says nothing of what crosses; name the type of the value";

        if (type.TypeKind == TypeKind.Delegate)
            return $"is the delegate '{shown}', code rather than a value; the object's code runs as its own module's, and a "
                   + "call passes values across the module's contract";

        if (token is not null && SymbolEqualityComparer.Default.Equals(type, token))
            return "is a CancellationToken; a call's token is its own parameter, not part of a value";

        switch (type.OriginalDefinition.ToDisplayString()) {
            case "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task<TResult>"
                or "System.Threading.Tasks.ValueTask" or "System.Threading.Tasks.ValueTask<TResult>":
                return $"is the task '{shown}'; a call passes values, not work that is still running";
            case "System.Collections.Generic.IAsyncEnumerable<T>" or "System.IO.Stream":
                return $"is the stream '{shown}'; an object's method takes and answers values, and has no streaming methods";
            case "System.IServiceProvider":
                return "is a service provider; the object takes the services it needs in its constructor";
            case "Elarion.Abstractions.DurableObjects.IDurableObjectContext<TKey, TState>":
                return "is an object's context, which belongs to the call that it was made for";
        }

        if (type is INamedTypeSymbol { IsGenericType: true } generic)
            foreach (var argument in generic.TypeArguments)
                if (ValueProblem(argument, token) is { } inner)
                    return $"has a type argument that {inner}";

        return null;
    }

    // FR-006: a field or property that can change after construction keeps nothing between calls.
    private static void MutableMembers(INamedTypeSymbol type, string display, List<DiagnosticInfo> diagnostics) {
        foreach (var member in type.GetMembers()) {
            if (member.IsImplicitlyDeclared) continue;

            var kind = member switch {
                IFieldSymbol { IsConst: false, IsReadOnly: false, AssociatedSymbol: null } => "Field",
                IPropertySymbol { SetMethod: { IsInitOnly: false } } => "Property",
                _ => null
            };
            if (kind is not null)
                diagnostics.Add(DiagnosticInfo.Create(MutableMember, member.Locations.FirstOrDefault(), kind, member.Name,
                    display));
        }
    }

    // Two classes of one compilation with one name (ELDUR001): both are left out of the registration.
    private static List<ObjectInfo> Distinct(SourceProductionContext spc, List<ObjectInfo> objects) {
        var owners = new Dictionary<string, ObjectInfo>(StringComparer.Ordinal);
        var refused = new HashSet<ObjectInfo>();
        foreach (var info in objects.OrderBy(static o => o.TypeFqn, StringComparer.Ordinal)) {
            if (!owners.TryGetValue(info.Name, out var other)) {
                owners[info.Name] = info;
                continue;
            }

            foreach (var (one, another) in new[] { (info, other), (other, info) })
                spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidDurableObject, one.Location, Display(one),
                    $"its name '{one.Name}' is also the name of '{Display(another)}'; the name is what the store keeps with "
                    + "each object, so give each class its own").ToDiagnostic());
            refused.Add(info);
            refused.Add(other);
        }

        return [.. objects.Where(o => !refused.Contains(o))];
    }

    private static void Emit(SourceProductionContext spc, IReadOnlyList<ModuleScanner.Module> modules,
        IReadOnlyList<ObjectInfo> objects) {
        var byModule = new Dictionary<ModuleScanner.Module, List<ObjectInfo>>();
        foreach (var info in objects.OrderBy(static o => o.HintName, StringComparer.Ordinal)) {
            // An object is module content (FR-015): its code runs as its module's, and outside every module no
            // registration would ever add it.
            if (ModuleScanner.FindBest(info.Namespace, modules) is not { } module) {
                spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidDurableObject, info.Location, Display(info),
                    "its namespace is under no [AppModule]; an object is registered with its module, behind the module's "
                    + "switch, and its code runs as the module's, so move it into a module's namespace").ToDiagnostic());
                continue;
            }

            spc.AddSource($"{info.HintName}.DurableObject.g.cs",
                SourceText.From(ObjectSource(info, module), Encoding.UTF8));
            if (!byModule.TryGetValue(module, out var list)) {
                list = [];
                byModule[module] = list;
            }

            list.Add(info);
        }

        foreach (var pair in byModule.OrderBy(static pair => pair.Key.Name, StringComparer.Ordinal)) {
            var module = pair.Key;
            var className = $"{module.Name}DurableObjectExtensions";
            var methodName = $"Add{module.Name}DurableObjects";
            var ordered = pair.Value.OrderBy(static o => o.Name, StringComparer.Ordinal).ToList();
            spc.AddSource($"{className}.g.cs",
                SourceText.From(Registration(module, className, methodName, ordered), Encoding.UTF8));

            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.AddDurableObjectsMethod, "DurableObjects", $"{prefix}{className}.{methodName}(services);");
        }
    }

    // The interface, the handle and the descriptor of one class, in the class's namespace.
    private static string ObjectSource(ObjectInfo info, ModuleScanner.Module module) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.DurableObjectRegistrationGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        if (info.Namespace.Length > 0) {
            sb.AppendLine($"namespace {info.Namespace};");
            sb.AppendLine();
        }

        var plain = Display(info);
        sb.AppendLine("/// <summary>");
        sb.AppendLine($"/// The calls of the durable object <see cref=\"{info.TypeFqn}\"/>, stored as <c>{Xml(info.Name)}</c>: each runs");
        sb.AppendLine("/// one at a time across all nodes as a transaction of the object's state. <c>IDurableObjects.Get</c> answers it.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine($"{(info.IsPublic ? "public" : "internal")} interface {info.InterfaceName}");
        sb.AppendLine("{");
        for (var i = 0; i < info.Methods.Count; i++) {
            var method = info.Methods[i];
            if (i > 0) sb.AppendLine();
            sb.AppendLine($"    /// <summary>Calls <see cref=\"{info.TypeFqn}.{method.Name}\"/> as a call of the object.</summary>");
            sb.AppendLine($"    {ReturnType(method)} {method.Name}({ParameterList(method)});");
        }

        sb.AppendLine("}");
        sb.AppendLine();

        var descriptor = $"{Abstractions}.DurableObjectDescriptor<{info.KeyFqn}, {info.StateFqn}>";
        sb.AppendLine($"/// <summary>The handle of a <see cref=\"{info.TypeFqn}\"/> and its descriptor.</summary>");
        sb.AppendLine($"internal sealed class {info.HandleName} : {info.InterfaceName}");
        sb.AppendLine("{");
        foreach (var method in info.Methods)
            sb.AppendLine(
                $"    private static readonly {Abstractions}.DurableObjectMethod {FieldName(method)} = new({SourceLiterals.String(method.Name)}){(method.ReadsOnly ? " { ReadsOnly = true }" : string.Empty)};");
        if (info.Methods.Count > 0) sb.AppendLine();

        sb.AppendLine($"    public static readonly {descriptor} Descriptor = new()");
        sb.AppendLine("    {");
        sb.AppendLine($"        Name = {SourceLiterals.String(info.Name)},");
        sb.AppendLine($"        Module = {SourceLiterals.String(module.Name)},");
        sb.AppendLine($"        ObjectType = typeof({info.TypeFqn}),");
        sb.AppendLine($"        InterfaceType = typeof({Qualified(info, info.InterfaceName)}),");
        sb.AppendLine($"        HasAlarm = {(info.HasAlarm ? "true" : "false")},");
        sb.AppendLine(info.Methods.Count == 0
            ? $"        Methods = global::System.Array.Empty<{Abstractions}.DurableObjectMethod>(),"
            : $"        Methods = new {Abstractions}.DurableObjectMethod[] {{ {string.Join(", ", info.Methods.Select(FieldName))} }},");
        sb.AppendLine($"        Create = static (services, context) => new {info.TypeFqn}({string.Join(", ", info.Constructor.Select(Argument))}),");
        sb.AppendLine(
            $"        StateJson = static options => (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{info.StateFqn}>)options.GetTypeInfo(typeof({info.StateFqn})),");
        sb.AppendLine($"        CreateHandle = static (calls, key) => new {Qualified(info, info.HandleName)}(calls, key)");
        sb.AppendLine("    };");
        sb.AppendLine();
        sb.AppendLine($"    private readonly {Abstractions}.IDurableObjectCalls _calls;");
        sb.AppendLine($"    private readonly {info.KeyFqn} _key;");
        sb.AppendLine();
        sb.AppendLine($"    public {info.HandleName}({Abstractions}.IDurableObjectCalls calls, {info.KeyFqn} key)");
        sb.AppendLine("    {");
        sb.AppendLine("        _calls = calls;");
        sb.AppendLine("        _key = key;");
        sb.AppendLine("    }");
        foreach (var method in info.Methods) {
            sb.AppendLine();
            AppendHandleMethod(sb, info, method);
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    // A handle method: the arguments as one value (none, the one, or a tuple), and a static lambda that calls the method on
    // the instance with the call's token; a Task is wrapped in a ValueTask for the runtime and unwrapped for the caller.
    private static void AppendHandleMethod(StringBuilder sb, ObjectInfo info, MethodInfo method) {
        var values = method.Parameters.Where(static p => !p.IsCancellationToken).ToList();
        var args = values.Count switch {
            0 => "default(global::System.ValueTuple)",
            1 => values[0].Name,
            _ => "(" + string.Join(", ", values.Select(static p => p.Name)) + ")"
        };
        var index = 0;
        var call = string.Join(", ", method.Parameters.Select(p => p.IsCancellationToken
            ? "token"
            : values.Count == 1 ? "args" : $"args.Item{++index}"));
        var invoke = $"(({info.TypeFqn})instance).{method.Name}({call})";
        if (method.IsTask)
            invoke = $"new global::System.Threading.Tasks.ValueTask<{method.ResultFqn}>({invoke})";
        var token = TokenName(method);
        var body = $"_calls.CallAsync(Descriptor, {FieldName(method)}, _key, {args}, static (instance, args, token) => {invoke}, {token})";
        if (method.IsTask) body += ".AsTask()";

        sb.AppendLine($"    public {ReturnType(method)} {method.Name}({ParameterList(method)})");
        sb.AppendLine("    {");
        sb.AppendLine($"        return {body};");
        sb.AppendLine("    }");
    }

    private static string Registration(ModuleScanner.Module module, string className, string methodName,
        IReadOnlyList<ObjectInfo> objects) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.DurableObjectRegistrationGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        if (module.Namespace.Length > 0) {
            sb.AppendLine($"namespace {module.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine(
            $"    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection {methodName}(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        sb.AppendLine("    {");
        foreach (var info in objects) {
            sb.AppendLine(
                $"        services.AddSingleton<{Abstractions}.DurableObjectDescriptor>({Qualified(info, info.HandleName)}.Descriptor);");
            // The start check names the class when no IDurableObjects is registered (spec 0074, FR-028).
            sb.AppendLine(
                "        services.AddSingleton(new global::Elarion.Abstractions.Hosting.ElarionCapabilityUse { "
                + "Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.DurableObjects, "
                + $"Module = {SourceLiterals.String(module.Name)}, "
                + $"Handler = {SourceLiterals.String(info.ClassName)} }});");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string Argument(ConstructorArgument argument) {
        const string provider = "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions";
        return argument.Kind switch {
            ArgumentKind.Context => "context",
            ArgumentKind.Services => "services",
            ArgumentKind.Optional => $"({argument.TypeFqn}?)services.GetService(typeof({argument.TypeFqn}))",
            _ => $"{provider}.GetRequiredService<{argument.TypeFqn}>(services)"
        };
    }

    private static string ReturnType(MethodInfo method) {
        return method.IsTask
            ? $"global::System.Threading.Tasks.Task<{method.ResultFqn}>"
            : $"global::System.Threading.Tasks.ValueTask<{method.ResultFqn}>";
    }

    // The interface mirrors the method; one without a token gets a trailing one, which bounds the wait for the object.
    private static string ParameterList(MethodInfo method) {
        var parts = method.Parameters
            .Select(static p => $"{p.TypeFqn} {Identifier(p.Name)}{(p.Default is null ? string.Empty : " = " + p.Default)}")
            .ToList();
        if (!method.Parameters.Any(static p => p.IsCancellationToken))
            parts.Add($"{CancellationTokenFqn} {TokenName(method)} = default");
        return string.Join(", ", parts);
    }

    private static string TokenName(MethodInfo method) {
        foreach (var parameter in method.Parameters)
            if (parameter.IsCancellationToken)
                return Identifier(parameter.Name);

        return method.Parameters.Any(static p => p.Name == "cancellationToken") ? "elarionCancellationToken" : "cancellationToken";
    }

    private static string FieldName(MethodInfo method) {
        return method.Name + "Method";
    }

    private static string Identifier(string name) {
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }

    private static string Qualified(ObjectInfo info, string name) {
        return info.Namespace.Length > 0 ? $"global::{info.Namespace}.{name}" : $"global::{name}";
    }

    private static string Display(ObjectInfo info) {
        return info.TypeFqn.Replace("global::", string.Empty);
    }

    private static string Xml(string text) {
        return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    private static string HintName(INamedTypeSymbol type) {
        var display = type.ToDisplayString();
        var sb = new StringBuilder(display.Length);
        foreach (var ch in display) sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        return sb.ToString();
    }
}
