using System.Collections.Immutable;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Sql.Generators;

/// <summary>
/// Emits a sealed <c>{Type}SqlMapper : ISqlRowMapper&lt;T&gt;</c> per <c>[SqlRecord]</c> type
/// (ADR-0058): an <c>Ordinals</c> struct resolving column ordinals by name once per result set,
/// synchronous typed <c>GetFieldValue&lt;T&gt;</c> row reads (no boxing, no per-column await), typed
/// parameter binding, <c>TableName</c>/column constants, a static <c>Instance</c>, and one
/// per-assembly DI registration extension. There is deliberately no reflection twin: an unmapped type
/// is a compile error, never a silent runtime fallback.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed partial class SqlRecordMapperGenerator : IIncrementalGenerator {
    private const string SqlRecordAttributeName = "Elarion.Sql.SqlRecordAttribute";
    private const string SqlColumnAttributeName = "Elarion.Sql.SqlColumnAttribute";
    private const string SqlIgnoreAttributeName = "Elarion.Sql.SqlIgnoreAttribute";
    private const string SqlJsonAttributeName = "Elarion.Sql.SqlJsonAttribute";
    private const string SqlKeyAttributeName = "Elarion.Sql.SqlKeyAttribute";
    private const string SqlGeneratedAttributeName = "Elarion.Sql.SqlGeneratedAttribute";
    private const string SqlVersionAttributeName = "Elarion.Sql.SqlVersionAttribute";
    private const string SqlEnumAttributeName = "Elarion.Sql.SqlEnumAttribute";
    private const string SqlConverterAttributeName = "Elarion.Sql.SqlConverterAttribute";
    private const string SqlEmbeddedAttributeName = "Elarion.Sql.SqlEmbeddedAttribute";
    private const string SqlConverterInterfaceName = "Elarion.Sql.ISqlConverter`2";
    private const string ProtectedValueConverterName = "Elarion.Sql.ProtectedValueSqlConverter";
    private const string ProtectedValueName = "Elarion.Abstractions.Protection.ProtectedValue";
    private const string ProviderAttributeName = "Elarion.Sql.UseElarionSqlAttribute";
    private const string SqlArchiveAttributeName = "Elarion.Sql.SqlArchiveAttribute";

    private static readonly DiagnosticDescriptor UnsupportedPropertyType = new(
        "ELSQL001",
        "Unsupported SQL column type",
        "Property '{0}.{1}' of type '{2}' is not a supported SQL column type; use a supported primitive, an enum, "
        + "a type with a converter ([SqlConverter]), serialize it as JSON with [SqlJson], flatten it with [SqlEmbedded], "
        + "or exclude it with [SqlIgnore]",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor DuplicateColumnName = new(
        "ELSQL002",
        "Duplicate column name",
        "[SqlRecord] type '{0}' maps properties '{1}' and '{2}' to the same column name '{3}'",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor RequiredPropertyNotMapped = new(
        "ELSQL003",
        "Required property is excluded from mapping",
        "Required property '{0}.{1}' is excluded from mapping; the generated mapper could not construct "
        + "the row — map it or drop 'required'",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor NoMappedColumns = new(
        "ELSQL004",
        "[SqlRecord] type has no mapped columns",
        "[SqlRecord] type '{0}' has no mapped columns; a row type needs at least one readable, writable "
        + "property of a supported type",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor UnsupportedTypeShape = new(
        "ELSQL005",
        "Unsupported [SqlRecord] type shape",
        "[SqlRecord] type '{0}' must be a non-nested, non-generic, non-abstract class, record, or struct",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor NoUsableConstructor = new(
        "ELSQL006",
        "No usable constructor",
        "[SqlRecord] type '{0}' has no usable constructor: it needs an accessible parameterless constructor "
        + "with writable (set/init) mapped properties, or a constructor whose parameters match mapped "
        + "columns by name (a positional record's primary constructor qualifies)",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ColumnNotWritable = new(
        "ELSQL007",
        "Annotated property is not writable",
        "Property '{0}.{1}' carries a mapping attribute but has no accessible setter or initializer",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor NotPartial = new(
        "ELSQL010",
        "[SqlRecord] type must be partial",
        "[SqlRecord] type '{0}' must be declared 'partial' so the generated self-mapping members "
        + "(ISqlRecord<T>.SqlMapper, Table, Select) can be added; add the 'partial' modifier",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ReservedMemberName = new(
        "ELSQL011",
        "[SqlRecord] type declares a reserved member name",
        "[SqlRecord] type '{0}' declares a member named '{1}', which collides with a generated "
        + "self-mapping member (SqlMapper, Table, Select, SqlColumns, ByKey, ByKeys, Set, ForeignKeys, SortBy, TenantRows); rename it "
        + "(a mapped column can keep its SQL name via [SqlColumn])",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidKeyProperty = new(
        "ELSQL013",
        "Invalid [SqlKey] property",
        "[SqlKey] property '{0}.{1}' is {2}; a key is one mapped, non-null column that is not JSON or an array",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidVersionPlacement = new(
        "ELSQL014",
        "Invalid [SqlVersion] placement",
        "[SqlVersion] on '{0}.{1}' is not allowed: {2}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidVersionType = new(
        "ELSQL015",
        "Unsupported [SqlVersion] type",
        "[SqlVersion] property '{0}.{1}' of type '{2}' must be an int or a long the key statements increment, "
        + "or be marked [SqlGenerated] so the database maintains it",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidConverter = new(
        "ELSQL016",
        "Invalid SQL converter",
        "The converter '{0}' cannot be used: {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor VectorNeedsFloatArray = new(
        "ELSQL081",
        "A vector column is a float[]",
        "Property '{0}.{1}' of the type '{2}' names the database type '{3}'; a vector column is read and written as float[], "
        + "or as float[]? when it can be NULL",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor PostgreSqlOnly = new(
        "ELSQL017",
        "Column needs the PostgreSQL provider",
        "Property '{0}.{1}' {2}, which only PostgreSQL has; add [assembly: UseElarionSql(Provider = SqlProvider.Npgsql)], "
        + "or store the value another way on other databases (an array as [SqlJson])",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidEnumStorage = new(
        "ELSQL018",
        "Invalid [SqlEnum]",
        "[SqlEnum] on '{0}' is not allowed: {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidEmbedded = new(
        "ELSQL019",
        "Invalid flattened value object",
        "[SqlEmbedded] property '{0}.{1}' cannot be flattened: {2}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ConflictingMapping = new(
        "ELSQL020",
        "Conflicting mapping attributes",
        "Property '{0}.{1}' carries {2}, which exclude each other; keep one way to store the value",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    // The static members the generated ISqlRecord<T> partial adds to the row type. ByKey, ByKeys and Set are added to
    // a record with a key only, ForeignKeys to a record with a [SqlForeignKey], and SortBy to a record with a sortable
    // column (spec 0031), but all are reserved on every record, so that adding a key, a foreign key or a column never
    // turns a member of the record into an error (ADR-0137, ADR-0157). SqlColumns holds the column tokens (ADR-0159), and
    // TenantRows the current tenant's rows of a [SqlTenantScoped] record (ADR-0191).
    private static readonly string[] ReservedMemberNames =
        ["SqlMapper", "Table", "Select", "ByKey", "ByKeys", "Set", "ForeignKeys", "SqlColumns", "SortBy", "TenantRows"];

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var records = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                SqlRecordAttributeName,
                static (node, _) =>
                    node is ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax,
                static (ctx, _) => GetModel(ctx))
            .Where(static model => model is not null)
            .WithTrackingName("SqlRecords");

        // A compilation-derived scalar (value-equatable enum), so downstream nodes stay cached across
        // edits that do not change the assembly attribute (the KeysetGenerator provider precedent).
        var provider = context.CompilationProvider
            .Select(static (compilation, _) => ReadProvider(compilation));

        // The schema snapshot and the project's migration scripts (ADR-0150): the snapshot is read once, and is stale
        // when a script is not recorded in it with the same checksum.
        var snapshotFiles = context.AdditionalTextsProvider
            .Where(static file => IsSnapshotFile(file))
            .Select(static (file, cancellationToken) => (file.Path, file.GetText(cancellationToken)?.ToString()))
            .Collect();
        var scripts = context.AdditionalTextsProvider
            .Where(static file => IsMigrationScript(file))
            .Select(static (file, cancellationToken) => ReadScript(file, cancellationToken))
            .Collect();
        var snapshot = snapshotFiles.Combine(scripts)
            .Select(static (pair, _) => ReadSnapshot(pair.Left, pair.Right));
        var schema = snapshot
            .Select(static (input, _) => input.Schema)
            .WithTrackingName("SqlSchemaSnapshot");
        var described = snapshot
            .Select(static (input, _) => input.Statements)
            .WithTrackingName("SqlDescribedStatements");

        // The read surfaces of other modules (ADR-0171): a read of one the drift check cannot see is an error.
        var surfaces = CollectReadSurfaces(context);

        // The statements of the row records from a statement (ADR-0176), their texts resolved against every record.
        var rowStatements = records.Collect()
            .Select(static (models, _) => ResolveRowStatements(models!))
            .WithTrackingName("SqlRowStatements");

        // Each record with the schema applied: a record from the schema or a statement gets its properties, every record
        // its check.
        var completed = records.Combine(schema).Combine(provider).Combine(surfaces).Combine(rowStatements.Combine(described))
            .Select(static (pair, _) => {
                var (((model, input), sqlProvider), surface) = pair.Left;
                var (rows, statements) = pair.Right;
                var record = model! with {
                    ReadSurface = surface.ForeignSurface(model!.Namespace, SqlRelationScanner.ParseRelation(model.TableName))
                };
                var checkedRecord = record.FromStatement is null
                    ? Complete(record, input, sqlProvider, surface.Strict)
                    : CompleteFromStatement(record, input, rows, statements, sqlProvider);
                return (SqlRecordModel?)CompleteTenant(CompleteArchive(checkedRecord, input));
            })
            .WithTrackingName("SqlRecordsChecked");

        context.RegisterSourceOutput(completed.Combine(provider), static (spc, pair) => {
            var model = pair.Left!;
            foreach (var diagnostic in model.Diagnostics) spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            if (model.Emit && model.GeneratedProperties.Count > 0) EmitSchemaProperties(spc, model);

            if (model.Emit) EmitMapper(spc, model, pair.Right);

            if (model.EmitSelfMapping) EmitSelfMapping(spc, model, pair.Right);

            if (model.EmitSelfMapping && model.ArchiveTable is not null) EmitArchive(spc, model);
        });

        // The foreign keys (ADR-0157): resolved against every record of the project, because a parent's key may come
        // from the snapshot, and only for the records that declare one, so the others stay cached on their own.
        var foreignKeys = completed
            .Where(static model => model is { EmitSelfMapping: true, ForeignKeys.Count: > 0 })
            .Combine(completed.Collect())
            .Combine(schema)
            .Combine(provider)
            .Select(static (pair, _) =>
                ResolveForeignKeys(pair.Left.Left.Left!, pair.Left.Left.Right, pair.Left.Right, pair.Right))
            .WithTrackingName("SqlForeignKeys");
        context.RegisterSourceOutput(foreignKeys, static (spc, output) => EmitForeignKeys(spc, output));

        context.RegisterSourceOutput(schema, static (spc, input) => {
            foreach (var diagnostic in input.Diagnostics) spc.ReportDiagnostic(diagnostic.ToDiagnostic());
        });

        // The assembly's own converter declarations: registered for interpolated statements whether or not a record
        // uses them, and checked once here rather than once per record.
        var assemblyRules = context.CompilationProvider
            .Select(static (compilation, _) => ReadAssemblyConverters(compilation))
            .WithTrackingName("SqlAssemblyConverters");

        var declaredEnums = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                SqlEnumAttributeName,
                static (node, _) => node is EnumDeclarationSyntax,
                static (ctx, _) => ReadDeclaredEnum(ctx))
            .Where(static model => model is not null)
            .Collect()
            .WithTrackingName("SqlDeclaredEnums");

        // The fixed-text statements (ADR-0159): each checked against its description in the snapshot, and all of them
        // registered for 'db snapshot' to describe.
        // The declared queries (ADR-0194): their bodies, and their texts as fixed-text statements.
        var queries = InitializeDeclaredQueries(context);
        InitializeStatements(context, completed, schema, described, surfaces, rowStatements, queries);

        // The tenant-scoped tables, for the row-level security policies db migrate keeps (ADR-0190).
        InitializeTenancy(context, completed);

        // The resource filters: which rows of a record a caller may access (ADR-0287).
        InitializeResourceFilters(context, completed);

        var registration = completed.Collect().WithTrackingName("SqlMapperRegistration");
        var assemblyName =
            context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName ?? "");
        // The conversions declared queries use, registered with the records' (spec 0047), so a value read or bound only
        // by a declared query converts as a record's column of its type does.
        var queryRules = queries
            .Select(static (query, _) => new QueryRulesModel(query.TypeRules, query.TextEnums))
            .Collect()
            .WithTrackingName("SqlDeclaredQueryRules");
        context.RegisterSourceOutput(
            registration.Combine(assemblyRules).Combine(declaredEnums).Combine(queryRules).Combine(assemblyName), static (spc, pair) => {
                var (((models, assembly), enums), queryRules) = pair.Left;
                foreach (var diagnostic in assembly.Diagnostics) spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                foreach (var declared in enums)
                foreach (var diagnostic in declared!.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                EmitRegistration(spc, models, pair.Right);
                EmitValues(spc, models, assembly, enums, queryRules, pair.Right);
            });
    }

    /// <summary>The conversions one declared query uses.</summary>
    private sealed record QueryRulesModel(EquatableArray<TypeRuleModel> Rules, EquatableArray<TextEnumModel> TextEnums);

    private enum SqlProviderKind {
        Portable,
        Npgsql
    }

    private enum ColumnKind {
        Scalar,
        // An enum stored as its number.
        Enum,
        // An enum stored as its name.
        EnumText,
        // A type with an ISqlConverter.
        Converted,
        Json,
        // A PostgreSQL array; its elements are one of the kinds above but Json.
        Array
    }

    private enum CollectionShape {
        None,
        Array,
        List,
        ReadOnlyList
    }

    private sealed record ColumnModel(
        // The record's property; for a column of a flattened value object, the flattened property.
        string PropertyName,
        // The identifier of the column's constant and ordinal: the property, or the property and the member.
        string Name,
        string ColumnName,
        ColumnKind Kind,
        // The T of reader.GetFieldValue<T>: what the provider reads. "string" for JSON and text enums, the
        // provider's array type for an array.
        string ReadTypeFqn,
        // The value's own type, not nullable: the enum, the converted type, the JSON type, the scalar; for an array
        // the collection type.
        string ValueTypeFqn,
        bool IsNullable,
        bool IsValueType,
        // Position of the matching primary-constructor parameter; -1 = set via object initializer.
        int CtorPosition,
        // The property's declared type, fully qualified with its nullability (the parameter type of ByKey and Set).
        string PropertyTypeFqn,
        bool IsKey,
        bool IsGenerated,
        bool IsVersion) {
        // The converter of a Converted column, or of the elements of an array.
        public string? ConverterFqn { get; init; }

        // The method that reads the text of an EnumText column (or element), and the one that writes it.
        public string? EnumFromText { get; init; }

        public string? EnumToText { get; init; }

        // An array's elements: their kind (Scalar, Enum, EnumText, Converted), their provider and their own type.
        public ColumnKind ElementKind { get; init; }

        public string? ElementReadFqn { get; init; }

        public string? ElementValueFqn { get; init; }

        public CollectionShape Shape { get; init; }

        // Provider types of the parameter under Npgsql: an NpgsqlDbType member, or a data type name.
        public string? NpgsqlDbType { get; init; }

        public string? DataTypeName { get; init; }

        // A column of a flattened value object: the value object's property, its constructor position in the
        // value object (-1 = object initializer), and the value object's type and nullability.
        public string? MemberName { get; init; }

        public int MemberCtorPosition { get; init; } = -1;

        public string? GroupTypeFqn { get; init; }

        public bool GroupIsNullable { get; init; }

        public bool GroupIsValueType { get; init; }

        // Where the drift check reports a problem of the column: its property.
        public LocationInfo Location { get; init; }

        // Whether the property is declared nullable (an annotated reference type or Nullable<T>), not merely oblivious.
        public bool IsDeclaredNullable { get; init; }

        // The column's type in a PostgreSQL schema snapshot, which the COPY writer writes the value as (ADR-0174).
        public string? SnapshotType { get; init; }

        // Whether ColumnName is the property's name in snake_case, not one [SqlColumn] gives: a record whose columns come
        // from the snapshot maps such a property by the snapshot's names instead (ADR-0185).
        public bool NameFromProperty { get; init; }

        // The column as SQL text names it: bare, or double-quoted when its real spelling needs it (ADR-0185).
        public string SqlName => SqlNames.Quote(ColumnName);

        // The name of the parameter that binds the column's value.
        public string Parameter => SqlNames.Parameter(ColumnName);
    }

    /// <summary>
    /// How the assembly stores a type in an interpolated statement: the conversion registered for it when the
    /// assembly loads. Kind is Converted, Enum or EnumText.
    /// </summary>
    /// <summary>
    /// How a type binds and reads in a hand-written statement. A value type registers with <c>RegisterValue</c>, which
    /// also reads its nullable form (spec 0048).
    /// </summary>
    private sealed record TypeRuleModel(
        string TypeFqn, ColumnKind Kind, string ProviderFqn, string? ConverterFqn, bool IsValueType);

    /// <summary>An enum stored as text somewhere in the assembly: its members, first name of each value first.</summary>
    private sealed record TextEnumModel(
        string TypeFqn,
        string FromTextMethod,
        EquatableArray<string> Names,
        EquatableArray<string> WrittenNames);

    /// <summary>An enum type that declares its storage with <c>[SqlEnum]</c>, or the diagnostic that refuses it.</summary>
    private sealed record DeclaredEnumModel(
        TypeRuleModel? Rule,
        TextEnumModel? Text,
        EquatableArray<DiagnosticInfo> Diagnostics);

    private sealed record AssemblyConvertersModel(
        EquatableArray<TypeRuleModel> Rules,
        EquatableArray<DiagnosticInfo> Diagnostics);

    private sealed partial record SqlRecordModel(
        string Namespace,
        string TypeName,
        string TypeFqn,
        string MapperName,
        string HintName,
        string Accessibility,
        string TypeKeyword,
        bool IsPartial,
        string TableName,
        string SelectSql,
        bool Emit,
        bool EmitSelfMapping,
        bool RequiresJson,
        // Whether the record has a valid key and so gets the key statements (ADR-0137).
        bool HasKey,
        bool IsValueTypeRecord,
        EquatableArray<ColumnModel> Columns,
        EquatableArray<DiagnosticInfo> Diagnostics) {
        public EquatableArray<TypeRuleModel> TypeRules { get; init; } = EquatableArray<TypeRuleModel>.Empty;

        public EquatableArray<TextEnumModel> TextEnums { get; init; } = EquatableArray<TextEnumModel>.Empty;

        // The schema snapshot's part (ADR-0150): whether [SqlRecord] names the table, whether the record is from the
        // schema and the columns it omits, the names of the type's members (a generated property must not collide with
        // one), where the type is declared, and the properties written for a record from the schema.
        public bool TableExplicit { get; init; }

        public bool FromSchema { get; init; }

        // A row record from a statement (ADR-0176): the static member that builds the statement, and the statement's parts.
        public string? FromStatement { get; init; }

        public EquatableArray<StatementPart> StatementParts { get; init; } = EquatableArray<StatementPart>.Empty;

        // Whether the member that builds the statement, or a type around it, suppresses ELSQL068 (ADR-0190).
        public bool StatementAcrossTenants { get; init; }

        public EquatableArray<string> Omit { get; init; } = EquatableArray<string>.Empty;

        public EquatableArray<string> MemberNames { get; init; } = EquatableArray<string>.Empty;

        public LocationInfo Location { get; init; }

        public EquatableArray<GeneratedPropertyModel> GeneratedProperties { get; init; } =
            EquatableArray<GeneratedPropertyModel>.Empty;

        // The archive table of a record with [SqlArchive] (ADR-0155), null without one or when the record cannot have
        // one; and the days an archived row is kept, 0 for as long as no statement deletes it.
        public string? ArchiveTable { get; init; }

        public int ArchiveRetentionDays { get; init; }

        // The properties marked [SqlForeignKey] (ADR-0157), resolved against their parents once every record is complete.
        public EquatableArray<ForeignKeyDeclaration> ForeignKeys { get; init; } =
            EquatableArray<ForeignKeyDeclaration>.Empty;

        // The unique constraints [SqlUnique] maps to declared errors (ADR-0173), in the order of the result's cases.
        public EquatableArray<UniqueMappingModel> UniqueMappings { get; init; } =
            EquatableArray<UniqueMappingModel>.Empty;

        // The relation the record maps when it is on another module's read surface (ADR-0171), and that module.
        public SurfaceRelation? ReadSurface { get; init; }
    }

    private static string TypeKeyword(INamedTypeSymbol type) {
        return (type.IsRecord, type.TypeKind) switch {
            (true, TypeKind.Struct) => "record struct",
            (true, _) => "record",
            (_, TypeKind.Struct) => "struct",
            _ => "class"
        };
    }

    private static bool IsDeclaredPartial(INamedTypeSymbol type) {
        foreach (var reference in type.DeclaringSyntaxReferences)
            if (reference.GetSyntax() is TypeDeclarationSyntax declaration
                && declaration.Modifiers.Any(static m =>
                    m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PartialKeyword)))
                return true;

        return false;
    }

    private static SqlProviderKind ReadProvider(Compilation compilation) {
        foreach (var attribute in compilation.Assembly.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != ProviderAttributeName) continue;

            foreach (var argument in attribute.NamedArguments)
                if (argument.Key == "Provider" && argument.Value.Value is int value && value == 1)
                    return SqlProviderKind.Npgsql;
        }

        return SqlProviderKind.Portable;
    }

    private static SqlRecordModel? GetModel(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type) return null;

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : "";
        var typeName = type.Name;
        var typeFqn = type.ToDisplayString(fmt);
        var mapperName = typeName + "SqlMapper";
        var hintName = HintNames.Sanitize(ns.Length == 0 ? typeName : ns + "." + typeName);
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();

        string? tableName = null;
        if (ctx.Attributes.Length > 0 && ctx.Attributes[0].ConstructorArguments.Length > 0
                                      && ctx.Attributes[0].ConstructorArguments[0].Value is string explicitTable)
            // The name's real spelling, as SQL text: quoted where it needs to be (ADR-0185).
            tableName = SqlNames.Relation(explicitTable);

        var fromSchema = false;
        string? fromStatement = null;
        var omit = ImmutableArray<string>.Empty;
        if (ctx.Attributes.Length > 0)
            foreach (var argument in ctx.Attributes[0].NamedArguments)
                if (argument.Key == "FromSchema" && argument.Value.Value is true)
                    fromSchema = true;
                else if (argument.Key == "FromStatement" && argument.Value.Value is string member)
                    fromStatement = member;
                else if (argument.Key == "Omit" && !argument.Value.IsNull)
                    omit = argument.Value.Values.Select(static value => value.Value as string).OfType<string>().ToImmutableArray();

        var accessibility = type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        var (archiveTable, archiveRetentionDays) = ReadArchive(type, tableName ?? ToSnakeCase(typeName));

        if (type.ContainingType is not null || type.IsGenericType || type.IsAbstract
            || type.TypeKind is not (TypeKind.Class or TypeKind.Struct)
            || type.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)) {
            diagnostics.Add(DiagnosticInfo.Create(UnsupportedTypeShape, LocationInfo.From(type), typeFqn));
            return Invalid();
        }

        var rules = TypeRules.Read(ctx.SemanticModel.Compilation);
        var keyDiagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var columns = CollectColumns(type, rules, diagnostics, keyDiagnostics);
        // A record from the schema or from a statement may declare nothing: its columns come from the snapshot
        // (ADR-0150, ADR-0176).
        if (columns.Count == 0 && diagnostics.Count == 0 && !fromSchema && fromStatement is null)
            diagnostics.Add(DiagnosticInfo.Create(NoMappedColumns, LocationInfo.From(type), typeFqn));

        if (diagnostics.Count > 0) return Invalid();

        var statementParts = EquatableArray<StatementPart>.Empty;
        if (fromStatement is not null) {
            var problem = ReadRowStatement(type, fromStatement, tableName, fromSchema, columns, ctx.SemanticModel.Compilation,
                out statementParts);
            if (problem is not null) {
                diagnostics.Add(DiagnosticInfo.Create(RowStatementInvalid, LocationInfo.From(type), typeFqn, problem));
                return Invalid();
            }
        }

        var bound = BindConstructor(type, columns);
        if (bound is null) {
            diagnostics.Add(DiagnosticInfo.Create(NoUsableConstructor, LocationInfo.From(type), typeFqn));
            return Invalid();
        }

        // Key and version errors fail the build but keep the mapper: the record is emitted without key
        // statements, so the rest of the code that uses it keeps compiling while the author fixes the attribute.
        CheckVersion(type, bound, keyDiagnostics);
        diagnostics.AddRange(keyDiagnostics);
        var uniqueMappings = ReadUniqueMappings(type, ctx.SemanticModel.Compilation, diagnostics);
        var hasKey = keyDiagnostics.Count == 0 && bound.Any(static column => column.IsKey);

        var resolvedTable = tableName ?? ToSnakeCase(typeName);
        var selectSql = "SELECT " + string.Join(", ", bound.Select(static c => c.SqlName)) + " FROM " +
                        resolvedTable;

        // Self-mapping (ISqlRecord<T>) needs a partial to add the static members and no member-name
        // collision. Either failure is an error, but the mapper still emits, so the explicit-mapper
        // escape hatch keeps working while the author applies the one-keyword / rename fix.
        var isPartial = IsDeclaredPartial(type);
        if (!isPartial) diagnostics.Add(DiagnosticInfo.Create(NotPartial, LocationInfo.From(type), typeFqn));

        var hasReservedCollision = false;
        foreach (var reserved in ReservedMemberNames)
            if (!type.GetMembers(reserved).IsEmpty) {
                hasReservedCollision = true;
                diagnostics.Add(DiagnosticInfo.Create(ReservedMemberName, LocationInfo.From(type), typeFqn, reserved));
            }

        return new SqlRecordModel(
            ns,
            typeName,
            typeFqn,
            mapperName,
            hintName,
            accessibility,
            TypeKeyword(type),
            isPartial,
            resolvedTable,
            selectSql,
            true,
            isPartial && !hasReservedCollision,
            bound.Any(static column => column.Kind == ColumnKind.Json),
            hasKey,
            type.IsValueType,
            bound.ToEquatableArray(),
            diagnostics.ToImmutable().ToEquatableArray()) {
            TypeRules = rules.UsedRules(),
            TextEnums = rules.UsedTextEnums(),
            TableExplicit = tableName is not null,
            FromSchema = fromSchema,
            FromStatement = fromStatement,
            StatementParts = statementParts,
            StatementAcrossTenants = fromStatement is not null
                                     && SuppressesTenantCheck(type.GetMembers(fromStatement).FirstOrDefault() ?? type),
            Omit = omit.ToEquatableArray(),
            MemberNames = MemberNamesOf(type),
            Location = LocationInfo.From(type),
            ArchiveTable = archiveTable,
            ArchiveRetentionDays = archiveRetentionDays,
            ForeignKeys = ReadForeignKeys(type),
            UniqueMappings = uniqueMappings,
            TenantDeclaration = ReadTenantScoped(type)
        };

        SqlRecordModel Invalid() {
            return new SqlRecordModel(
                ns, typeName, typeFqn, mapperName, hintName, accessibility, TypeKeyword(type), IsDeclaredPartial(type),
                tableName ?? ToSnakeCase(typeName), "",
                false, false, false, false, type.IsValueType, EquatableArray<ColumnModel>.Empty,
                diagnostics.ToImmutable().ToEquatableArray());
        }
    }

    /// <summary>The names of the members of a type and its bases, sorted, for the properties of a record from the schema.</summary>
    private static EquatableArray<string> MemberNamesOf(INamedTypeSymbol type) {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
            foreach (var member in current.GetMembers())
                if (member.CanBeReferencedByName)
                    names.Add(member.Name);

        return names.ToImmutableArray().ToEquatableArray();
    }

    /// <summary>Candidate properties in declaration order, base types first; overrides replace in place.</summary>
    private static List<ColumnModel> CollectColumns(
        INamedTypeSymbol type, TypeRules rules, ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        ImmutableArray<DiagnosticInfo>.Builder keyDiagnostics) {
        // Each property maps to one column, or to several when it is flattened; an override replaces them all.
        var properties = new List<(string Name, List<ColumnModel> Columns)>();
        var typeFqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        foreach (var property in CandidateProperties(type)) {
            var attributes = PropertyAttributes.Read(property);

            if (attributes.IsIgnored) {
                if (attributes.IsKey)
                    keyDiagnostics.Add(DiagnosticInfo.Create(
                        InvalidKeyProperty, LocationInfo.From(property), typeFqn, property.Name, "marked [SqlIgnore]"));

                if (property.IsRequired)
                    diagnostics.Add(DiagnosticInfo.Create(
                        RequiredPropertyNotMapped, LocationInfo.From(property), typeFqn, property.Name));

                RemoveOverridden(property.Name);
                continue;
            }

            var isWritable = property.SetMethod is
                { DeclaredAccessibility: Accessibility.Public or Accessibility.Internal };
            if (!isWritable && !HasMatchingConstructorParameter(type, property)) {
                // Derived members (computed flags per the state-record convention) skip silently —
                // unless the author explicitly asked for mapping.
                if (attributes.HasMappingAttribute)
                    diagnostics.Add(DiagnosticInfo.Create(
                        ColumnNotWritable, LocationInfo.From(property), typeFqn, property.Name));
                else if (property.IsRequired)
                    diagnostics.Add(DiagnosticInfo.Create(
                        RequiredPropertyNotMapped, LocationInfo.From(property), typeFqn, property.Name));

                RemoveOverridden(property.Name);
                continue;
            }

            var mapped = attributes.IsEmbedded
                ? MapEmbedded(property, attributes, typeFqn, rules, diagnostics, keyDiagnostics)
                : MapColumn(property, attributes, typeFqn, rules, diagnostics, keyDiagnostics);
            if (mapped is null) {
                RemoveOverridden(property.Name);
                continue;
            }

            var propertyLocation = LocationInfo.From(property);
            mapped = mapped.Select(column => column with { Location = propertyLocation }).ToList();
            var index = properties.FindIndex(entry => entry.Name == property.Name);
            if (index >= 0)
                properties[index] = (property.Name, mapped);
            else
                properties.Add((property.Name, mapped));
        }

        var columns = properties.SelectMany(static entry => entry.Columns).ToList();

        // Duplicate column names across distinct properties fail loud (silent last-wins would corrupt reads).
        for (var i = 0; i < columns.Count; i++)
        for (var j = i + 1; j < columns.Count; j++)
            if (string.Equals(columns[i].ColumnName, columns[j].ColumnName, StringComparison.Ordinal))
                diagnostics.Add(DiagnosticInfo.Create(
                    DuplicateColumnName, LocationInfo.From(type),
                    typeFqn, Describe(columns[i]), Describe(columns[j]), columns[i].ColumnName));

        return columns;

        void RemoveOverridden(string propertyName) {
            // An override in a derived type re-evaluates the member; if it is now excluded, drop the
            // base entry so base and derived agree.
            properties.RemoveAll(entry => entry.Name == propertyName);
        }

        static string Describe(ColumnModel column) {
            return column.MemberName is null ? column.PropertyName : column.PropertyName + "." + column.MemberName;
        }
    }

    /// <summary>The readable instance properties of a type and its bases, base types first.</summary>
    private static IEnumerable<IPropertySymbol> CandidateProperties(INamedTypeSymbol type) {
        var hierarchy = new List<INamedTypeSymbol>();
        for (var current = type;
             current is not null && current.SpecialType != SpecialType.System_Object
                                 && current.SpecialType != SpecialType.System_ValueType;
             current = current.BaseType)
            hierarchy.Insert(0, current);

        foreach (var declaring in hierarchy)
        foreach (var member in declaring.GetMembers())
            if (member is IPropertySymbol {
                    IsStatic: false, IsIndexer: false, ExplicitInterfaceImplementations.Length: 0,
                    GetMethod.DeclaredAccessibility: Accessibility.Public or Accessibility.Internal
                } property)
                yield return property;
    }

    /// <summary>One property, one column: its type resolved by the rules of the property and the assembly.</summary>
    private static List<ColumnModel>? MapColumn(
        IPropertySymbol property, PropertyAttributes attributes, string typeFqn, TypeRules rules,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics, ImmutableArray<DiagnosticInfo>.Builder keyDiagnostics) {
        if (attributes.Conflict() is { } conflict) {
            diagnostics.Add(DiagnosticInfo.Create(
                ConflictingMapping, LocationInfo.From(property), typeFqn, property.Name, conflict));
            return null;
        }

        var columnName = attributes.ColumnName ?? ToSnakeCase(property.Name);
        var column = MapValue(property.Type, property.Name, property.Name, columnName, property.Name,
            LocationInfo.From(property), attributes, typeFqn, rules, diagnostics, allowArray: true, allowJson: true);
        if (column is null) return null;

        if (attributes.IsKey) {
            // Nullable means declared nullable: an oblivious reference type reads defensively as nullable
            // but is not refused as a key.
            var declaredNullable =
                property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
                || property.Type.NullableAnnotation == NullableAnnotation.Annotated;
            var reason = declaredNullable ? "nullable"
                : column.Kind == ColumnKind.Json ? "marked [SqlJson]"
                : column.Kind == ColumnKind.Array ? "an array"
                // Two protections of one plaintext differ, so a protected column identifies no row (spec 0056).
                : property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?')
                  == "global::" + ProtectedValueName ? "a protected column (ProtectedValue)"
                : null;
            if (reason is not null)
                keyDiagnostics.Add(DiagnosticInfo.Create(
                    InvalidKeyProperty, LocationInfo.From(property), typeFqn, property.Name, reason));
        }

        return [
            column with {
                PropertyTypeFqn = property.Type.ToDisplayString(PropertyTypeFormat),
                IsDeclaredNullable =
                    property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
                    || property.Type.NullableAnnotation == NullableAnnotation.Annotated,
                IsKey = attributes.IsKey,
                IsGenerated = attributes.IsGenerated,
                IsVersion = attributes.IsVersion,
                NameFromProperty = attributes.ColumnName is null
            }
        ];
    }

    // The declared type with its nullable annotation, fully qualified: the parameter type of ByKey and Set.
    private static readonly SymbolDisplayFormat PropertyTypeFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// The rules of a version (ADR-0137): one per record, on a record with a key, not on a key property (ELSQL014);
    /// an int or a long unless the database maintains it (ELSQL015).
    /// </summary>
    private static void CheckVersion(
        INamedTypeSymbol type, List<ColumnModel> columns, ImmutableArray<DiagnosticInfo>.Builder keyDiagnostics) {
        var typeFqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var hasKey = columns.Any(static column => column.IsKey);
        var versions = columns.Where(static column => column.IsVersion).ToList();
        if (versions.Count == 0) return;

        foreach (var version in versions) {
            var location = LocationInfo.From((ISymbol?)FindProperty(type, version.PropertyName) ?? type);
            if (!hasKey)
                keyDiagnostics.Add(DiagnosticInfo.Create(
                    InvalidVersionPlacement, location, typeFqn, version.PropertyName,
                    "the record has no [SqlKey]"));
            else if (version.IsKey)
                keyDiagnostics.Add(DiagnosticInfo.Create(
                    InvalidVersionPlacement, location, typeFqn, version.PropertyName,
                    "a key property cannot be the version"));
            else if (versions.Count > 1)
                keyDiagnostics.Add(DiagnosticInfo.Create(
                    InvalidVersionPlacement, location, typeFqn, version.PropertyName,
                    "a record has at most one [SqlVersion] property"));

            var isCounter = version is { Kind: ColumnKind.Scalar, IsNullable: false, ReadTypeFqn: "int" or "long" };
            if (!isCounter && !version.IsGenerated)
                keyDiagnostics.Add(DiagnosticInfo.Create(
                    InvalidVersionType, location, typeFqn, version.PropertyName, version.PropertyTypeFqn));
        }
    }

    private static IPropertySymbol? FindProperty(INamedTypeSymbol type, string name) {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers(name))
                if (member is IPropertySymbol property)
                    return property;

        return null;
    }

    private static bool HasMatchingConstructorParameter(INamedTypeSymbol type, IPropertySymbol property) {
        foreach (var constructor in type.InstanceConstructors)
        foreach (var parameter in constructor.Parameters)
            if (string.Equals(parameter.Name, property.Name, StringComparison.OrdinalIgnoreCase)
                && SymbolEqualityComparer.Default.Equals(parameter.Type, property.Type))
                return true;

        return false;
    }

    /// <summary>
    /// Chooses the construction strategy: object initializer when a parameterless constructor exists and
    /// every mapped property is writable, else the constructor whose parameters all match mapped properties
    /// by name (positional records). Returns null when neither applies. The columns of a flattened property share
    /// its position.
    /// </summary>
    private static List<ColumnModel>? BindConstructor(INamedTypeSymbol type, List<ColumnModel> columns) {
        var writable = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var column in columns) writable[column.PropertyName] = IsWritable(type, column.PropertyName);

        var accessibleCtors = type.InstanceConstructors
            .Where(static ctor => ctor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal)
            .ToList();

        var hasParameterless = accessibleCtors.Any(static ctor => ctor.Parameters.Length == 0)
                               || (type.IsValueType && accessibleCtors.Count == 0);
        if (hasParameterless && columns.All(column => writable[column.PropertyName])) return columns;

        // Positional path: every constructor parameter must match a mapped property (name,
        // case-insensitive + identical type); prefer the widest such constructor.
        foreach (var ctor in accessibleCtors.OrderByDescending(static ctor => ctor.Parameters.Length)) {
            if (ctor.Parameters.Length == 0) continue;

            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            var matched = true;
            for (var i = 0; i < ctor.Parameters.Length; i++) {
                var parameter = ctor.Parameters[i];
                var column = columns.FirstOrDefault(c =>
                    string.Equals(c.PropertyName, parameter.Name, StringComparison.OrdinalIgnoreCase));
                var property = column is null ? null : FindProperty(type, column.PropertyName);
                if (column is null || property is null
                                   || !SymbolEqualityComparer.Default.Equals(parameter.Type, property.Type)) {
                    matched = false;
                    break;
                }

                positions[column.PropertyName] = i;
            }

            if (!matched) continue;

            // Columns not covered by the constructor still need a writable property.
            if (columns.Any(column =>
                    !positions.ContainsKey(column.PropertyName) && !writable[column.PropertyName])) continue;

            return [
                .. columns.Select(column =>
                    positions.TryGetValue(column.PropertyName, out var position)
                        ? column with { CtorPosition = position }
                        : column)
            ];
        }

        return null;

        static bool IsWritable(INamedTypeSymbol type, string propertyName) {
            return FindProperty(type, propertyName)?.SetMethod is
                { DeclaredAccessibility: Accessibility.Public or Accessibility.Internal };
        }
    }

    /// <summary>PascalCase → snake_case, System.Text.Json <c>SnakeCaseLower</c>-style ("OrderID" → "order_id").</summary>
    private static string ToSnakeCase(string name) {
        var builder = new System.Text.StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++) {
            var c = name[i];
            if (char.IsUpper(c)) {
                var boundary = i > 0 && (
                    char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                                              || (i + 1 < name.Length && char.IsLower(name[i + 1]) &&
                                                  char.IsUpper(name[i - 1])));
                if (boundary) builder.Append('_');

                builder.Append(char.ToLowerInvariant(c));
            }
            else {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
