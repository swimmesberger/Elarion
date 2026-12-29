using System.Collections.Immutable;
using Elarion.Generators;
using Microsoft.CodeAnalysis;

namespace Elarion.Sql.Generators;

// The mapped types of spec 0017: how a property's type becomes a column. A converter is found on the property, then
// on the assembly, then on the type itself. An enum's storage is the property's [SqlEnum], else the enum's own
// [SqlEnum], else a number for [Flags], else the assembly's UseElarionSql.EnumStorage. Then come the built-in column
// types. Nothing here is a runtime lookup: every rule becomes generated code.
public sealed partial class SqlRecordMapperGenerator {
    private static readonly SymbolDisplayFormat Fqn = SymbolDisplayFormat.FullyQualifiedFormat;

    /// <summary>The attributes of one property that bear on its mapping.</summary>
    private sealed class PropertyAttributes {
        public bool IsIgnored { get; private set; }

        public bool IsJson { get; private set; }

        public bool IsKey { get; private set; }

        public bool IsGenerated { get; private set; }

        public bool IsVersion { get; private set; }

        public bool IsEmbedded { get; private set; }

        public string? EmbeddedPrefix { get; private set; }

        public string? ColumnName { get; private set; }

        public string? TypeName { get; private set; }

        // 0 = text, 1 = number; null when the property does not say.
        public int? EnumStorage { get; private set; }

        public List<INamedTypeSymbol> Converters { get; } = [];

        public bool HasMappingAttribute { get; private set; }

        /// <summary>No attribute: a value mapped by its type alone (a declared query's parameter).</summary>
        public static PropertyAttributes None() {
            return new PropertyAttributes();
        }

        public static PropertyAttributes Read(IPropertySymbol property) {
            var result = new PropertyAttributes();
            foreach (var attribute in property.GetAttributes())
                switch (attribute.AttributeClass?.ToDisplayString()) {
                    case SqlIgnoreAttributeName:
                        result.IsIgnored = true;
                        break;
                    case SqlKeyAttributeName:
                        result.IsKey = true;
                        result.HasMappingAttribute = true;
                        break;
                    case SqlGeneratedAttributeName:
                        result.IsGenerated = true;
                        result.HasMappingAttribute = true;
                        break;
                    case SqlVersionAttributeName:
                        result.IsVersion = true;
                        result.HasMappingAttribute = true;
                        break;
                    case SqlJsonAttributeName:
                        result.IsJson = true;
                        result.HasMappingAttribute = true;
                        break;
                    case SqlEmbeddedAttributeName:
                        result.IsEmbedded = true;
                        result.HasMappingAttribute = true;
                        foreach (var argument in attribute.NamedArguments)
                            if (argument.Key == "Prefix" && argument.Value.Value is string prefix)
                                result.EmbeddedPrefix = prefix;

                        break;
                    case SqlEnumAttributeName:
                        result.HasMappingAttribute = true;
                        if (attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is int storage)
                            result.EnumStorage = storage;

                        break;
                    case SqlConverterAttributeName:
                        result.HasMappingAttribute = true;
                        if (attribute.ConstructorArguments.Length > 0
                            && attribute.ConstructorArguments[0].Value is INamedTypeSymbol converter)
                            result.Converters.Add(converter);

                        break;
                    case SqlColumnAttributeName:
                        result.HasMappingAttribute = true;
                        if (attribute.ConstructorArguments.Length > 0
                            && attribute.ConstructorArguments[0].Value is string name)
                            // The column's real spelling; a name written quoted is the same name (ADR-0185).
                            result.ColumnName = SqlNames.Unquote(name);

                        foreach (var argument in attribute.NamedArguments)
                            if (argument.Key == "TypeName" && argument.Value.Value is string typeName
                                                           && typeName.Length > 0)
                                result.TypeName = typeName;

                        break;
                }

            return result;
        }

        /// <summary>The attributes that exclude each other, or null.</summary>
        public string? Conflict() {
            var ways = new List<string>();
            if (IsJson) ways.Add("[SqlJson]");
            if (IsEmbedded) ways.Add("[SqlEmbedded]");
            if (Converters.Count > 0) ways.Add("[SqlConverter]");
            if (EnumStorage is not null && (IsJson || IsEmbedded)) ways.Add("[SqlEnum]");
            if (TypeName is not null && (IsJson || IsEmbedded)) ways.Add("[SqlColumn(TypeName)]");

            return ways.Count > 1 ? string.Join(" and ", ways) : null;
        }
    }

    private sealed record ConverterInfo(INamedTypeSymbol Converter, ITypeSymbol Value, ITypeSymbol Provider);

    /// <summary>
    /// The assembly's rules, read once per record from its attributes, and the type rules and text enums the
    /// record's columns used, which the assembly registers for interpolated statements.
    /// </summary>
    private sealed class TypeRules {
        private readonly Dictionary<string, TypeRuleModel> _used = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TextEnumModel> _textEnums = new(StringComparer.Ordinal);

        private TypeRules(Compilation compilation) {
            Compilation = compilation;
            ConverterInterface = compilation.GetTypeByMetadataName(SqlConverterInterfaceName);
            ValuesClass = "global::Elarion.Sql.Generated." + Sanitize(compilation.AssemblyName ?? "") + "SqlValues";
            foreach (var attribute in compilation.Assembly.GetAttributes())
                switch (attribute.AttributeClass?.ToDisplayString()) {
                    case ProviderAttributeName:
                        foreach (var argument in attribute.NamedArguments)
                            if (argument.Key == "Provider" && argument.Value.Value is 1)
                                Provider = SqlProviderKind.Npgsql;
                            else if (argument.Key == "EnumStorage" && argument.Value.Value is 1)
                                EnumsAsNumber = true;

                        break;
                    case SqlConverterAttributeName:
                        if (attribute.ConstructorArguments.Length > 0
                            && attribute.ConstructorArguments[0].Value is INamedTypeSymbol converter)
                            foreach (var info in ConvertersOf(converter, ConverterInterface))
                                // A converter for a built-in column type, and the second converter of a type, are
                                // reported once by the assembly pipeline; the record uses the first.
                                if (TryMapScalar(info.Value) is null && TryMapScalar(info.Provider) is not null
                                    && !AssemblyConverters.Any(existing =>
                                        SymbolEqualityComparer.Default.Equals(existing.Value, info.Value)))
                                    AssemblyConverters.Add(info);

                        break;
                }

            // A protected column's value (spec 0056) maps as if the assembly declared its converter: stored as the
            // payload's text, registered for interpolated statements once a record maps it. An assembly's own converter
            // for the type, read above, wins.
            if (compilation.GetTypeByMetadataName(ProtectedValueConverterName) is { } protectedConverter)
                foreach (var info in ConvertersOf(protectedConverter, ConverterInterface))
                    if (!AssemblyConverters.Any(existing => SymbolEqualityComparer.Default.Equals(existing.Value, info.Value)))
                        AssemblyConverters.Add(info);
        }

        // The compilation the rules were read from; never stored in a pipeline model.
        public Compilation Compilation { get; }

        public INamedTypeSymbol? ConverterInterface { get; }

        public SqlProviderKind Provider { get; }

        public bool EnumsAsNumber { get; }

        public List<ConverterInfo> AssemblyConverters { get; } = [];

        // The generated class of the assembly that holds the text of its enums and registers its type rules.
        public string ValuesClass { get; }

        public static TypeRules Read(Compilation compilation) {
            return new TypeRules(compilation);
        }

        public void Use(TypeRuleModel rule) {
            if (!_used.ContainsKey(rule.TypeFqn)) _used.Add(rule.TypeFqn, rule);
        }

        public TextEnumModel UseTextEnum(INamedTypeSymbol enumType) {
            var fqn = enumType.ToDisplayString(Fqn);
            if (_textEnums.TryGetValue(fqn, out var existing)) return existing;

            var model = TextEnum(enumType);
            _textEnums.Add(fqn, model);
            return model;
        }

        public EquatableArray<TypeRuleModel> UsedRules() {
            return _used.Values.OrderBy(static rule => rule.TypeFqn, StringComparer.Ordinal).ToEquatableArray();
        }

        public EquatableArray<TextEnumModel> UsedTextEnums() {
            return _textEnums.Values.OrderBy(static model => model.TypeFqn, StringComparer.Ordinal).ToEquatableArray();
        }
    }

    /// <summary>The names of an enum stored as text: every name is read, the first name of each value is written.</summary>
    private static TextEnumModel TextEnum(INamedTypeSymbol enumType) {
            var names = new List<string>();
            var written = new List<string>();
            var values = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in enumType.GetMembers())
                if (member is IFieldSymbol { IsConst: true, ConstantValue: { } value } field) {
                    names.Add(field.Name);
                    // Aliases share a value; the first declared name is the one written.
                    if (values.Add(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!))
                        written.Add(field.Name);
                }

            return new TextEnumModel(
                enumType.ToDisplayString(Fqn), HintNames.Sanitize(enumType.ToDisplayString(Fqn)) + "FromText",
                names.ToEquatableArray(), written.ToEquatableArray());
    }

    /// <summary>The storage an enum type declares with <c>[SqlEnum]</c>: 0 for text, 1 for its number.</summary>
    private static int? DeclaredEnumStorage(INamedTypeSymbol enumType) {
        foreach (var attribute in enumType.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == SqlEnumAttributeName
                && attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is int storage)
                return storage;

        return null;
    }

    private static bool IsFlags(INamedTypeSymbol enumType) {
        return enumType.GetAttributes()
            .Any(static attribute => attribute.AttributeClass?.ToDisplayString() == "System.FlagsAttribute");
    }

    /// <summary>
    /// An enum type that declares <c>[SqlEnum]</c>: registered for hand-written statements whether or not a record
    /// maps it, and checked once here.
    /// </summary>
    private static DeclaredEnumModel? ReadDeclaredEnum(GeneratorAttributeSyntaxContext context) {
        if (context.TargetSymbol is not INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } enumType)
            return null;

        var fqn = enumType.ToDisplayString(Fqn);
        if (DeclaredEnumStorage(enumType) != 0)
            return new DeclaredEnumModel(new TypeRuleModel(fqn, ColumnKind.Enum, TryMapScalar(underlying)!, null, true), null, default);

        if (IsFlags(enumType))
            return new DeclaredEnumModel(null, null, ImmutableArray.Create(DiagnosticInfo.Create(
                InvalidEnumStorage, LocationInfo.From(enumType), enumType.ToDisplayString(),
                "a [Flags] enum cannot be stored as text, since its combinations have no single name")).ToEquatableArray());

        return new DeclaredEnumModel(new TypeRuleModel(fqn, ColumnKind.EnumText, "string", null, true), TextEnum(enumType), default);
    }

    private static IEnumerable<ConverterInfo> ConvertersOf(INamedTypeSymbol converter, INamedTypeSymbol? converterInterface) {
        if (converterInterface is null) yield break;

        foreach (var implemented in converter.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, converterInterface))
                yield return new ConverterInfo(converter, implemented.TypeArguments[0], implemented.TypeArguments[1]);
    }

    /// <summary>
    /// Maps one value of <paramref name="declaredType"/> to a column: a scalar, an enum, a converted type, JSON, or an
    /// array of the first four. Reports a diagnostic and returns null when it cannot.
    /// </summary>
    private static ColumnModel? MapValue(
        ITypeSymbol declaredType, string propertyName, string name, string columnName, string memberLabel,
        LocationInfo location, PropertyAttributes attributes, string recordFqn, TypeRules rules,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics, bool allowArray, bool allowJson) {
        var isNullable = false;
        var effective = declaredType;
        if (declaredType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable) {
            effective = nullable.TypeArguments[0];
            isNullable = true;
        }
        else if (!declaredType.IsValueType) {
            // Unannotated (nullable-oblivious) reference types read defensively as nullable.
            isNullable = declaredType.NullableAnnotation != NullableAnnotation.NotAnnotated;
            effective = declaredType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        var hints = ProviderHints(attributes, rules, recordFqn, memberLabel, location, diagnostics, out var hintFailed);
        if (hintFailed) return null;

        // pgvector's types have one CLR type, which Elarion.Sql.PostgreSql reads and writes (ADR-0319).
        if (hints is not null && IsVectorType(SplitName(hints).Name) && !IsFloatArray(effective)) {
            diagnostics.Add(DiagnosticInfo.Create(
                VectorNeedsFloatArray, location, recordFqn, memberLabel, declaredType.ToDisplayString(), hints));
            return null;
        }

        var column = new ColumnModel(
            propertyName, name, columnName, ColumnKind.Scalar, "", effective.ToDisplayString(Fqn),
            isNullable, effective.IsValueType, -1, "", false, false, false) {
            DataTypeName = hints
        };

        if (attributes.IsJson) {
            if (!allowJson) return null;

            return column with { Kind = ColumnKind.Json, ReadTypeFqn = "string", NpgsqlDbType = "Jsonb" };
        }

        var reported = diagnostics.Count;
        var single = ResolveValue(effective, attributes, rules, recordFqn, memberLabel, location, diagnostics);
        if (diagnostics.Count > reported) return null;

        if (single is not null) {
            if (single.Kind == ColumnKind.Scalar && single.ReadTypeFqn == "uint") single = single with { NpgsqlDbType = "Xid" };

            if (single.RequiresNpgsql && rules.Provider != SqlProviderKind.Npgsql) {
                diagnostics.Add(DiagnosticInfo.Create(
                    PostgreSqlOnly, location, recordFqn, memberLabel, "has the type '" + effective.ToDisplayString() + "'"));
                return null;
            }

            return column with {
                Kind = single.Kind,
                ReadTypeFqn = single.ReadTypeFqn,
                ConverterFqn = single.ConverterFqn,
                EnumFromText = single.EnumFromText,
                EnumToText = single.EnumToText,
                NpgsqlDbType = hints is null ? single.NpgsqlDbType : null
            };
        }

        if (allowArray && ArrayElement(effective) is { } array) {
            if (rules.Provider != SqlProviderKind.Npgsql) {
                diagnostics.Add(DiagnosticInfo.Create(PostgreSqlOnly, location, recordFqn, memberLabel, "is an array"));
                return null;
            }

            ResolvedValue? element = null;
            if (array.Element is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }) {
                element = ResolveValue(array.Element, attributes, rules, recordFqn, memberLabel, location, diagnostics,
                    element: true);
                if (diagnostics.Count > reported) return null;
            }

            if (element is not null && !element.RequiresNpgsql && element.ReadTypeFqn is not ("byte" or "char" or "uint" or "byte[]")) {
                var elementRead = element.ReadTypeFqn;
                var elementValue = array.Element.ToDisplayString(Fqn);
                var needsReadConversion = element.Kind != ColumnKind.Scalar;
                var read = array.Shape == CollectionShape.List && !needsReadConversion
                    ? $"global::System.Collections.Generic.List<{elementRead}>"
                    : elementRead + "[]";
                return column with {
                    Kind = ColumnKind.Array,
                    ReadTypeFqn = read,
                    ValueTypeFqn = effective.ToDisplayString(Fqn),
                    IsValueType = false,
                    Shape = array.Shape,
                    ElementKind = element.Kind,
                    ElementReadFqn = elementRead,
                    ElementValueFqn = elementValue,
                    ConverterFqn = element.ConverterFqn,
                    EnumFromText = element.EnumFromText,
                    EnumToText = element.EnumToText
                };
            }
        }

        if (attributes.EnumStorage is not null) {
            diagnostics.Add(DiagnosticInfo.Create(
                InvalidEnumStorage, location, recordFqn + "." + memberLabel, "the property is not an enum"));
            return null;
        }

        diagnostics.Add(DiagnosticInfo.Create(
            UnsupportedPropertyType, location, recordFqn, memberLabel, declaredType.ToDisplayString()));
        return null;
    }

    /// <summary>The data type name a parameter is sent as, from <c>[SqlColumn(TypeName)]</c>; PostgreSQL only.</summary>
    private static string? ProviderHints(
        PropertyAttributes attributes, TypeRules rules, string recordFqn, string memberLabel, LocationInfo location,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics, out bool failed) {
        failed = false;
        if (attributes.TypeName is null) return null;

        if (rules.Provider == SqlProviderKind.Npgsql) return attributes.TypeName;

        diagnostics.Add(DiagnosticInfo.Create(
            PostgreSqlOnly, location, recordFqn, memberLabel, "names the database type '" + attributes.TypeName + "'"));
        failed = true;
        return null;
    }

    /// <summary>Whether <paramref name="type"/> is one of the two types of pgvector that are read as <c>float[]</c>.</summary>
    private static bool IsVectorType(string type) {
        return type is "vector" or "halfvec";
    }

    private static bool IsFloatArray(ITypeSymbol type) {
        return type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Single };
    }

    private sealed record ResolvedValue(ColumnKind Kind, string ReadTypeFqn) {
        public string? ConverterFqn { get; init; }

        public string? EnumFromText { get; init; }

        public string? EnumToText { get; init; }

        public string? NpgsqlDbType { get; init; }

        public bool RequiresNpgsql { get; init; }
    }

    /// <summary>
    /// Resolves one non-nullable value type to a scalar, an enum or a converted value, or null when it is none of
    /// them (an array, an unsupported type). A value it refuses is reported as a diagnostic.
    /// </summary>
    private static ResolvedValue? ResolveValue(
        ITypeSymbol type, PropertyAttributes attributes, TypeRules rules, string recordFqn, string memberLabel,
        LocationInfo location, ImmutableArray<DiagnosticInfo>.Builder diagnostics, bool element = false) {

        // 1. A converter the property declares.
        if (attributes.Converters.Count > 0) {
            foreach (var declared in attributes.Converters) {
                var matches = ConvertersOf(declared, rules.ConverterInterface)
                    .Where(info => SymbolEqualityComparer.Default.Equals(info.Value, type))
                    .ToList();
                if (matches.Count == 1) return Converted(matches[0], register: false);

                if (matches.Count > 1) return Fail(declared, "it implements ISqlConverter for '" + type.ToDisplayString() + "' more than once");
            }

            // An array's converter converts its elements; the array itself is resolved by the caller.
            if (!element && ArrayElement(type) is not null) return null;

            return Fail(attributes.Converters[0],
                "it does not implement ISqlConverter<" + type.ToDisplayString() + ", TProvider>");
        }

        if (attributes.EnumStorage is not null && type.TypeKind != TypeKind.Enum) return null;

        // 2. A converter of the assembly (a second one for the type is reported by the assembly pipeline).
        if (rules.AssemblyConverters.FirstOrDefault(info => SymbolEqualityComparer.Default.Equals(info.Value, type)) is
            { } assembly)
            return Converted(assembly, register: true);

        // 3. A type that converts itself.
        if (type is INamedTypeSymbol named && TryMapScalar(type) is null) {
            var own = ConvertersOf(named, rules.ConverterInterface)
                .Where(info => SymbolEqualityComparer.Default.Equals(info.Value, type))
                .ToList();
            if (own.Count > 1) return Fail(named, "it implements ISqlConverter for itself more than once");

            if (own.Count == 1) return Converted(own[0], register: true);
        }

        // 4. An enum, by the property's storage, else the type's ([Flags] is a number), else the assembly's.
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } enumType) {
            var underlyingRead = TryMapScalar(underlying)!;
            var isFlags = IsFlags(enumType);
            // The type's own [SqlEnum] (a [Flags] enum declared as text is reported by the enum pipeline), else its
            // [Flags], else the assembly's rule.
            var typeAsText = DeclaredEnumStorage(enumType) is { } declared
                ? declared == 0 && !isFlags
                : !isFlags && !rules.EnumsAsNumber;
            if (attributes.EnumStorage == 0 && isFlags) {
                diagnostics.Add(DiagnosticInfo.Create(
                    InvalidEnumStorage, location, recordFqn + "." + memberLabel,
                    "a [Flags] enum cannot be stored as text, since its combinations have no single name"));
                return null;
            }

            var asText = attributes.EnumStorage is { } storage ? storage == 0 : typeAsText;
            var fqn = type.ToDisplayString(Fqn);
            TextEnumModel? text = null;
            if (typeAsText || asText) text = rules.UseTextEnum(enumType);

            rules.Use(typeAsText
                ? new TypeRuleModel(fqn, ColumnKind.EnumText, "string", null, true)
                : new TypeRuleModel(fqn, ColumnKind.Enum, underlyingRead, null, true));

            return asText
                ? new ResolvedValue(ColumnKind.EnumText, "string") {
                    EnumFromText = rules.ValuesClass + "." + text!.FromTextMethod,
                    EnumToText = rules.ValuesClass + ".ToText"
                }
                : new ResolvedValue(ColumnKind.Enum, underlyingRead);
        }

        // 5. The built-in column types, and the ones only PostgreSQL has.
        if (TryMapScalar(type) is { } scalar) return new ResolvedValue(ColumnKind.Scalar, scalar);

        if (TryMapPostgreSqlType(type) is { } postgres)
            return new ResolvedValue(ColumnKind.Scalar, postgres) { RequiresNpgsql = true };

        return null;

        ResolvedValue? Converted(ConverterInfo info, bool register) {
            var provider = TryMapScalar(info.Provider);
            if (provider is null)
                return Fail(info.Converter,
                    "its column type '" + info.Provider.ToDisplayString() + "' is not a supported SQL column type");

            var converterFqn = info.Converter.ToDisplayString(Fqn);
            if (register)
                rules.Use(new TypeRuleModel(
                    type.ToDisplayString(Fqn), ColumnKind.Converted, provider, converterFqn, type.IsValueType));

            return new ResolvedValue(ColumnKind.Converted, provider) {
                ConverterFqn = converterFqn,
                NpgsqlDbType = provider == "uint" ? "Xid" : null
            };
        }

        ResolvedValue? Fail(ISymbol converter, string reason) {
            diagnostics.Add(DiagnosticInfo.Create(InvalidConverter, location, converter.ToDisplayString(), reason));
            return null;
        }
    }

    private static (ITypeSymbol Element, CollectionShape Shape)? ArrayElement(ITypeSymbol type) {
        if (type is IArrayTypeSymbol { Rank: 1 } array && array.ElementType.SpecialType != SpecialType.System_Byte)
            return (array.ElementType, CollectionShape.Array);

        if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } generic)
            switch (generic.OriginalDefinition.ToDisplayString()) {
                case "System.Collections.Generic.List<T>":
                    return (generic.TypeArguments[0], CollectionShape.List);
                case "System.Collections.Generic.IReadOnlyList<T>":
                    return (generic.TypeArguments[0], CollectionShape.ReadOnlyList);
            }

        return null;
    }

    private static string? TryMapScalar(ITypeSymbol type) {
        switch (type.SpecialType) {
            case SpecialType.System_String:
                return "string";
            case SpecialType.System_Boolean:
                return "bool";
            case SpecialType.System_Byte:
                return "byte";
            case SpecialType.System_Int16:
                return "short";
            case SpecialType.System_Int32:
                return "int";
            case SpecialType.System_Int64:
                return "long";
            case SpecialType.System_UInt32:
                return "uint";
            case SpecialType.System_Single:
                return "float";
            case SpecialType.System_Double:
                return "double";
            case SpecialType.System_Decimal:
                return "decimal";
            case SpecialType.System_Char:
                return "char";
            case SpecialType.System_DateTime:
                return "global::System.DateTime";
        }

        if (type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte }) return "byte[]";

        return type.ToDisplayString() switch {
            "System.Guid" => "global::System.Guid",
            "System.DateTimeOffset" => "global::System.DateTimeOffset",
            "System.DateOnly" => "global::System.DateOnly",
            "System.TimeOnly" => "global::System.TimeOnly",
            "System.TimeSpan" => "global::System.TimeSpan",
            _ => null
        };
    }

    /// <summary>The column types only PostgreSQL has, which Npgsql reads and binds as these CLR types.</summary>
    private static string? TryMapPostgreSqlType(ITypeSymbol type) {
        switch (type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString()) {
            case "System.Net.IPAddress":
            case "System.Net.IPNetwork":
            case "System.Net.NetworkInformation.PhysicalAddress":
            case "NpgsqlTypes.NpgsqlInet":
            case "NpgsqlTypes.NpgsqlCidr":
                return type.ToDisplayString(Fqn);
        }

        if (type is INamedTypeSymbol { IsGenericType: true } range
            && range.OriginalDefinition.ToDisplayString() == "NpgsqlTypes.NpgsqlRange<T>"
            && range.TypeArguments[0].ToDisplayString() is "int" or "long" or "decimal" or "System.DateTime"
                or "System.DateOnly" or "System.DateTimeOffset")
            return type.ToDisplayString(Fqn);

        return null;
    }

    /// <summary>
    /// A flattened value object (<c>[SqlEmbedded]</c>): one column per mapped property of its type, named with the
    /// prefix, read back through the type's constructor or an object initializer.
    /// </summary>
    private static List<ColumnModel>? MapEmbedded(
        IPropertySymbol property, PropertyAttributes attributes, string recordFqn, TypeRules rules,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics, ImmutableArray<DiagnosticInfo>.Builder keyDiagnostics) {
        var location = LocationInfo.From(property);
        if (attributes.Conflict() is { } conflict) {
            diagnostics.Add(DiagnosticInfo.Create(ConflictingMapping, location, recordFqn, property.Name, conflict));
            return null;
        }

        if (attributes.IsKey) {
            keyDiagnostics.Add(DiagnosticInfo.Create(
                InvalidKeyProperty, location, recordFqn, property.Name, "flattened into several columns ([SqlEmbedded])"));
            return null;
        }

        if (attributes.IsVersion || attributes.IsGenerated)
            return Fail("a flattened property cannot be " + (attributes.IsVersion ? "the [SqlVersion]" : "[SqlGenerated]"));

        var groupNullable = false;
        var valueType = property.Type;
        if (valueType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable) {
            valueType = nullable.TypeArguments[0];
            groupNullable = true;
        }
        else if (!valueType.IsValueType) {
            groupNullable = valueType.NullableAnnotation == NullableAnnotation.Annotated;
        }

        if (valueType is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } named
            || named.IsAbstract || named.IsGenericType || TryMapScalar(named) is not null
            || TryMapPostgreSqlType(named) is not null || ArrayElement(named) is not null
            || named.SpecialType != SpecialType.None)
            return Fail("its type '" + valueType.ToDisplayString() + "' is not a class or struct of its own");

        var prefix = attributes.EmbeddedPrefix ?? (attributes.ColumnName ?? ToSnakeCase(property.Name)) + "_";
        var members = new List<ColumnModel>();
        foreach (var member in CandidateProperties(named)) {
            var memberAttributes = PropertyAttributes.Read(member);
            if (memberAttributes.IsIgnored) {
                if (member.IsRequired) return Fail("its required property '" + member.Name + "' is [SqlIgnore]");

                continue;
            }

            var isWritable = member.SetMethod is { DeclaredAccessibility: Accessibility.Public or Accessibility.Internal };
            if (!isWritable && !HasMatchingConstructorParameter(named, member)) continue;

            if (memberAttributes.IsKey || memberAttributes.IsVersion || memberAttributes.IsGenerated
                || memberAttributes.IsJson || memberAttributes.IsEmbedded)
                return Fail("its property '" + member.Name
                            + "' carries [SqlKey], [SqlVersion], [SqlGenerated], [SqlJson] or [SqlEmbedded], which a value object's properties cannot");

            var start = diagnostics.Count;
            var column = MapValue(member.Type, member.Name, property.Name + member.Name,
                prefix + (memberAttributes.ColumnName ?? ToSnakeCase(member.Name)), property.Name + "." + member.Name,
                location, memberAttributes, recordFqn, rules, diagnostics, allowArray: false, allowJson: false);
            if (column is null) {
                if (diagnostics.Count == start)
                    Fail("its property '" + member.Name + "' of type '" + member.Type.ToDisplayString()
                         + "' is not a supported column type");

                return null;
            }

            members.Add(column with { PropertyTypeFqn = member.Type.ToDisplayString(PropertyTypeFormat) });
        }

        if (members.Count == 0) return Fail("its type '" + named.ToDisplayString() + "' has no mapped properties");

        var bound = BindConstructor(named, members);
        if (bound is null)
            return Fail("its type '" + named.ToDisplayString()
                        + "' has no usable constructor (a parameterless one with writable properties, or one whose parameters match them)");

        var groupFqn = named.ToDisplayString(Fqn);
        return [
            .. bound.Select(member => member with {
                MemberName = member.PropertyName,
                MemberCtorPosition = member.CtorPosition,
                PropertyName = property.Name,
                CtorPosition = -1,
                GroupTypeFqn = groupFqn,
                GroupIsNullable = groupNullable,
                GroupIsValueType = named.IsValueType
            })
        ];

        List<ColumnModel>? Fail(string reason) {
            diagnostics.Add(DiagnosticInfo.Create(InvalidEmbedded, location, recordFqn, property.Name, reason));
            return null;
        }
    }

    /// <summary>
    /// The converters the assembly declares, as the type rules it registers, and the declarations that are wrong,
    /// reported once.
    /// </summary>
    private static AssemblyConvertersModel ReadAssemblyConverters(Compilation compilation) {
        var converterInterface = compilation.GetTypeByMetadataName(SqlConverterInterfaceName);
        var rules = new List<TypeRuleModel>();
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attribute in compilation.Assembly.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != SqlConverterAttributeName) continue;

            var location = LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation());
            if (attribute.ConstructorArguments.Length == 0
                || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol converter)
                continue;

            var infos = ConvertersOf(converter, converterInterface).ToList();
            if (infos.Count == 0) {
                diagnostics.Add(DiagnosticInfo.Create(InvalidConverter, location, converter.ToDisplayString(),
                    "it does not implement ISqlConverter<TValue, TProvider>"));
                continue;
            }

            foreach (var info in infos) {
                var valueFqn = info.Value.ToDisplayString(Fqn);
                var provider = TryMapScalar(info.Provider);
                if (TryMapScalar(info.Value) is not null)
                    diagnostics.Add(DiagnosticInfo.Create(InvalidConverter, location, converter.ToDisplayString(),
                        "'" + info.Value.ToDisplayString()
                            + "' is a built-in column type, which an assembly converter would change for every column and statement; declare the converter on the property"));
                else if (provider is null)
                    diagnostics.Add(DiagnosticInfo.Create(InvalidConverter, location, converter.ToDisplayString(),
                        "its column type '" + info.Provider.ToDisplayString() + "' is not a supported SQL column type"));
                else if (seen.TryGetValue(valueFqn, out var other))
                    diagnostics.Add(DiagnosticInfo.Create(InvalidConverter, location, converter.ToDisplayString(),
                        "the assembly declares two converters for '" + info.Value.ToDisplayString() + "' ('" + other
                        + "' and '" + converter.ToDisplayString() + "')"));
                else {
                    seen.Add(valueFqn, converter.ToDisplayString());
                    rules.Add(new TypeRuleModel(
                        valueFqn, ColumnKind.Converted, provider, info.Converter.ToDisplayString(Fqn), info.Value.IsValueType));
                }
            }
        }

        return new AssemblyConvertersModel(
            rules.OrderBy(static rule => rule.TypeFqn, StringComparer.Ordinal).ToEquatableArray(),
            diagnostics.ToImmutable().ToEquatableArray());
    }
}
