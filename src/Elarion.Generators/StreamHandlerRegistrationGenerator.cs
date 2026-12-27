using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Generates the DI registration and independent decorator pipeline for request-driven stream handlers.
/// Stream handlers share the scope and slot rules of unary handlers (ADR-0146): a <c>[HandlerDecorator]</c> class that
/// implements <c>IStreamHandler</c> wraps the streams in its scope, and one that implements <c>IHandler</c> never does.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class StreamHandlerRegistrationGenerator : IIncrementalGenerator {
    private const string StreamInterface = "Elarion.Abstractions.IStreamHandler<TRequest, TItem>";
    private const string StreamInterfaceMetadata = "Elarion.Abstractions.IStreamHandler`2";
    private const string StreamMetadata = "Elarion.Abstractions.Pipeline.StreamHandlerMetadata";
    private const string ValidationExtensions = "Microsoft.Extensions.DependencyInjection.ElarionValidationServiceCollectionExtensions";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var candidates = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, ct) => Candidate(ctx, ct))
            .Where(static name => name is not null)
            .WithTrackingName("StreamHandlerCandidateNodes")
            .Collect()
            .Select(static (names, _) => names.Where(static x => x is not null).Select(static x => x!)
                .Distinct(StringComparer.Ordinal).OrderBy(static x => x, StringComparer.Ordinal).ToImmutableArray()
                .ToEquatableArray())
            .WithTrackingName("StreamHandlerCandidates");
        var modules = ModuleProviders.CollectModules(context);
        var models = candidates.Combine(modules).Combine(HandlerDecoratorDiscovery.Collect(context))
            .Combine(context.CompilationProvider)
            .Combine(ModuleProviders.RootNamespace(context))
            .Select(static (source, ct) =>
                Resolve(source.Left.Left.Left.Left, source.Left.Left.Left.Right, source.Left.Left.Right,
                    source.Left.Right, source.Right, ct))
            .WithTrackingName("StreamHandlers");

        context.RegisterSourceOutput(models, static (spc, handlers) => {
            foreach (var handler in handlers) {
                foreach (var diagnostic in handler.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());
                spc.AddSource($"{HintNames.Sanitize(handler.HandlerFqn)}.stream.g.cs",
                    SourceText.From(Emit(handler), Encoding.UTF8));
            }
        });

        var aggregation = models.Combine(modules).Combine(ModuleProviders.GenerationEnabled(context))
            .WithTrackingName("StreamHandlerModuleAggregation");
        context.RegisterSourceOutput(aggregation, static (spc, source) => {
            var ((handlers, allModules), enabled) = source;
            if (enabled)
                EmitModuleAggregations(spc, handlers, allModules);
        });
    }

    private static string? Candidate(GeneratorSyntaxContext context, CancellationToken ct) {
        var declaration = (ClassDeclarationSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol type || type.IsAbstract ||
            type.IsGenericType)
            return null;
        if (type.ContainingNamespace.ToDisplayString() == "Elarion.Pipeline")
            return null;
        return FindStream(type) is null ? null : ModuleScanner.BuildMetadataName(type);
    }

    private static EquatableArray<StreamInfo> Resolve(EquatableArray<string> names,
        EquatableArray<ModuleScanner.Module> modules, EquatableArray<HandlerDecoratorDiscovery.Declaration> declarations,
        Compilation compilation, string rootNamespace, CancellationToken ct) {
        var format = SymbolDisplayFormat.FullyQualifiedFormat;
        var validationWalk = compilation.GetTypeByMetadataName(ValidationExtensions) is null
            ? null
            : new ValidatableTypeWalker.Context(compilation.Assembly);
        var result = ImmutableArray.CreateBuilder<StreamInfo>();
        foreach (var name in names) {
            ct.ThrowIfCancellationRequested();
            if (compilation.Assembly.GetTypeByMetadataName(name) is not { } type || FindStream(type) is not { } stream)
                continue;
            var request = stream.TypeArguments[0];
            var item = stream.TypeArguments[1];
            var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
            var classDeclaration = type.DeclaringSyntaxReferences
                .Select(reference => reference.GetSyntax(ct))
                .OfType<ClassDeclarationSyntax>()
                .FirstOrDefault();
            var resources = classDeclaration is null
                ? EquatableArray<ResourceBinding>.Empty
                : HandlerRegistrationGenerator.BuildResourceBindings(
                        classDeclaration, type, request,
                        EnumerateRequireResources(type), diagnostics)
                    .Select(static binding => new ResourceBinding(binding.ResourceTypeFqn, binding.Operation,
                        binding.IdPath, binding.ResourceTypeName, binding.DenyAsNotFound))
                    .ToImmutableArray().ToEquatableArray();
            // A stream handler that a caller reaches is a stream operation (ADR-0245): without [Operation] it is code the
            // application runs and has no way in (ADR-0246), and a statement about callers on it is ELAUTH019.
            var isOperation = OperationDefaults.IsOperation(type);
            HandlerRegistrationGenerator.CheckCallerStatements(
                type, classDeclaration?.Identifier.GetLocation() ?? type.Locations.FirstOrDefault(),
                type.ToDisplayString(format), diagnostics.Add);
            HandlerRegistrationGenerator.CheckRequirePermissions(
                type, classDeclaration?.Identifier.GetLocation() ?? type.Locations.FirstOrDefault(),
                type.ToDisplayString(format), compilation, diagnostics.Add);
            HandlerRegistrationGenerator.CheckAnonymousResourceRule(
                type, classDeclaration?.Identifier.GetLocation() ?? type.Locations.FirstOrDefault(),
                type.ToDisplayString(format), diagnostics.Add);
            var hasAuthorization = ParseAuthorization(type, modules, isOperation, out var operationPermission);
            var memberPermissions = hasAuthorization && isOperation
                ? HandlerRegistrationGenerator.ReadMemberPermissions(type, request, compilation, rootNamespace,
                    diagnostics)
                : EquatableArray<MemberPermissionDiscovery.Requirement>.Empty;
            result.Add(new StreamInfo(
                type.ToDisplayString(format), type.Name, type.ContainingNamespace.ToDisplayString(),
                request.ToDisplayString(format), item.ToDisplayString(format),
                ParseDecorators(type, request, item, compilation, modules, declarations, format),
                hasAuthorization,
                operationPermission,
                resources,
                memberPermissions,
                ParseFeatureGates(type, diagnostics),
                validationWalk is not null && ValidatableTypeWalker.IsValidatable(request, validationWalk),
                ResolveEmitObservability(type, compilation, modules),
                isOperation,
                isOperation && RateLimitDiscovery.ReadPolicy(type) is { } policy
                    ? new HandlerRegistrationGenerator.RateLimitInfo(policy, OperationDefaults.OperationName(
                        type, ModuleScanner.FindBest(type.ContainingNamespace.ToDisplayString(), modules.AsImmutableArray)?.Name))
                    : null,
                diagnostics.ToImmutable().ToEquatableArray()));
        }

        return result.ToImmutable().OrderBy(static h => h.HandlerFqn, StringComparer.Ordinal).ToEquatableArray();
    }

    private static bool HasAttribute(INamedTypeSymbol type, params string[] names) {
        for (var current = type; current is not null; current = current.BaseType)
            if (current.GetAttributes().Any(a =>
                    a.AttributeClass is not null &&
                    names.Contains(a.AttributeClass.ToDisplayString(), StringComparer.Ordinal)))
                return true;
        return false;
    }

    private static List<AttributeData> EnumerateRequireResources(INamedTypeSymbol type) {
        var resources = new List<AttributeData>();
        for (var current = type; current is not null; current = current.BaseType)
            resources.AddRange(current.GetAttributes().Where(attribute =>
                attribute.AttributeClass?.ToDisplayString() ==
                "Elarion.Abstractions.Authorization.RequireResourceAttribute"));
        return resources;
    }

    // Keep the attachment decision aligned with the unary ParseAuthorization path (ADR-0141, ADR-0245): AllowAnonymous is
    // inherited and wins; a stream operation that declares no caller requirement takes the implicit one, the permission
    // named like its operation. A stream always responds with a Result, so it can always refuse a call. A stream handler
    // that is no operation says nothing about callers (ELAUTH019): the decorator attaches only for its [RequireResource].
    private static bool ParseAuthorization(INamedTypeSymbol type,
        EquatableArray<ModuleScanner.Module> modules, bool isOperation, out string? operationPermission) {
        operationPermission = null;
        if (!isOperation)
            return HasAttribute(type, "Elarion.Abstractions.Authorization.RequireResourceAttribute");

        if (OperationDefaults.IsAnonymous(type))
            return false;

        if (OperationDefaults.TakesImplicitRequirement(type, canRefuse: true))
            operationPermission = OperationDefaults.OperationName(
                type, ModuleScanner.FindBest(type.ContainingNamespace.ToDisplayString(), modules.AsImmutableArray)?.Name);

        return operationPermission is not null || OperationDefaults.DeclaresCallerRequirement(type)
               || HasAttribute(type, "Elarion.Abstractions.Authorization.RequireResourceAttribute");
    }

    // The leveled [HandlerTelemetry] resolution (ADR-0066), aligned with the unary generator: the stream
    // handler's own declaration wins, else the owning module's (longest namespace in scope), else the
    // assembly's, defaulting to Full (0). None means StreamObservabilityDecorator is not generated.
    private static bool ResolveEmitObservability(INamedTypeSymbol type, Compilation compilation,
        EquatableArray<ModuleScanner.Module> modules) {
        var attribute = compilation.GetTypeByMetadataName("Elarion.Abstractions.HandlerTelemetryAttribute");
        if (attribute is null) return true;

        if (ReadTelemetryMode(type.GetAttributes(), attribute) is { } handlerMode)
            return handlerMode == 0;

        int? selected = null;
        var best = -1;
        foreach (var module in modules) {
            if (!ModuleScanner.Contains(module, type.ContainingNamespace.ToDisplayString()) ||
                module.Namespace.Length <= best) continue;
            if (ModuleScanner.ResolveType(compilation, module) is { } symbol &&
                ReadTelemetryMode(symbol.GetAttributes(), attribute) is { } moduleMode) {
                selected = moduleMode;
                best = module.Namespace.Length;
            }
        }

        var mode = selected ?? ReadTelemetryMode(compilation.Assembly.GetAttributes(), attribute) ?? 0;
        return mode == 0;
    }

    private static int? ReadTelemetryMode(ImmutableArray<AttributeData> attributes, INamedTypeSymbol telemetryAttr) {
        foreach (var attribute in attributes)
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, telemetryAttr) &&
                attribute.ConstructorArguments.Length == 1 &&
                attribute.ConstructorArguments[0].Value is int mode)
                return mode;

        return null;
    }

    // A malformed/empty gate is inert at runtime just as it is for unary handlers, but it remains a build-time
    // warning. Do not add StreamFeatureGateDecorator when every declared gate is inert: that avoids a needless
    // IFeatureFlagService requirement and preserves the unary no-op contract.
    private static bool ParseFeatureGates(INamedTypeSymbol type, ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        var gates = new List<AttributeData>();
        for (var current = type; current is not null; current = current.BaseType)
            gates.AddRange(current.GetAttributes().Where(attribute =>
                attribute.AttributeClass?.ToDisplayString() == "Elarion.Abstractions.Features.FeatureGateAttribute"));

        var hasEffectiveGate = false;
        foreach (var gate in gates) {
            if (HandlerRegistrationGenerator.HasBlankFeatureName(gate))
                diagnostics.Add(DiagnosticInfo.Create(
                    HandlerRegistrationGenerator.EmptyFeatureGateDescriptor,
                    LocationInfo.From(type), type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
            if (HandlerRegistrationGenerator.HasEffectiveFeatureName(gate)) hasEffectiveGate = true;
        }

        return hasEffectiveGate;
    }

    private static INamedTypeSymbol? FindStream(INamedTypeSymbol type) {
        return type.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == StreamInterface);
    }

    // The [HandlerDecorator] stream decorators in the handler's scope, outermost first within each slot, narrowed by
    // their generic constraints (ADR-0146). Shape and AppliesTo diagnostics are reported once per decorator by the
    // handler registration generator, so a decorator it rejects is skipped here without a second report.
    private static EquatableArray<Decorator> ParseDecorators(INamedTypeSymbol handler, ITypeSymbol request,
        ITypeSymbol item, Compilation compilation, EquatableArray<ModuleScanner.Module> modules,
        EquatableArray<HandlerDecoratorDiscovery.Declaration> declarations, SymbolDisplayFormat format) {
        var result = ImmutableArray.CreateBuilder<Decorator>();
        var candidates = HandlerDecoratorDiscovery.Candidates(
            declarations, HandlerDecoratorDiscovery.DecoratorKind.Stream, handler.ContainingNamespace.ToDisplayString(),
            modules.AsImmutableArray, isHost: false);
        foreach (var declaration in candidates) {
            if (HandlerDecoratorDiscovery.Resolve(compilation, declaration) is not { } definition) continue;
            if (!SatisfiesConstraints(definition, request, item, compilation)) continue;
            INamedTypeSymbol closed;
            try {
                closed = definition.Construct(request, item);
            }
            catch (ArgumentException) {
                continue;
            }

            var ctor = closed.InstanceConstructors
                .Where(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length > 0 &&
                            IsStream(c.Parameters[0].Type))
                .OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
            if (ctor is null) continue;
            var dependencies = ImmutableArray.CreateBuilder<Dependency>();
            for (var i = 1; i < ctor.Parameters.Length; i++) {
                var dependency = ctor.Parameters[i].Type.ToDisplayString(format);
                dependencies.Add(
                    new Dependency(dependency, ctor.Parameters[i].Type.ToDisplayString() == StreamMetadata));
            }

            var predicate = DecoratorPredicate.Detect(definition, compilation, StreamMetadata, out _);
            if (predicate is DecoratorPredicate.Result.NotPublic or DecoratorPredicate.Result.UnsupportedSignature)
                continue;

            result.Add(new Decorator(closed.ToDisplayString(format), OpenName(closed.ToDisplayString(format)),
                dependencies.ToImmutable().ToEquatableArray(), predicate == DecoratorPredicate.Result.Conditional,
                declaration.Slot));
        }

        return result.ToImmutable().ToEquatableArray();
    }

    private static bool IsStream(ITypeSymbol type) {
        return type is INamedTypeSymbol named && named.OriginalDefinition.ToDisplayString() == StreamInterface;
    }

    private static string OpenName(string closed) {
        return closed.Substring(0, closed.IndexOf('<')) + "<,>";
    }

    private static bool SatisfiesConstraints(INamedTypeSymbol definition, ITypeSymbol request, ITypeSymbol item,
        Compilation compilation) {
        if (definition.TypeParameters.Length != 2) return false;
        var substitutions = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default) {
            [definition.TypeParameters[0]] = request,
            [definition.TypeParameters[1]] = item
        };
        return Satisfies(definition.TypeParameters[0], request, substitutions, compilation) &&
               Satisfies(definition.TypeParameters[1], item, substitutions, compilation);
    }

    private static bool Satisfies(ITypeParameterSymbol parameter, ITypeSymbol argument,
        IReadOnlyDictionary<ITypeParameterSymbol, ITypeSymbol> substitutions, Compilation compilation) {
        if (parameter.HasReferenceTypeConstraint && argument.IsValueType) return false;
        if (parameter.HasValueTypeConstraint && (!argument.IsValueType || IsNullableValueType(argument))) return false;
        if (parameter.HasUnmanagedTypeConstraint && !argument.IsUnmanagedType) return false;
        if (parameter.HasNotNullConstraint && argument.NullableAnnotation == NullableAnnotation.Annotated) return false;
        if (parameter.HasConstructorConstraint && !HasPublicParameterlessConstructor(argument)) return false;
        foreach (var constraint in parameter.ConstraintTypes)
            if (ResolveConstraint(constraint, substitutions, compilation) is not { } resolved ||
                !SatisfiesType(argument, resolved))
                return false;
        return true;
    }

    private static ITypeSymbol? ResolveConstraint(ITypeSymbol constraint,
        IReadOnlyDictionary<ITypeParameterSymbol, ITypeSymbol> substitutions, Compilation compilation) {
        if (constraint is ITypeParameterSymbol parameter)
            return substitutions.TryGetValue(parameter, out var argument) ? argument : null;
        if (constraint is INamedTypeSymbol { IsGenericType: true } named) {
            var arguments = ImmutableArray.CreateBuilder<ITypeSymbol>(named.TypeArguments.Length);
            foreach (var typeArgument in named.TypeArguments) {
                if (ResolveConstraint(typeArgument, substitutions, compilation) is not { } resolved) return null;
                arguments.Add(resolved);
            }

            return named.OriginalDefinition.Construct(arguments.ToImmutable().ToArray());
        }

        if (constraint is IArrayTypeSymbol array && ResolveConstraint(array.ElementType, substitutions, compilation) is
                { } element)
            return compilation.CreateArrayTypeSymbol(element, array.Rank);
        return constraint;
    }

    private static bool SatisfiesType(ITypeSymbol argument, ITypeSymbol constraint) {
        if (constraint.TypeKind == TypeKind.Interface)
            return SymbolEqualityComparer.Default.Equals(argument, constraint) ||
                   argument.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, constraint));
        for (var current = argument; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, constraint))
                return true;
        return false;
    }

    private static bool IsNullableValueType(ITypeSymbol type) {
        return type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
    }

    private static bool HasPublicParameterlessConstructor(ITypeSymbol type) {
        if (type.IsValueType) return !IsNullableValueType(type);
        return type is INamedTypeSymbol { IsAbstract: false } named && named.InstanceConstructors.Any(ctor =>
            ctor.DeclaredAccessibility == Accessibility.Public && ctor.Parameters.Length == 0);
    }

    private static string Emit(StreamInfo handler) {
        var sb = new StringBuilder();
        var iface = $"global::Elarion.Abstractions.IStreamHandler<{handler.RequestFqn}, {handler.ItemFqn}>";
        sb.AppendLine("// <auto-generated/>").AppendLine("#nullable enable").AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.")
            .AppendLine("using Microsoft.Extensions.DependencyInjection;").AppendLine();
        sb.AppendLine($"namespace {handler.Namespace};").AppendLine();
        sb.AppendLine($"public static class {handler.Name}StreamRegistration {{");
        sb.AppendLine(
            "    private static volatile global::System.Collections.Generic.IReadOnlyList<global::Elarion.Abstractions.Pipeline.PipelineStep>? __pipeline;");
        sb.AppendLine(
            "    private static readonly global::Elarion.Abstractions.Pipeline.StreamHandlerMetadata __metadata =");
        sb.AppendLine(
            $"        new(typeof({handler.HandlerFqn}), typeof({handler.RequestFqn}), typeof({handler.ItemFqn}), static () => __pipeline ?? global::System.Array.Empty<global::Elarion.Abstractions.Pipeline.PipelineStep>());");
        for (var i = 0; i < handler.Decorators.Count; i++)
            if (handler.Decorators[i].Conditional)
                sb.AppendLine(
                    $"    private static readonly bool __applies{i} = {handler.Decorators[i].Fqn}.AppliesTo(__metadata);");
        // No lifetime parameter (ADR-0066): the stream chain registration stays Scoped — stream invocations
        // resolve from their own per-stream scope — while a dual unary/stream handler's concrete lifetime is
        // adopted from the unary registration below.
        sb.AppendLine(
            $"    public static IServiceCollection Add{handler.Name}Stream(this IServiceCollection services) {{");
        AppendConcreteRegistration(sb, handler.HandlerFqn);
        sb.AppendLine(
            $"        services.Add(new ServiceDescriptor(typeof({iface}), sp => Build(sp), __handlerLifetime));");
        // A stream operation has a way in of its own (ADR-0246), the same pipeline built a second time with the check of
        // who may call in its authorization stage; a stream handler that is no operation has none.
        if (handler.IsOperation)
            sb.AppendLine(
                $"        services.Add(new ServiceDescriptor(typeof(global::Elarion.Abstractions.IStreamOperation<{handler.RequestFqn}, {handler.ItemFqn}>), sp => new global::Elarion.Pipeline.StreamOperation<{handler.RequestFqn}, {handler.ItemFqn}>(Build(sp, wayIn: true)), __handlerLifetime));");
        sb.AppendLine("        return services; }");
        sb.AppendLine(handler.IsOperation
            ? $"    private static {iface} Build(global::System.IServiceProvider sp, bool wayIn = false) {{"
            : $"    private static {iface} Build(global::System.IServiceProvider sp) {{");
        sb.AppendLine($"        {iface} handler = sp.GetRequiredService<{handler.HandlerFqn}>();");
        sb.AppendLine(
            "        var steps = __pipeline is null ? new global::System.Collections.Generic.List<global::Elarion.Abstractions.Pipeline.PipelineStep>() : null;");
        // A stream has no unit of work, so its Inner and Admitted slots are both next to the handler, Inner innermost;
        // its Outer slot is outside authorization, inside observability (ADR-0146).
        AppendSlot(sb, handler, HandlerDecoratorDiscovery.SlotInner);
        AppendSlot(sb, handler, HandlerDecoratorDiscovery.SlotAdmitted);

        if (handler.HasValidation) {
            sb.AppendLine(
                $"        handler = new global::Elarion.Pipeline.StreamValidationDecorator<{handler.RequestFqn}, {handler.ItemFqn}>(handler, sp.GetRequiredService<global::Elarion.Abstractions.Validation.IRequestValidator>());");
            sb.AppendLine(
                "        steps?.Add(new(typeof(global::Elarion.Pipeline.StreamValidationDecorator<,>), false));");
        }

        if (handler.HasFeature) {
            sb.AppendLine(
                $"        handler = new global::Elarion.Pipeline.StreamFeatureGateDecorator<{handler.RequestFqn}, {handler.ItemFqn}>(handler, __metadata, sp.GetRequiredService<global::Elarion.Abstractions.Features.IFeatureFlagService>());");
            sb.AppendLine(
                "        steps?.Add(new(typeof(global::Elarion.Pipeline.StreamFeatureGateDecorator<,>), false));");
        }

        // The way in checks who may call; the stream handler's pipeline, which the application resolves, evaluates the
        // resource rules only, and has the stage only when there is one (ADR-0246). The step is recorded whichever
        // registration is resolved first, so StreamHandlerMetadata.Pipeline lists the stages of the way in.
        var placement = AuthorizationStages.Place(handler.HasAuthorization, handler.IsOperation, handler.Resources.Count > 0);
        if (placement != AuthorizationStagePlacement.None) {
            var inWayInOnly = placement == AuthorizationStagePlacement.WayInOnly;
            var indent = inWayInOnly ? "            " : "        ";
            if (inWayInOnly)
                sb.AppendLine("        if (wayIn) {");
            sb.AppendLine(
                $"{indent}handler = new global::Elarion.Pipeline.StreamAuthorizationDecorator<{handler.RequestFqn}, {handler.ItemFqn}>(handler, __metadata, sp.GetRequiredService<global::Elarion.Abstractions.Authorization.IAuthorizer>(), {(handler.OperationPermission is { } permission ? HandlerRegistrationGenerator.FormatStringLiteral(permission) : "null")}, new global::Elarion.Abstractions.Authorization.ResourceRequirementBinding<{handler.RequestFqn}>[] {{");
            foreach (var resource in handler.Resources)
                sb.AppendLine(
                    $"{indent}    new(typeof({resource.ResourceTypeFqn}), new global::Elarion.Abstractions.Authorization.ResourceOperation({HandlerRegistrationGenerator.FormatStringLiteral(resource.Operation)}), static request => request.{resource.IdPath}, {(resource.ResourceTypeName is null ? "null" : HandlerRegistrationGenerator.FormatStringLiteral(resource.ResourceTypeName))}{(resource.DenyAsNotFound ? $", {HandlerRegistrationGenerator.ResourceDenialNotFoundFqn}" : string.Empty)}),");
            // A stage in both registrations is told which it is in; one in the way in only checks who may call, the
            // default.
            var close = AuthorizationStages.ChecksCaller(placement, handler.IsOperation) is { } checksCaller
                ? $"{indent}}}, checksCaller: {checksCaller});"
                : $"{indent}}});";
            if (handler.MemberPermissions.IsEmpty) {
                sb.AppendLine(close);
            }
            else {
                sb.AppendLine(
                    $"{indent}}}, new global::Elarion.Abstractions.Authorization.MemberPermissionBinding<{handler.RequestFqn}>[] {{");
                foreach (var requirement in handler.MemberPermissions)
                    HandlerRegistrationGenerator.AppendMemberPermissionBinding(sb, requirement, indent + "    ", "new");
                sb.AppendLine(close);
            }

            if (inWayInOnly)
                sb.AppendLine("        }");
            sb.AppendLine(
                "        steps?.Add(new(typeof(global::Elarion.Pipeline.StreamAuthorizationDecorator<,>), false));");
        }

        AppendSlot(sb, handler, HandlerDecoratorDiscovery.SlotOuter);

        if (handler.RateLimit is { } rateLimit) {
            sb.AppendLine(
                $"        if (wayIn) handler = new global::Elarion.Pipeline.StreamRateLimitDecorator<{handler.RequestFqn}, {handler.ItemFqn}>(handler, sp.GetRequiredService<global::Elarion.Pipeline.OperationAdmission>(), {HandlerRegistrationGenerator.FormatStringLiteral(rateLimit.Policy)}, {HandlerRegistrationGenerator.FormatStringLiteral(rateLimit.Operation)});");
            sb.AppendLine(
                "        steps?.Add(new(typeof(global::Elarion.Pipeline.StreamRateLimitDecorator<,>), false));");
        }

        if (handler.EmitObservability) {
            sb.AppendLine(
                $"        handler = new global::Elarion.Pipeline.StreamObservabilityDecorator<{handler.RequestFqn}, {handler.ItemFqn}>(handler, \"{handler.Name}\", __metadata, sp.GetServices<global::Elarion.Abstractions.Diagnostics.IHandlerContextEnricher>(), sp.GetService<global::Microsoft.Extensions.Logging.ILoggerFactory>());");
            sb.AppendLine(
                "        steps?.Add(new(typeof(global::Elarion.Pipeline.StreamObservabilityDecorator<,>), false));");
        }

        sb.AppendLine("        if (steps is not null) { steps.Reverse(); __pipeline = steps; } return handler; }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    // One slot's decorators, innermost first: the decorators are ordered outermost first.
    private static void AppendSlot(StringBuilder sb, StreamInfo handler, int slot) {
        for (var i = handler.Decorators.Count - 1; i >= 0; i--) {
            var d = handler.Decorators[i];
            if (d.Slot != slot) continue;
            if (d.Conditional) sb.AppendLine($"        if (__applies{i}) {{");
            sb.Append($"        handler = new {d.Fqn}(handler");
            foreach (var dep in d.Dependencies)
                sb.Append(dep.IsMetadata ? ", __metadata" : $", sp.GetRequiredService<{dep.Fqn}>()");
            sb.AppendLine(");");
            sb.AppendLine(
                $"        steps?.Add(new global::Elarion.Abstractions.Pipeline.PipelineStep(typeof({d.OpenFqn}), {d.Conditional.ToString().ToLowerInvariant()}));");
            if (d.Conditional) sb.AppendLine("        }");
        }
    }

    private static void AppendConcreteRegistration(StringBuilder sb, string handlerFqn) {
        // Unary and stream registration can both target the same concrete class. Preserve the first concrete
        // registration's lifetime, so direct calls cannot become order-dependent last-registration-wins wiring.
        sb.AppendLine("        var __handlerLifetime = ServiceLifetime.Scoped;");
        sb.AppendLine("        var __hasConcreteRegistration = false;");
        sb.AppendLine("        foreach (var descriptor in services) {");
        sb.AppendLine(
            $"            if (descriptor.IsKeyedService || descriptor.ServiceType != typeof({handlerFqn})) continue;");
        sb.AppendLine("            __handlerLifetime = descriptor.Lifetime;");
        sb.AppendLine("            __hasConcreteRegistration = true;");
        sb.AppendLine("            break;");
        sb.AppendLine("        }");
        sb.AppendLine(
            $"        if (!__hasConcreteRegistration) services.Add(new ServiceDescriptor(typeof({handlerFqn}), typeof({handlerFqn}), __handlerLifetime));");
    }

    private static void EmitModuleAggregations(SourceProductionContext spc, EquatableArray<StreamInfo> handlers,
        EquatableArray<ModuleScanner.Module> modules) {
        foreach (var module in modules.OrderBy(static m => m.Name, StringComparer.Ordinal)) {
            var entries = handlers.Where(h => Equals(ModuleScanner.FindBest(h.Namespace, modules), module))
                .OrderBy(static h => h.HandlerFqn, StringComparer.Ordinal).ToArray();
            if (entries.Length == 0) continue;
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>").AppendLine("#nullable enable").AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.")
                .AppendLine("using Microsoft.Extensions.DependencyInjection;").AppendLine();
            sb.AppendLine($"namespace {module.Namespace};").AppendLine();
            sb.AppendLine($"public static class {module.Name}StreamHandlerExtensions {{");
            sb.AppendLine(
                $"    public static IServiceCollection Add{module.Name}StreamHandlers(this IServiceCollection services) {{");
            foreach (var entry in entries)
                sb.AppendLine(
                    $"        {entry.Namespace}.{entry.Name}StreamRegistration.Add{entry.Name}Stream(services);");
            // What the composition checks at start: the counting and the policy (ADR-0286).
            foreach (var entry in entries)
                if (entry.RateLimit is { } rateLimit)
                    sb.AppendLine(
                        "        services.AddSingleton(new global::Elarion.Abstractions.Hosting.ElarionCapabilityUse { "
                        + "Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.RateLimiting, "
                        + $"Module = {HandlerRegistrationGenerator.FormatStringLiteral(module.Name)}, "
                        + $"Handler = {HandlerRegistrationGenerator.FormatStringLiteral(entry.Name)}, "
                        + $"Detail = {HandlerRegistrationGenerator.FormatStringLiteral(rateLimit.Policy)} }});");
            sb.AppendLine("        return services; }\n}");
            spc.AddSource($"{HintNames.Sanitize(module.Namespace + "." + module.Name)}.StreamHandlerExtensions.g.cs",
                SourceText.From(sb.ToString(), Encoding.UTF8));
            var prefix = module.Namespace.Length == 0 ? "global::" : $"global::{module.Namespace}.";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.AddStreamHandlersMethod, "StreamHandlers",
                $"{prefix}{module.Name}StreamHandlerExtensions.Add{module.Name}StreamHandlers(services);");
        }
    }

    private sealed record StreamInfo(
        string HandlerFqn,
        string Name,
        string Namespace,
        string RequestFqn,
        string ItemFqn,
        EquatableArray<Decorator> Decorators,
        bool HasAuthorization,
        // The operation's name when the stream takes the implicit requirement (ADR-0141); null otherwise.
        string? OperationPermission,
        EquatableArray<ResourceBinding> Resources,
        EquatableArray<MemberPermissionDiscovery.Requirement> MemberPermissions,
        bool HasFeature,
        bool HasValidation,
        // The effective leveled [HandlerTelemetry] resolution (ADR-0066); false skips the stream
        // observability decorator entirely.
        bool EmitObservability,
        // The stream handler carries [Operation] (ADR-0245), so it has a way in, IStreamOperation (ADR-0246).
        bool IsOperation,
        // The rate limit the stream operation names (ADR-0286), the first stage of its way in; null without one.
        HandlerRegistrationGenerator.RateLimitInfo? RateLimit,
        EquatableArray<DiagnosticInfo> Diagnostics);

    private sealed record Decorator(
        string Fqn,
        string OpenFqn,
        EquatableArray<Dependency> Dependencies,
        bool Conditional,
        int Slot);

    private sealed record Dependency(string Fqn, bool IsMetadata);

    private sealed record ResourceBinding(
        string ResourceTypeFqn,
        string Operation,
        string IdPath,
        string? ResourceTypeName,
        bool DenyAsNotFound = false
    );
}
