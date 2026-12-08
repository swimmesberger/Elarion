using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Which contract types Elarion's generator writes JSON metadata for, and how (ADR-0149, stage two). Shared by
/// <see cref="ModuleDefaultServicesGenerator"/>, which emits the metadata, and <see cref="JsonContextCoverageAnalyzer"/>,
/// which counts a type it describes as covered, so the two cannot disagree.
/// </summary>
/// <remarks>
/// <para>
/// The roots of a module are the types the framework serializes for it: the request and response of each handler
/// (<c>Result&lt;T&gt;</c> unwrapped), the request and item of each stream handler, every
/// <c>IIntegrationEvent</c> and <c>IClientEvent</c> it declares, the state behind each <c>IActorState&lt;T&gt;</c> an
/// actor of it takes, and each <c>[SqlJson]</c> property of its <c>[SqlRecord]</c> types.
/// </para>
/// <para>
/// A root is described when every type it reaches is: the shapes System.Text.Json's own generator describes the same
/// way, through the same <c>JsonMetadataServices</c> calls. A root that reaches a shape outside that set is not
/// described at all, and stays a hand-written context's to list; <see cref="Describe"/> says why.
/// </para>
/// </remarks>
internal sealed class JsonMetadataPlanner {
    public const string JsonMetadataServices = "System.Text.Json.Serialization.Metadata.JsonMetadataServices";

    private const string StjNamespace = "System.Text.Json.Serialization";

    private readonly Compilation _compilation;
    private readonly INamedTypeSymbol? _handler2;
    private readonly INamedTypeSymbol? _streamHandler2;
    private readonly INamedTypeSymbol? _result1;
    private readonly INamedTypeSymbol? _unit;
    private readonly INamedTypeSymbol? _integrationEvent;
    private readonly INamedTypeSymbol? _clientEvent;
    private readonly INamedTypeSymbol? _actorState1;
    private readonly INamedTypeSymbol? _sqlRecord;
    private readonly INamedTypeSymbol? _sqlJson;
    private readonly INamedTypeSymbol? _handlerAttribute;
    private readonly INamedTypeSymbol? _converter;
    private readonly bool _hasUnsafeAccessor;
    private readonly Dictionary<ITypeSymbol, TypeShape> _shapes = new(SymbolEqualityComparer.Default);

    private JsonMetadataPlanner(Compilation compilation) {
        _compilation = compilation;
        _handler2 = compilation.GetTypeByMetadataName("Elarion.Abstractions.IHandler`2");
        _streamHandler2 = compilation.GetTypeByMetadataName("Elarion.Abstractions.IStreamHandler`2");
        _result1 = compilation.GetTypeByMetadataName("Elarion.Abstractions.Result`1");
        _unit = compilation.GetTypeByMetadataName("Elarion.Abstractions.Unit");
        _integrationEvent = compilation.GetTypeByMetadataName("Elarion.Abstractions.Messaging.IIntegrationEvent");
        _clientEvent = compilation.GetTypeByMetadataName("Elarion.Abstractions.ClientEvents.IClientEvent");
        _actorState1 = compilation.GetTypeByMetadataName("Elarion.Actors.IActorState`1");
        _sqlRecord = compilation.GetTypeByMetadataName("Elarion.Sql.SqlRecordAttribute");
        _sqlJson = compilation.GetTypeByMetadataName("Elarion.Sql.SqlJsonAttribute");
        _handlerAttribute = compilation.GetTypeByMetadataName("Elarion.Abstractions.HandlerAttribute");
        _converter = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonConverter");
        _hasUnsafeAccessor =
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.UnsafeAccessorAttribute") is not null;
    }

    /// <summary>A planner for <paramref name="compilation"/>, or <see langword="null"/> when it does not reference
    /// System.Text.Json's metadata services (no metadata can be written).</summary>
    public static JsonMetadataPlanner? Create(Compilation compilation) {
        return compilation.GetTypeByMetadataName(JsonMetadataServices) is null
            ? null
            : new JsonMetadataPlanner(compilation);
    }

    /// <summary>A type the framework serializes, where it comes from, and whether the build checks it.</summary>
    /// <param name="Type">The root type.</param>
    /// <param name="Role">What it is to the site: request, response, item, event, actor state, stored JSON.</param>
    /// <param name="Site">The declaration a diagnostic about it is reported on.</param>
    /// <param name="Checked">Whether <c>ELRPC016</c> checks it: false for a handler dispatched in process only.</param>
    public sealed record Root(ITypeSymbol Type, string Role, ISymbol Site, bool Checked);

    /// <summary>The roots <paramref name="type"/> contributes to its module.</summary>
    public IEnumerable<Root> RootsOf(INamedTypeSymbol type) {
        if (type.IsGenericType && !type.IsUnboundGenericType && ContainsTypeParameter(type))
            yield break;

        if (type.TypeKind == TypeKind.Class && !type.IsAbstract) {
            var onTransport = IsOnATransport(type);
            foreach (var contract in type.AllInterfaces) {
                if (Is(contract.OriginalDefinition, _handler2)) {
                    yield return new Root(contract.TypeArguments[0], "request", type, onTransport);
                    if (UnwrapResponse(contract.TypeArguments[1]) is { } response)
                        yield return new Root(response, "response", type, onTransport);
                    // A declared error travels as the data of its AppError (ADR-0170).
                    if (ErrorUnionShape.TryRead(contract.TypeArguments[1], out _, out var cases))
                        foreach (var declared in cases)
                            if (!ErrorUnionShape.IsAppError(declared))
                                yield return new Root(declared, "declared error", type, onTransport);
                } else if (Is(contract.OriginalDefinition, _streamHandler2)) {
                    yield return new Root(contract.TypeArguments[0], "request", type, onTransport);
                    yield return new Root(contract.TypeArguments[1], "item", type, onTransport);
                }
            }

            foreach (var constructor in type.InstanceConstructors)
                foreach (var parameter in constructor.Parameters)
                    if (parameter.Type is INamedTypeSymbol { TypeArguments.Length: 1 } state
                        && Is(state.OriginalDefinition, _actorState1))
                        yield return new Root(state.TypeArguments[0], "actor state", type, true);
        }

        if (type.TypeKind is TypeKind.Class or TypeKind.Struct && !type.IsAbstract) {
            foreach (var contract in type.AllInterfaces)
                if (Is(contract, _integrationEvent) || Is(contract, _clientEvent)) {
                    yield return new Root(type, "event", type, true);
                    break;
                }
        }

        if (_sqlRecord is not null && _sqlJson is not null && HasAttribute(type, _sqlRecord))
            foreach (var member in type.GetMembers())
                if (member is IPropertySymbol { IsStatic: false } property && HasAttribute(property, _sqlJson))
                    yield return new Root(property.Type, "stored JSON", property, true);
    }

    private ITypeSymbol? UnwrapResponse(ITypeSymbol response) {
        if (response is INamedTypeSymbol { TypeArguments.Length: 1 } result && Is(result.OriginalDefinition, _result1))
            response = result.TypeArguments[0];
        else if (ErrorUnionShape.TryRead(response, out var value, out _))
            response = value;
        else if (response.ToDisplayString() == "Elarion.Abstractions.Result")
            return null;

        return Is(response, _unit) ? null : response;
    }

    private bool IsOnATransport(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes()) {
            if (!Is(attribute.AttributeClass, _handlerAttribute))
                continue;

            foreach (var argument in attribute.NamedArguments)
                if (argument.Key == "Transports" && argument.Value.Value is int transports)
                    return transports != 0;

            return true;
        }

        return false;
    }

    /// <summary>
    /// Collects <paramref name="root"/> and every type it reaches into <paramref name="closure"/> when all of them can
    /// be described, and returns <see langword="null"/>; otherwise leaves <paramref name="closure"/> unchanged and
    /// returns why not.
    /// </summary>
    public string? Describe(ITypeSymbol root, ISet<ITypeSymbol> closure) {
        var found = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<ITypeSymbol>();
        pending.Push(Normalize(root));
        while (pending.Count > 0) {
            var type = pending.Pop();
            if (closure.Contains(type) || !found.Add(type))
                continue;

            var shape = ShapeOf(type);
            if (shape.Reason is not null)
                return shape.Reason;

            foreach (var dependency in shape.Dependencies)
                pending.Push(Normalize(dependency));
        }

        foreach (var type in found)
            closure.Add(type);
        return null;
    }

    /// <summary>The shape of one type, without the types it reaches.</summary>
    public TypeShape ShapeOf(ITypeSymbol type) {
        type = Normalize(type);
        if (!_shapes.TryGetValue(type, out var shape)) {
            shape = Classify(type);
            _shapes[type] = shape;
        }

        return shape;
    }

    // Reference types are described once whatever their annotation; typeof() drops it anyway.
    private static ITypeSymbol Normalize(ITypeSymbol type) {
        return type.IsReferenceType ? type.WithNullableAnnotation(NullableAnnotation.NotAnnotated) : type;
    }

    private TypeShape Classify(ITypeSymbol type) {
        var display = type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
        if (type is ITypeParameterSymbol || ContainsTypeParameter(type))
            return TypeShape.Unsupported(type, $"'{display}' is open generic");

        if (type is IArrayTypeSymbol array) {
            if (array.Rank != 1)
                return TypeShape.Unsupported(type, $"'{display}' is a multidimensional array");
            if (array.ElementType.SpecialType == SpecialType.System_Byte)
                return TypeShape.Value(type, "ByteArrayConverter");
            return TypeShape.Collection(type, "CreateArrayInfo", null, array.ElementType, null);
        }

        if (type is not INamedTypeSymbol named)
            return TypeShape.Unsupported(type, $"'{display}' is not a class, struct or enum");

        if (named.IsRefLikeType)
            return TypeShape.Unsupported(type, $"'{display}' is a ref struct");

        if (!IsAccessible(named))
            return TypeShape.Unsupported(type, $"'{display}' is not accessible from the module's generated code");

        if (PrimitiveConverter(named) is { } converter)
            return TypeShape.Value(type, converter);

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return TypeShape.Nullable(type, named.TypeArguments[0]);

        if (ConverterAttribute(named) is { } typeConverter)
            return ConverterShape(named, typeConverter, display);

        if (named.TypeKind == TypeKind.Enum)
            return TypeShape.Enum(type);

        if (CollectionShape(named) is { } collection)
            return collection;

        if (IsSystemType(named))
            return TypeShape.Unsupported(
                type, $"'{display}' is a framework type Elarion's generator does not describe");

        return ObjectShape(named, display);
    }

    private TypeShape ConverterShape(INamedTypeSymbol type, INamedTypeSymbol converter, string display) {
        return IsCreatableConverter(converter)
            ? TypeShape.ForConverter(type, converter)
            : TypeShape.Unsupported(
                type, $"'{display}' names a converter without an accessible parameterless constructor");
    }

    private TypeShape ObjectShape(INamedTypeSymbol type, string display) {
        if (type.TypeKind == TypeKind.Struct)
            return TypeShape.Unsupported(type, $"'{display}' is a struct");
        if (type.TypeKind != TypeKind.Class)
            return TypeShape.Unsupported(type, $"'{display}' is an {type.TypeKind.ToString().ToLowerInvariant()}");
        if (type.IsGenericType)
            return TypeShape.Unsupported(type, $"'{display}' is generic");
        if (type.IsStatic)
            return TypeShape.Unsupported(type, $"'{display}' is static");

        var dependencies = new List<ITypeSymbol>();
        string? numberHandling = null;
        Polymorphism? polymorphism = null;
        foreach (var attribute in type.GetAttributes()) {
            var name = StjAttributeName(attribute);
            switch (name) {
                case null:
                    continue;
                case "JsonNumberHandlingAttribute":
                    numberHandling = EnumValue(attribute, 0, "JsonNumberHandling");
                    continue;
                case "JsonPolymorphicAttribute":
                    polymorphism ??= new Polymorphism();
                    foreach (var argument in attribute.NamedArguments)
                        polymorphism.Settings.Add(argument.Key switch {
                            "TypeDiscriminatorPropertyName" => (argument.Key, Literal(argument.Value)),
                            "IgnoreUnrecognizedTypeDiscriminators" => (argument.Key, Literal(argument.Value)),
                            "UnknownDerivedTypeHandling" =>
                                (argument.Key, EnumLiteral("JsonUnknownDerivedTypeHandling", argument.Value)),
                            _ => (argument.Key, string.Empty),
                        });
                    continue;
                case "JsonDerivedTypeAttribute":
                    polymorphism ??= new Polymorphism();
                    if (attribute.ConstructorArguments.Length == 0
                        || attribute.ConstructorArguments[0].Value is not ITypeSymbol derived)
                        return TypeShape.Unsupported(type, $"'{display}' has a [JsonDerivedType] without a type");
                    var discriminator = attribute.ConstructorArguments.Length > 1
                        ? Literal(attribute.ConstructorArguments[1])
                        : null;
                    polymorphism.Derived.Add((derived, discriminator));
                    dependencies.Add(derived);
                    continue;
                default:
                    return TypeShape.Unsupported(type, $"'{display}' has [{name.Substring(0, name.Length - 9)}]");
            }
        }

        if (polymorphism is not null)
            foreach (var setting in polymorphism.Settings)
                if (setting.Value.Length == 0)
                    return TypeShape.Unsupported(type, $"'{display}' sets {setting.Key} on [JsonPolymorphic]");

        if (type.IsAbstract && polymorphism is null)
            return TypeShape.Unsupported(type, $"'{display}' is abstract and declares no derived types");

        var properties = new List<PropertyShape>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType) {
            if (current.IsGenericType)
                return TypeShape.Unsupported(type, $"'{display}' derives from the generic '{current.Name}'");

            foreach (var member in current.GetMembers()) {
                if (member.IsStatic || member.IsImplicitlyDeclared && member is IFieldSymbol)
                    continue;

                if (member is IFieldSymbol field) {
                    if (field.DeclaredAccessibility == Accessibility.Public || HasStjAttribute(field, "JsonIncludeAttribute"))
                        return TypeShape.Unsupported(type, $"'{display}' has the field '{field.Name}'");
                    continue;
                }

                if (member is not IPropertySymbol { IsIndexer: false } property || !names.Add(property.Name))
                    continue;

                var include = HasStjAttribute(property, "JsonIncludeAttribute");

                // A type read from another assembly shows no non-public accessor, so what [JsonInclude] includes
                // cannot be seen.
                if (include && !current.Locations.Any(static l => l.IsInSource))
                    return TypeShape.Unsupported(
                        type, $"'{display}'.{property.Name} has [JsonInclude] and is declared in another assembly");

                if (property.DeclaredAccessibility != Accessibility.Public) {
                    if (include)
                        return TypeShape.Unsupported(type, $"'{display}' includes the non-public '{property.Name}'");
                    names.Remove(property.Name);
                    continue;
                }

                if (property.Name == "EqualityContract" && type.IsRecord)
                    continue;

                if (property.ReturnsByRef || property.ReturnsByRefReadonly || property.Type.IsRefLikeType)
                    return TypeShape.Unsupported(type, $"'{display}' has the ref property '{property.Name}'");

                var described = DescribeProperty(type, current, property, include, out var reason);
                if (described is null)
                    return TypeShape.Unsupported(type, $"'{display}'.{property.Name}: {reason}");

                properties.Add(described);
                if (described.Ignored is false && described.ConverterFqn is null)
                    dependencies.Add(property.Type);
            }
        }

        var shape = new ObjectShapeData(type, properties, numberHandling, polymorphism);
        if (!type.IsAbstract) {
            var reason = ChooseConstructor(type, shape);
            if (reason is not null)
                return TypeShape.Unsupported(type, $"'{display}': {reason}");
        }

        foreach (var property in properties)
            if (property.NeedsAccessor && !_hasUnsafeAccessor)
                return TypeShape.Unsupported(type, $"'{display}'.{property.Name} needs an UnsafeAccessor");

        return TypeShape.ForObject(type, shape, dependencies);
    }

    private PropertyShape? DescribeProperty(
        INamedTypeSymbol type, INamedTypeSymbol declaring, IPropertySymbol property, bool include, out string? reason) {
        reason = null;
        string? jsonName = null;
        string? ignore = null;
        string? numberHandling = null;
        int? order = null;
        var required = property.IsRequired;
        INamedTypeSymbol? converter = null;
        foreach (var attribute in property.GetAttributes()) {
            switch (StjAttributeName(attribute)) {
                case null:
                case "JsonIncludeAttribute":
                    continue;
                case "JsonPropertyNameAttribute":
                    jsonName = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
                    continue;
                case "JsonIgnoreAttribute":
                    ignore = "global::System.Text.Json.Serialization.JsonIgnoreCondition.Always";
                    foreach (var argument in attribute.NamedArguments)
                        if (argument.Key == "Condition")
                            ignore = EnumLiteral("JsonIgnoreCondition", argument.Value);
                    continue;
                case "JsonRequiredAttribute":
                    required = true;
                    continue;
                case "JsonPropertyOrderAttribute":
                    order = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as int? : null;
                    continue;
                case "JsonNumberHandlingAttribute":
                    numberHandling = EnumValue(attribute, 0, "JsonNumberHandling");
                    continue;
                case "JsonConverterAttribute":
                    if (attribute.ConstructorArguments.Length == 0
                        || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol named
                        || !IsCreatableConverter(named)) {
                        reason = "its [JsonConverter] names no converter with an accessible parameterless constructor";
                        return null;
                    }

                    if (property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }) {
                        reason = "a [JsonConverter] on a nullable value type";
                        return null;
                    }

                    converter = named;
                    continue;
                case var other:
                    reason = $"it has [{other.Substring(0, other.Length - 9)}]";
                    return null;
            }
        }

        var alwaysIgnored = ignore == "global::System.Text.Json.Serialization.JsonIgnoreCondition.Always";
        var getter = !alwaysIgnored && property.GetMethod is { DeclaredAccessibility: Accessibility.Public };
        SetterKind setter;
        if (alwaysIgnored || property.SetMethod is null)
            setter = SetterKind.None;
        else if (property.SetMethod.DeclaredAccessibility == Accessibility.Public)
            setter = property.SetMethod.IsInitOnly ? SetterKind.Accessor : SetterKind.Direct;
        else
            setter = include ? SetterKind.Accessor : SetterKind.None;

        if (setter == SetterKind.Accessor && type.IsGenericType) {
            reason = "an init-only property of a generic type";
            return null;
        }

        return new PropertyShape(
            property,
            declaring,
            jsonName,
            ignore,
            alwaysIgnored,
            numberHandling,
            order,
            required,
            include,
            getter,
            setter,
            converter,
            IsGetNullable(property),
            IsSetNullable(property));
    }

    // System.Text.Json's constructor rule: [JsonConstructor], else the public parameterless one, else the only
    // public one. Every parameter binds to a property of the same name (ignoring case) and type.
    private static string? ChooseConstructor(INamedTypeSymbol type, ObjectShapeData shape) {
        IMethodSymbol? chosen = null;
        foreach (var constructor in type.InstanceConstructors)
            if (constructor.GetAttributes().Any(static a => StjAttributeName(a) == "JsonConstructorAttribute")) {
                if (constructor.DeclaredAccessibility != Accessibility.Public)
                    return "its [JsonConstructor] is not public";
                chosen = constructor;
            }

        if (chosen is null) {
            var publics = type.InstanceConstructors
                .Where(static c => c.DeclaredAccessibility == Accessibility.Public)
                .ToList();
            chosen = publics.FirstOrDefault(static c => c.Parameters.Length == 0)
                     ?? (publics.Count == 1 ? publics[0] : null);
            if (chosen is null)
                return "it has no constructor System.Text.Json can choose";
        }

        shape.Constructor = chosen;
        foreach (var parameter in chosen.Parameters) {
            var match = shape.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)
                && SymbolEqualityComparer.Default.Equals(p.Property.Type, parameter.Type));
            if (match is null)
                return $"the constructor parameter '{parameter.Name}' binds to no property";
            if (parameter.RefKind != RefKind.None)
                return $"the constructor parameter '{parameter.Name}' is passed by reference";
            if (parameter.HasExplicitDefaultValue && DefaultLiteral(parameter) is null)
                return $"the default value of the constructor parameter '{parameter.Name}' cannot be written";
        }

        var setsRequired = chosen.GetAttributes().Any(static a =>
            a.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
        if (!setsRequired)
            foreach (var property in shape.Properties)
                if (property.Property.IsRequired)
                    shape.MemberInitializers.Add(property);

        return null;
    }

    private static bool IsGetNullable(IPropertySymbol property) {
        if (!property.Type.IsReferenceType)
            return true;
        var attributes = property.GetAttributes();
        if (property.NullableAnnotation == NullableAnnotation.NotAnnotated)
            return HasNullabilityAttribute(attributes, "MaybeNullAttribute");
        return !HasNullabilityAttribute(attributes, "NotNullAttribute");
    }

    private static bool IsSetNullable(IPropertySymbol property) {
        if (!property.Type.IsReferenceType)
            return true;
        var attributes = property.GetAttributes();
        if (property.NullableAnnotation == NullableAnnotation.NotAnnotated)
            return HasNullabilityAttribute(attributes, "AllowNullAttribute");
        return !HasNullabilityAttribute(attributes, "DisallowNullAttribute");
    }

    /// <summary>Whether a value of a parameter may be null, as System.Text.Json's generator decides it.</summary>
    public static bool IsParameterNullable(ITypeSymbol type, NullableAnnotation annotation, ImmutableArray<AttributeData> attributes) {
        if (type.IsValueType)
            return type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
        return annotation != NullableAnnotation.NotAnnotated || HasNullabilityAttribute(attributes, "AllowNullAttribute");
    }

    private static bool HasNullabilityAttribute(ImmutableArray<AttributeData> attributes, string name) {
        foreach (var attribute in attributes)
            if (attribute.AttributeClass is { Name: var n } cls && n == name
                && cls.ContainingNamespace?.ToDisplayString() == "System.Diagnostics.CodeAnalysis")
                return true;
        return false;
    }

    /// <summary>The C# literal of a parameter's default value, or <see langword="null"/> when it has none that can
    /// be written.</summary>
    public static string? DefaultLiteral(IParameterSymbol parameter) {
        if (!parameter.HasExplicitDefaultValue)
            return "null";
        var value = parameter.ExplicitDefaultValue;
        if (value is null)
            return "null";
        var type = parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n
            ? n.TypeArguments[0]
            : parameter.Type;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (type.TypeKind == TypeKind.Enum)
            return $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}){Convert.ToInt64(value, invariant).ToString(invariant)}";
        return value switch {
            string text => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text, true),
            char ch => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(ch, true),
            bool flag => flag ? "true" : "false",
            int number => number.ToString(invariant),
            long number => number.ToString(invariant) + "L",
            uint number => number.ToString(invariant) + "U",
            ulong number => number.ToString(invariant) + "UL",
            short number => "(short)" + number.ToString(invariant),
            ushort number => "(ushort)" + number.ToString(invariant),
            byte number => "(byte)" + number.ToString(invariant),
            sbyte number => "(sbyte)" + number.ToString(invariant),
            double number when !double.IsNaN(number) && !double.IsInfinity(number) =>
                number.ToString("R", invariant) + "D",
            float number when !float.IsNaN(number) && !float.IsInfinity(number) =>
                number.ToString("R", invariant) + "F",
            decimal number => number.ToString(invariant) + "M",
            _ => null,
        };
    }

    private TypeShape? CollectionShape(INamedTypeSymbol type) {
        if (!type.IsGenericType || !IsSystemType(type))
            return null;

        var definition = type.OriginalDefinition.ToDisplayString();
        var fqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var args = type.TypeArguments;
        switch (definition) {
            case "System.Collections.Generic.List<T>":
                return TypeShape.Collection(type, "CreateListInfo", $"new {fqn}()", args[0], null);
            case "System.Collections.Generic.IList<T>":
                return TypeShape.Collection(type, "CreateIListInfo", null, args[0], null);
            case "System.Collections.Generic.ICollection<T>":
                return TypeShape.Collection(type, "CreateICollectionInfo", null, args[0], null);
            case "System.Collections.Generic.IEnumerable<T>":
            case "System.Collections.Generic.IReadOnlyCollection<T>":
            case "System.Collections.Generic.IReadOnlyList<T>":
                return TypeShape.Collection(type, "CreateIEnumerableInfo", null, args[0], null);
            case "System.Collections.Generic.HashSet<T>":
                return TypeShape.Collection(type, "CreateISetInfo", $"new {fqn}()", args[0], null);
            case "System.Collections.Generic.ISet<T>":
                return TypeShape.Collection(type, "CreateISetInfo", null, args[0], null);
            case "System.Collections.Generic.IReadOnlySet<T>":
                return TypeShape.Collection(type, "CreateIReadOnlySetInfo", null, args[0], null);
            case "System.Collections.Generic.Dictionary<TKey, TValue>":
                return DictionaryShape(type, "CreateDictionaryInfo", $"new {fqn}()");
            case "System.Collections.Generic.IDictionary<TKey, TValue>":
                return DictionaryShape(type, "CreateIDictionaryInfo", DictionaryOf(args));
            case "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>":
                return DictionaryShape(type, "CreateIReadOnlyDictionaryInfo", DictionaryOf(args));
            default:
                return null;
        }
    }

    private static string DictionaryOf(ImmutableArray<ITypeSymbol> args) {
        return "new global::System.Collections.Generic.Dictionary<"
               + args[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ", "
               + args[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ">()";
    }

    private TypeShape DictionaryShape(INamedTypeSymbol type, string factory, string? creator) {
        var key = type.TypeArguments[0];
        var keyShape = ShapeOf(key);
        if (keyShape.Kind is not (ShapeKind.Value or ShapeKind.Enum))
            return TypeShape.Unsupported(
                type,
                $"'{type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)}' has a key that is not a primitive or an enum");
        return TypeShape.Collection(type, factory, creator, type.TypeArguments[1], key);
    }

    private static string? PrimitiveConverter(INamedTypeSymbol type) {
        switch (type.SpecialType) {
            case SpecialType.System_Boolean: return "BooleanConverter";
            case SpecialType.System_Byte: return "ByteConverter";
            case SpecialType.System_SByte: return "SByteConverter";
            case SpecialType.System_Char: return "CharConverter";
            case SpecialType.System_Int16: return "Int16Converter";
            case SpecialType.System_UInt16: return "UInt16Converter";
            case SpecialType.System_Int32: return "Int32Converter";
            case SpecialType.System_UInt32: return "UInt32Converter";
            case SpecialType.System_Int64: return "Int64Converter";
            case SpecialType.System_UInt64: return "UInt64Converter";
            case SpecialType.System_Single: return "SingleConverter";
            case SpecialType.System_Double: return "DoubleConverter";
            case SpecialType.System_Decimal: return "DecimalConverter";
            case SpecialType.System_String: return "StringConverter";
            case SpecialType.System_Object: return "ObjectConverter";
            case SpecialType.System_DateTime: return "DateTimeConverter";
        }

        return type.ToDisplayString() switch {
            "System.Guid" => "GuidConverter",
            "System.DateTimeOffset" => "DateTimeOffsetConverter",
            "System.DateOnly" => "DateOnlyConverter",
            "System.TimeOnly" => "TimeOnlyConverter",
            "System.TimeSpan" => "TimeSpanConverter",
            "System.Uri" => "UriConverter",
            "System.Version" => "VersionConverter",
            "System.Half" => "HalfConverter",
            "System.Int128" => "Int128Converter",
            "System.UInt128" => "UInt128Converter",
            "System.Memory<byte>" => "MemoryByteConverter",
            "System.ReadOnlyMemory<byte>" => "ReadOnlyMemoryByteConverter",
            "System.Text.Json.JsonElement" => "JsonElementConverter",
            "System.Text.Json.JsonDocument" => "JsonDocumentConverter",
            "System.Text.Json.Nodes.JsonNode" => "JsonNodeConverter",
            "System.Text.Json.Nodes.JsonObject" => "JsonObjectConverter",
            "System.Text.Json.Nodes.JsonArray" => "JsonArrayConverter",
            "System.Text.Json.Nodes.JsonValue" => "JsonValueConverter",
            _ => null,
        };
    }

    private static INamedTypeSymbol? ConverterAttribute(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (StjAttributeName(attribute) == "JsonConverterAttribute"
                && attribute.ConstructorArguments.Length > 0
                && attribute.ConstructorArguments[0].Value is INamedTypeSymbol converter)
                return converter;
        return null;
    }

    private bool IsCreatableConverter(INamedTypeSymbol converter) {
        if (converter.IsAbstract || converter.IsUnboundGenericType || ContainsTypeParameter(converter)
            || !IsAccessible(converter))
            return false;

        var derives = false;
        for (var current = converter.BaseType; current is not null; current = current.BaseType)
            if (Is(current, _converter))
                derives = true;

        return derives && converter.InstanceConstructors.Any(static c =>
            c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);
    }

    // Generated code lives in the compilation's assembly: it names a type of this assembly that is internal or
    // public, and a type of another assembly that is public, along with every type containing it.
    private bool IsAccessible(INamedTypeSymbol type) {
        var own = SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _compilation.Assembly);
        for (var current = type; current is not null; current = current.ContainingType) {
            if (current.DeclaredAccessibility == Accessibility.Public)
                continue;
            if (own && current.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal)
                continue;
            return false;
        }

        foreach (var argument in type.TypeArguments)
            if (argument is INamedTypeSymbol named && !IsAccessible(named))
                return false;

        return true;
    }

    private static bool IsSystemType(INamedTypeSymbol type) {
        var ns = type.ContainingNamespace;
        while (ns is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
            ns = ns.ContainingNamespace;
        return ns is { IsGlobalNamespace: false, Name: "System" or "Microsoft" };
    }

    /// <summary>The simple name of a System.Text.Json serialization attribute, or <see langword="null"/> for any
    /// other attribute.</summary>
    public static string? StjAttributeName(AttributeData attribute) {
        return attribute.AttributeClass is { } cls && cls.ContainingNamespace?.ToDisplayString() == StjNamespace
            ? cls.Name
            : null;
    }

    private static bool HasStjAttribute(ISymbol symbol, string name) {
        foreach (var attribute in symbol.GetAttributes())
            if (StjAttributeName(attribute) == name)
                return true;
        return false;
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeType) {
        foreach (var attribute in symbol.GetAttributes())
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType))
                return true;
        return false;
    }

    private static string? EnumValue(AttributeData attribute, int index, string enumName) {
        return attribute.ConstructorArguments.Length > index
            ? EnumLiteral(enumName, attribute.ConstructorArguments[index])
            : null;
    }

    private static string EnumLiteral(string enumName, TypedConstant value) {
        return $"(global::System.Text.Json.Serialization.{enumName}){Convert.ToInt64(value.Value, System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static string Literal(TypedConstant value) {
        return Literal(value.Value);
    }

    private static string Literal(object? value) {
        return value switch {
            null => "null",
            string s => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(s, true),
            bool b => b ? "true" : "false",
            int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatPrimitive(value, true, false) ?? "null",
        };
    }

    private static bool Is(ISymbol? symbol, ISymbol? other) {
        return other is not null && SymbolEqualityComparer.Default.Equals(symbol, other);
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

    public enum ShapeKind { Unsupported, Value, Enum, Nullable, Converter, Collection, Object }

    public enum SetterKind { None, Direct, Accessor }

    /// <summary>How one type is described, and the types its description reaches.</summary>
    public sealed class TypeShape {
        private TypeShape(ShapeKind kind, ITypeSymbol type) {
            Kind = kind;
            Type = type;
        }

        public ShapeKind Kind { get; }

        public ITypeSymbol Type { get; }

        public string? Reason { get; private set; }

        /// <summary>Value: the <c>JsonMetadataServices</c> converter property.</summary>
        public string? ConverterProperty { get; private set; }

        /// <summary>Converter: the converter type a type-level <c>[JsonConverter]</c> names.</summary>
        public INamedTypeSymbol? ConverterType { get; private set; }

        /// <summary>Collection: the <c>JsonMetadataServices</c> factory method.</summary>
        public string? Factory { get; private set; }

        /// <summary>Collection: the expression that creates an empty collection, or null.</summary>
        public string? Creator { get; private set; }

        public ITypeSymbol? Element { get; private set; }

        public ITypeSymbol? Key { get; private set; }

        public ObjectShapeData? Object { get; private set; }

        public IReadOnlyList<ITypeSymbol> Dependencies { get; private set; } = [];

        public static TypeShape Unsupported(ITypeSymbol type, string reason) =>
            new(ShapeKind.Unsupported, type) { Reason = reason };

        public static TypeShape Value(ITypeSymbol type, string converter) =>
            new(ShapeKind.Value, type) { ConverterProperty = converter };

        public static TypeShape Enum(ITypeSymbol type) => new(ShapeKind.Enum, type);

        public static TypeShape Nullable(ITypeSymbol type, ITypeSymbol underlying) =>
            new(ShapeKind.Nullable, type) { Element = underlying, Dependencies = [underlying] };

        public static TypeShape ForConverter(ITypeSymbol type, INamedTypeSymbol converter) =>
            new(ShapeKind.Converter, type) { ConverterType = converter };

        public static TypeShape Collection(
            ITypeSymbol type, string factory, string? creator, ITypeSymbol element, ITypeSymbol? key) =>
            new(ShapeKind.Collection, type) {
                Factory = factory,
                Creator = creator,
                Element = element,
                Key = key,
                Dependencies = key is null ? [element] : [key, element],
            };

        public static TypeShape ForObject(ITypeSymbol type, ObjectShapeData data, IReadOnlyList<ITypeSymbol> dependencies) =>
            new(ShapeKind.Object, type) { Object = data, Dependencies = dependencies };
    }

    /// <summary>A class or record described property by property.</summary>
    public sealed class ObjectShapeData(
        INamedTypeSymbol type, List<PropertyShape> properties, string? numberHandling, Polymorphism? polymorphism) {
        public INamedTypeSymbol Type { get; } = type;

        public List<PropertyShape> Properties { get; } = properties;

        public string? NumberHandling { get; } = numberHandling;

        public Polymorphism? Polymorphism { get; } = polymorphism;

        /// <summary>The constructor deserialization calls; null for an abstract type.</summary>
        public IMethodSymbol? Constructor { get; set; }

        /// <summary>Required properties the constructor does not set, assigned in an object initializer.</summary>
        public List<PropertyShape> MemberInitializers { get; } = [];
    }

    /// <summary>One property of an described object.</summary>
    public sealed record PropertyShape(
        IPropertySymbol Property,
        INamedTypeSymbol DeclaringType,
        string? JsonName,
        string? IgnoreCondition,
        bool Ignored,
        string? NumberHandling,
        int? Order,
        bool Required,
        bool HasJsonInclude,
        bool HasGetter,
        SetterKind Setter,
        INamedTypeSymbol? ConverterFqn,
        bool GetNullable,
        bool SetNullable) {
        public string Name => Property.Name;

        public bool NeedsAccessor => Setter == SetterKind.Accessor;
    }

    /// <summary>What <c>[JsonPolymorphic]</c> and <c>[JsonDerivedType]</c> declare on a type.</summary>
    public sealed class Polymorphism {
        public List<(string Key, string Value)> Settings { get; } = [];

        public List<(ITypeSymbol Type, string? Discriminator)> Derived { get; } = [];
    }
}
