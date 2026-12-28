using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Emits a per-module <c>Microsoft.Extensions.Validation</c> <c>IValidatableInfoResolver</c> for the module's
/// handler request types (ADR-0027). Request types are discovered structurally from the handlers' declared
/// <c>IHandler&lt;TRequest, TResponse&gt;</c> interface — no extra attribute — and their type graphs are walked
/// for <c>System.ComponentModel.DataAnnotations</c> validation attributes (or <c>IValidatableObject</c>) via the
/// shared <see cref="ValidatableTypeWalker"/>, the same computation <see cref="HandlerRegistrationGenerator"/>
/// uses to auto-attach the framework <c>ValidationDecorator</c>.
/// <para>
/// The emitted <c>ValidatableTypeInfo</c>/<c>ValidatablePropertyInfo</c> subclasses return <b>cached,
/// constant-constructed attribute arrays</b> — every attribute is reconstructed from its compile-time
/// <c>AttributeData</c> as typed literals, so no runtime attribute reflection remains (unlike Microsoft's
/// bundled generator). Registration flows through the module's gated <c>ConfigureDefaultServices</c> hook
/// (<c>AddValidators</c>), so a disabled module contributes no validation metadata.
/// </para>
/// <para>
/// Microsoft.Extensions.Validation 11 does not expose its walker base classes (its own generator compiles the
/// walker into each application), so the emitted info subclasses derive from the copy <c>Elarion.Validation</c>
/// carries as <c>Elarion.Validation.Metadata</c> and implement the split
/// <c>IValidatableTypeInfo</c>/<c>IValidatableParameterInfo</c> resolver contract.
/// </para>
/// <para>
/// A type marked <c>[ValidationRoot]</c> (validated outside a handler request) is a root too, of the module whose
/// namespace contains it, matched by metadata name like every other Abstractions attribute; so is a type that carries
/// an attribute whose class is marked <c>[ValidationRoot]</c>, such as <c>[SpreadsheetRecord]</c>. One that carries
/// validation attributes outside every module's namespace would be validated by nothing, reported as
/// <c>ELVAL004</c>.
/// </para>
/// <para>
/// So is a record that is the value of a <c>[Setting]</c>, whose limits every write of the setting checks: of the module
/// that declares the setting.
/// </para>
/// <para>
/// Generation is conditional on the compilation referencing <c>Elarion.Validation</c>. When validatable request
/// types exist without that reference, the attributes would be documented in the exported schemas but silently
/// unenforced — reported as <c>ELVAL002</c> so it is a visible choice; likewise for a validatable
/// <c>[ValidationRoot]</c> type.
/// </para>
/// <para>
/// Runs wherever generation is on: every assembly that references the Elarion package, unless its
/// <c>ElarionGeneration</c> build property is <c>false</c> (ADR-0152).
/// </para>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ValidationResolverGenerator : IIncrementalGenerator {

    /// <summary>The reference probe: present only when the compilation references <c>Elarion.Validation</c>.</summary>
    private const string ElarionValidationExtensionsMetadataName =
        "Microsoft.Extensions.DependencyInjection.ElarionValidationServiceCollectionExtensions";

    private const string ValidationRootAttributeMetadataName =
        "Elarion.Abstractions.Validation.ValidationRootAttribute";

    private const string ValidationAttributeFqn =
        "global::System.ComponentModel.DataAnnotations.ValidationAttribute";

    /// <summary>The validation contracts and walker base classes the emitted resolver binds against.</summary>
    private sealed record ApiShape(
        string TypeInfoContractFqn,
        string ParameterInfoContractFqn,
        string TypeInfoBaseFqn,
        string PropertyInfoBaseFqn) {
        /// <summary>Microsoft.Extensions.Validation 11: split info contracts and Elarion's copy of the walker.</summary>
        public static readonly ApiShape Current = new(
            "global::Microsoft.Extensions.Validation.IValidatableTypeInfo",
            "global::Microsoft.Extensions.Validation.IValidatableParameterInfo",
            "global::Elarion.Validation.Metadata.ValidatableTypeInfo",
            "global::Elarion.Validation.Metadata.ValidatablePropertyInfo");
    }

    private static readonly DiagnosticDescriptor ValidationNotEnforcedDescriptor = new(
        "ELVAL002",
        "Validation attributes are not enforced without Elarion.Validation",
        "Handler '{0}' has request type '{1}' carrying validation attributes, but the compilation does not "
        + "reference Elarion.Validation, so the constraints appear in exported schemas but are not enforced at "
        + "run time; reference Elarion.Validation",
        "Elarion.Abstractions.Validation",
        DiagnosticSeverity.Error,
        true);

    // Same id and title as ValidationNotEnforcedDescriptor: one rule, worded for a root that has no handler.
    private static readonly DiagnosticDescriptor RootValidationNotEnforcedDescriptor = new(
        "ELVAL002",
        "Validation attributes are not enforced without Elarion.Validation",
        "Validation root '{0}' carries validation attributes, but the compilation does not reference "
        + "Elarion.Validation, so no validation metadata is generated for it; reference Elarion.Validation",
        "Elarion.Abstractions.Validation",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor RootOutsideModulesDescriptor = new(
        "ELVAL004",
        "Validation root is not in any module",
        "'{0}' carries validation attributes, but {1} lies outside the namespace of every module, so no "
        + "module registers validation metadata for it; move {1} into the namespace of the module that validates it",
        "Elarion.Abstractions.Validation",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor AsyncValidationBeforeTransactionDescriptor = new(
        "ELVAL003",
        "Asynchronous request validation runs before the transaction",
        "Handler '{0}' validates request type '{1}' asynchronously ({2}); this runs in the validation decorator before "
        + "the handler's transaction, so a database or service lookup there is a time-of-check/time-of-use race. "
        + "Move the check into the handler and return AppError.Validation or AppError.Conflict, or suppress ELVAL003 "
        + "when the check reads no shared state.",
        "Elarion.Abstractions.Validation",
        DiagnosticSeverity.Warning,
        true);

    private sealed record ModuleResolverModel(
        string ModuleName,
        string ModuleNamespace,
        string ModuleTypeName,
        EquatableArray<ValidatableTypeModel> Types);

    private sealed record ValidationModel(
        EquatableArray<ModuleResolverModel> Modules,
        EquatableArray<DiagnosticInfo> Diagnostics) {
        public static readonly ValidationModel Empty = new(
            EquatableArray<ModuleResolverModel>.Empty, EquatableArray<DiagnosticInfo>.Empty);
    }

    private static class TrackingNames {
        public const string Candidates = "ValidationCandidates";
        public const string Roots = "ValidationRoots";
        public const string SettingContainers = "ValidationSettingContainers";
        public const string Resolvers = "ValidationResolvers";
        public const string Combined = "ValidationCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        // Stage one (cached per syntax tree): shared handler-candidate discovery — metadata names only.
        var handlerCandidates = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, ct) => HandlerCandidates.Identify(ctx, ct))
            .Where(static candidate => candidate is not null)
            .Collect()
            .Select(static (candidates, _) => HandlerCandidates.FlattenSortedDistinct(candidates))
            .WithTrackingName(TrackingNames.Candidates);

        // Stage one, too: the [ValidationRoot] types, as sorted distinct metadata names.
        var markedRoots = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ValidationRootAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => ctx.TargetSymbol is INamedTypeSymbol type
                    ? ModuleScanner.BuildMetadataName(type)
                    : null)
            .Where(static name => name is not null)
            .Collect();

        // And the types carrying an attribute whose class is itself marked [ValidationRoot], such as
        // [SpreadsheetRecord]: a package makes its own records roots without the core generator learning its attribute,
        // and without emitting the marker from its generator, whose output this generator never sees.
        var metaMarkedRoots = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { AttributeLists.Count: > 0 }
                    or RecordDeclarationSyntax { AttributeLists.Count: > 0 }
                    or StructDeclarationSyntax { AttributeLists.Count: > 0 },
                static (ctx, ct) => ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is INamedTypeSymbol type
                                    && CarriesMetaMarkedAttribute(type)
                    ? ModuleScanner.BuildMetadataName(type)
                    : null)
            .Where(static name => name is not null)
            .Collect();

        var validationRoots = markedRoots
            .Combine(metaMarkedRoots)
            .Select(static (names, _) => names.Left.Concat(names.Right)
                .Select(static name => name!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName(TrackingNames.Roots);

        // And the records that are the value of a setting, by the container that declares it.
        var settingContainers = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                SettingDefinitionDiscovery.DefinitionsAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => ctx.TargetSymbol is INamedTypeSymbol type
                    ? ModuleScanner.BuildMetadataName(type)
                    : null)
            .Where(static name => name is not null)
            .Collect()
            .Select(static (names, _) => names
                .Select(static name => name!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName(TrackingNames.SettingContainers);

        var modules = ModuleProviders.CollectModules(context);
        var trigger = ModuleProviders.GenerationEnabled(context);

        // Stage two combines the compilation deliberately: a request type's validatable graph spans files
        // (property types and their attributes live anywhere), so the walk must re-derive on compilation
        // changes. The Elarion.Validation reference probe is a symbol-table lookup on that same compilation
        // (no extra provider needed — this stage is already compilation-bound). Output is value-equatable,
        // so emission stays cached when no model changed.
        var model = handlerCandidates
            .Combine(validationRoots)
            .Combine(settingContainers)
            .Combine(modules)
            .Combine(context.CompilationProvider)
            .Select(static (source, ct) => {
                var ((((handlers, roots), settings), modules), compilation) = source;
                return BuildModel(handlers, roots, settings, modules, compilation, ct);
            })
            .WithTrackingName(TrackingNames.Resolvers);

        var combined = model.Combine(trigger).WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var (model, hasTrigger) = source;
            if (!hasTrigger)
                return;

            foreach (var diagnostic in model.Diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            foreach (var module in model.Modules)
                EmitModuleResolver(spc, module);
        });
    }

    private static ValidationModel BuildModel(
        EquatableArray<string> candidates,
        EquatableArray<string> validationRoots,
        EquatableArray<string> settingContainers,
        EquatableArray<ModuleScanner.Module> modules,
        Compilation compilation,
        CancellationToken ct) {
        if (candidates.IsEmpty && validationRoots.IsEmpty && settingContainers.IsEmpty)
            return ValidationModel.Empty;

        var hasElarionValidation =
            compilation.GetTypeByMetadataName(ElarionValidationExtensionsMetadataName) is not null;
        var walkContext = new ValidatableTypeWalker.Context(compilation.Assembly);
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();

        // The validatable request roots per module (handler module by longest-prefix namespace match, like
        // every other per-module registration; a handler under no module contributes nothing).
        var moduleRoots = new Dictionary<ModuleScanner.Module, List<ITypeSymbol>>();
        foreach (var metadataName in candidates) {
            ct.ThrowIfCancellationRequested();
            if (compilation.Assembly.GetTypeByMetadataName(metadataName) is not { } classSymbol)
                continue;

            if (classSymbol.IsAbstract || classSymbol.IsGenericType)
                continue;

            var handlerNamespace = classSymbol.ContainingNamespace?.ToDisplayString() ?? "";
            var module = ModuleScanner.FindBest(handlerNamespace, modules);
            if (module is null)
                continue;

            // A dual-shape handler has two independent request contracts. Discover both roots rather than
            // choosing unary first; deduplication below retains the shared-root case.
            foreach (var handlerInterface in new[] {
                         HandlerShape.FindHandlerInterface(classSymbol),
                         HandlerShape.FindStreamHandlerInterface(classSymbol)
                     }.Where(static candidate => candidate is not null).Cast<INamedTypeSymbol>()) {
                var requestType = handlerInterface.TypeArguments[0];
                if (!ValidatableTypeWalker.IsValidatable(requestType, walkContext))
                    continue;

                if (!hasElarionValidation) {
                    diagnostics.Add(DiagnosticInfo.Create(
                        ValidationNotEnforcedDescriptor,
                        LocationInfo.From(classSymbol),
                        classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        requestType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
                    continue;
                }

                // .NET 11 async validators are enforced like every other attribute, but their usual purpose — a
                // lookup — belongs inside the handler's transaction (ADR-0027); make that a visible choice.
                var asyncValidators = ValidatableTypeWalker.FindAsyncValidators(requestType, walkContext);
                if (!asyncValidators.IsEmpty)
                    diagnostics.Add(DiagnosticInfo.Create(
                        AsyncValidationBeforeTransactionDescriptor,
                        LocationInfo.From(classSymbol),
                        classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        requestType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        string.Join("; ", asyncValidators)));

                AddRoot(moduleRoots, module, requestType);
            }
        }

        // [ValidationRoot] types follow the handler requests, so a compilation without them emits exactly what it
        // emitted before. A root with no validation attributes needs no metadata and is no error anywhere.
        foreach (var metadataName in validationRoots) {
            ct.ThrowIfCancellationRequested();
            if (compilation.Assembly.GetTypeByMetadataName(metadataName) is not { } rootSymbol)
                continue;

            // typeof() cannot name an open generic type, so a generic type (or one nested in one) is no root.
            if (IsOrIsNestedInGeneric(rootSymbol))
                continue;

            if (!ValidatableTypeWalker.IsValidatable(rootSymbol, walkContext))
                continue;

            var rootFqn = rootSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var module = ModuleScanner.FindBest(rootSymbol.ContainingNamespace?.ToDisplayString() ?? "", modules);
            if (module is null)
                diagnostics.Add(DiagnosticInfo.Create(
                    RootOutsideModulesDescriptor, LocationInfo.From(rootSymbol), rootFqn, "the type"));

            if (!hasElarionValidation)
                diagnostics.Add(DiagnosticInfo.Create(
                    RootValidationNotEnforcedDescriptor, LocationInfo.From(rootSymbol), rootFqn));

            if (module is null || !hasElarionValidation)
                continue;

            AddRoot(moduleRoots, module, rootSymbol);
        }

        // The records of settings last, for the same reason.
        foreach (var metadataName in settingContainers) {
            ct.ThrowIfCancellationRequested();
            if (compilation.Assembly.GetTypeByMetadataName(metadataName) is not { } container)
                continue;

            var module = ModuleScanner.FindBest(container.ContainingNamespace?.ToDisplayString() ?? "", modules);
            foreach (var valueType in SettingDefinitionDiscovery.ValueTypes(container)) {
                if (SettingDefinitionDiscovery.FindLimitedRecord(valueType, walkContext) is not { } record)
                    continue;

                var recordFqn = record.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (module is null)
                    diagnostics.Add(DiagnosticInfo.Create(
                        RootOutsideModulesDescriptor, LocationInfo.From(container), recordFqn,
                        $"the setting container '{container.Name}'"));

                if (!hasElarionValidation)
                    diagnostics.Add(DiagnosticInfo.Create(
                        RootValidationNotEnforcedDescriptor, LocationInfo.From(container), recordFqn));

                if (module is not null && hasElarionValidation)
                    AddRoot(moduleRoots, module, record);
            }
        }

        if (moduleRoots.Count == 0)
            return new ValidationModel(EquatableArray<ModuleResolverModel>.Empty, diagnostics.ToImmutable());

        var moduleModels = ImmutableArray.CreateBuilder<ModuleResolverModel>();
        foreach (var module in modules.OrderBy(static m => m.Name, StringComparer.Ordinal)) {
            ct.ThrowIfCancellationRequested();
            if (!moduleRoots.TryGetValue(module, out var roots))
                continue;

            var types = ValidatableTypeWalker.BuildModels(roots, walkContext);
            if (types.IsEmpty)
                continue;

            moduleModels.Add(new ModuleResolverModel(module.Name, module.Namespace, module.TypeName, types));
        }

        return new ValidationModel(moduleModels.ToImmutable(), diagnostics.ToImmutable());
    }

    /// <summary>Whether one of <paramref name="type"/>'s attributes has a class marked <c>[ValidationRoot]</c>.</summary>
    private static bool CarriesMetaMarkedAttribute(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes()) {
            if (attribute.AttributeClass is not { } attributeClass) continue;

            foreach (var marker in attributeClass.GetAttributes())
                if (marker.AttributeClass?.ToDisplayString() == ValidationRootAttributeMetadataName)
                    return true;
        }

        return false;
    }

    private static void AddRoot(
        Dictionary<ModuleScanner.Module, List<ITypeSymbol>> moduleRoots,
        ModuleScanner.Module module,
        ITypeSymbol root) {
        if (!moduleRoots.TryGetValue(module, out var roots)) {
            roots = new List<ITypeSymbol>();
            moduleRoots[module] = roots;
        }

        if (!roots.Contains(root, SymbolEqualityComparer.Default))
            roots.Add(root);
    }

    private static bool IsOrIsNestedInGeneric(INamedTypeSymbol type) {
        for (var current = type; current is not null; current = current.ContainingType)
            if (current.IsGenericType)
                return true;

        return false;
    }

    private static void EmitModuleResolver(SourceProductionContext spc, ModuleResolverModel module) {
        var resolverName = $"{module.ModuleName}ValidatableInfoResolver";
        var shape = ApiShape.Current;
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ValidationResolverGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine(
            "#pragma warning disable ASP0029 // The Microsoft.Extensions.Validation extensibility surface is experimental; this generated resolver is its contained consumer (ADR-0027).");
        sb.AppendLine();
        if (module.ModuleNamespace.Length > 0) {
            sb.AppendLine($"namespace {module.ModuleNamespace};");
            sb.AppendLine();
        }

        sb.AppendLine("/// <summary>");
        sb.AppendLine(
            $"/// Source-generated validation metadata for the {module.ModuleName} module's handler request types.");
        sb.AppendLine(
            "/// Attribute arrays are cached, constant-constructed compile-time values — no runtime attribute reflection.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine(
            $"internal sealed class {resolverName} : global::Microsoft.Extensions.Validation.IValidatableInfoResolver");
        sb.AppendLine("{");

        AppendTryGetValidatableTypeInfo(sb, module, shape);
        sb.AppendLine();
        AppendTryGetValidatableParameterInfo(sb, shape);
        sb.AppendLine();
        AppendTypeInfoFields(sb, module, shape);
        sb.AppendLine();
        AppendInfoSubclasses(sb, shape);

        sb.AppendLine("}");

        spc.AddSource($"{resolverName}.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));

        var nsPrefix = module.ModuleNamespace.Length > 0 ? $"global::{module.ModuleNamespace}." : "global::";
        ModuleDefaultsEmitter.EmitFiller(
            spc,
            module.ModuleNamespace,
            module.ModuleTypeName,
            ModuleDefaultsEmitter.AddValidatorsMethod,
            "Validators",
            $"global::Microsoft.Extensions.DependencyInjection.ElarionValidationServiceCollectionExtensions.AddElarionValidationResolver(services, new {nsPrefix}{resolverName}());");
    }

    private static void AppendTryGetValidatableTypeInfo(StringBuilder sb, ModuleResolverModel module, ApiShape shape) {
        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public bool TryGetValidatableTypeInfo(");
        sb.AppendLine("        global::System.Type type,");
        sb.AppendLine(
            $"        [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out {shape.TypeInfoContractFqn}? validatableInfo)");
        sb.AppendLine("    {");
        for (var i = 0; i < module.Types.Length; i++) {
            sb.AppendLine($"        if (type == typeof({module.Types[i].TypeFqn}))");
            sb.AppendLine("        {");
            sb.AppendLine($"            validatableInfo = __type{i};");
            sb.AppendLine("            return true;");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        sb.AppendLine("        validatableInfo = null;");
        sb.AppendLine("        return false;");
        sb.AppendLine("    }");
    }

    private static void AppendTryGetValidatableParameterInfo(StringBuilder sb, ApiShape shape) {
        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public bool TryGetValidatableParameterInfo(");
        sb.AppendLine("        global::System.Reflection.ParameterInfo parameterInfo,");
        sb.AppendLine(
            $"        [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out {shape.ParameterInfoContractFqn}? validatableInfo)");
        sb.AppendLine("    {");
        sb.AppendLine(
            "        // Handler requests are dispatched as whole objects; parameter binding is a transport concern.");
        sb.AppendLine("        validatableInfo = null;");
        sb.AppendLine("        return false;");
        sb.AppendLine("    }");
    }

    private static void AppendTypeInfoFields(StringBuilder sb, ModuleResolverModel module, ApiShape shape) {
        if (NeedsEmptyAttributeArray(module)) {
            sb.AppendLine($"    private static readonly {ValidationAttributeFqn}[] __noAttributes =");
            sb.AppendLine($"        global::System.Array.Empty<{ValidationAttributeFqn}>();");
            sb.AppendLine();
        }

        for (var i = 0; i < module.Types.Length; i++) {
            var type = module.Types[i];
            if (i > 0)
                sb.AppendLine();

            sb.AppendLine(
                $"    private static readonly {shape.TypeInfoContractFqn} __type{i} = new ElarionValidatableTypeInfo(");
            sb.AppendLine($"        typeof({type.TypeFqn}),");
            if (type.Members.IsEmpty) {
                sb.AppendLine($"        global::System.Array.Empty<{shape.PropertyInfoBaseFqn}>(),");
            }
            else {
                sb.AppendLine($"        new {shape.PropertyInfoBaseFqn}[]");
                sb.AppendLine("        {");
                foreach (var member in type.Members) {
                    sb.AppendLine("            new ElarionValidatablePropertyInfo(");
                    sb.AppendLine($"                typeof({type.TypeFqn}),");
                    sb.AppendLine($"                typeof({member.PropertyTypeFqn}),");
                    sb.AppendLine($"                {SourceLiterals.String(member.Name)},");
                    sb.AppendLine($"                {SourceLiterals.String(member.DisplayName)},");
                    AppendAttributeArray(sb, member.Attributes, "                ", "),");
                }

                sb.AppendLine("        },");
            }

            AppendAttributeArray(sb, type.TypeAttributes, "        ", ");");
        }
    }

    private static void AppendAttributeArray(
        StringBuilder sb,
        EquatableArray<string> attributes,
        string indent,
        string terminator) {
        if (attributes.IsEmpty) {
            sb.AppendLine($"{indent}__noAttributes{terminator}");
            return;
        }

        sb.AppendLine($"{indent}new {ValidationAttributeFqn}[]");
        sb.AppendLine($"{indent}{{");
        foreach (var attribute in attributes)
            sb.AppendLine($"{indent}    {attribute},");
        sb.AppendLine($"{indent}}}{terminator}");
    }

    private static bool NeedsEmptyAttributeArray(ModuleResolverModel module) {
        foreach (var type in module.Types) {
            if (type.TypeAttributes.IsEmpty)
                return true;

            foreach (var member in type.Members)
                if (member.Attributes.IsEmpty)
                    return true;
        }

        return false;
    }

    private static void AppendInfoSubclasses(StringBuilder sb, ApiShape shape) {
        // The constructor signatures below bind against the protected base constructors of Elarion's copy of the
        // Microsoft.Extensions.Validation 11 walker; the DynamicallyAccessedMembers annotations
        // mirror the base parameters so the trimmer keeps what the runtime walker touches.
        sb.AppendLine(
            $"    private sealed class ElarionValidatableTypeInfo : {shape.TypeInfoBaseFqn}");
        sb.AppendLine("    {");
        sb.AppendLine($"        private readonly {ValidationAttributeFqn}[] _typeAttributes;");
        sb.AppendLine();
        sb.AppendLine("        public ElarionValidatableTypeInfo(");
        sb.AppendLine(
            "            [param: global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.Interfaces)]");
        sb.AppendLine("            global::System.Type type,");
        sb.AppendLine($"            {shape.PropertyInfoBaseFqn}[] members,");
        sb.AppendLine($"            {ValidationAttributeFqn}[] typeAttributes) : base(type, members)");
        sb.AppendLine("        {");
        sb.AppendLine("            _typeAttributes = typeAttributes;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine(
            $"        protected override {ValidationAttributeFqn}[] GetValidationAttributes() => _typeAttributes;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine(
            $"    private sealed class ElarionValidatablePropertyInfo : {shape.PropertyInfoBaseFqn}");
        sb.AppendLine("    {");
        sb.AppendLine($"        private readonly {ValidationAttributeFqn}[] _validationAttributes;");
        sb.AppendLine();
        sb.AppendLine("        public ElarionValidatablePropertyInfo(");
        sb.AppendLine(
            "            [param: global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties)]");
        sb.AppendLine("            global::System.Type declaringType,");
        sb.AppendLine("            global::System.Type propertyType,");
        sb.AppendLine("            string name,");
        sb.AppendLine("            string displayName,");
        sb.AppendLine(
            $"            {ValidationAttributeFqn}[] validationAttributes) : base(declaringType, propertyType, name, displayName)");
        sb.AppendLine("        {");
        sb.AppendLine("            _validationAttributes = validationAttributes;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine(
            $"        protected override {ValidationAttributeFqn}[] GetValidationAttributes() => _validationAttributes;");
        sb.AppendLine("    }");
    }
}
