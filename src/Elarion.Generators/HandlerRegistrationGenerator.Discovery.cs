using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

public sealed partial class HandlerRegistrationGenerator {
    /// <summary>
    /// Stage-two resolution: binds each cached candidate against the CURRENT compilation (symbol-table lookups
    /// only, never a tree scan) and parses the full pipeline. The compilation is combined in deliberately — the
    /// application decorators ([HandlerDecorator]) are declared in other files and re-resolved here, and
    /// [Require*]/[FeatureGate] can sit on base classes in other files, so this state must stay fresh. The result is
    /// value-equatable, so emission is skipped when no handler model changed.
    /// </summary>
    private static EquatableArray<HandlerInfo> ResolveHandlers(
        EquatableArray<string> candidates,
        EquatableArray<ModuleScanner.Module> modules,
        EquatableArray<string> variantContracts,
        EquatableArray<string> noRetryPolicies,
        EquatableArray<ServiceScopeFact> serviceScopeFacts,
        EquatableArray<HandlerDecoratorDiscovery.Declaration> decorators,
        bool isHost,
        string rootNamespace,
        Compilation compilation,
        CancellationToken ct) {
        if (candidates.IsEmpty)
            return EquatableArray<HandlerInfo>.Empty;

        var (moduleAuditDefaults, moduleTelemetryDefaults) = BuildModuleMaps(compilation, modules, ct);
        var assemblyAuditDefault = ResolveAssemblyAuditDefault(compilation);
        var variantContractSet = variantContracts.IsEmpty
            ? null
            : new HashSet<string>(variantContracts.AsImmutableArray, StringComparer.Ordinal);
        var noRetryPolicySet = noRetryPolicies.IsEmpty
            ? null
            : new HashSet<string>(noRetryPolicies.AsImmutableArray, StringComparer.Ordinal);
        // ValidationDecorator auto-attach is conditional on the compilation referencing Elarion.Validation (the
        // enforcement package). Without it, no decorator attaches — the ValidationResolverGenerator reports
        // ELVAL002 so the unenforced attributes are a visible choice. The walk context memoizes the validatable
        // graph across all handlers of this pass.
        var validationWalk = compilation.GetTypeByMetadataName(ElarionValidationExtensionsMetadataName) is null
            ? null
            : new ValidatableTypeWalker.Context(compilation.Assembly);
        var scopeFactMap = BuildServiceScopeFactMap(serviceScopeFacts);
        // [VisibleWith] response members (ADR-0103): one memoized type walk for every handler of this pass, and none
        // at all when the compilation cannot see the attribute.
        var visibilityWalk = compilation.GetTypeByMetadataName(VisibleWithAttributeMetadataName) is { } visibleWith
            ? new VisibilityWalk(visibleWith, compilation, rootNamespace)
            : null;
        var builder = ImmutableArray.CreateBuilder<HandlerInfo>();
        foreach (var metadataName in candidates) {
            ct.ThrowIfCancellationRequested();
            // Source-assembly lookup: handlers are declared in this compilation, and the assembly-scoped lookup
            // cannot be shadowed by a same-named type in a referenced assembly.
            if (compilation.Assembly.GetTypeByMetadataName(metadataName) is not { } classSymbol)
                continue;

            var classDecl = FindDeclaration(classSymbol, ct);
            if (classDecl is null)
                continue;

            var info = GetHandlerInfo(
                classDecl, classSymbol, compilation, decorators, isHost,
                moduleAuditDefaults, assemblyAuditDefault, modules,
                variantContractSet, noRetryPolicySet, validationWalk, moduleTelemetryDefaults, scopeFactMap,
                visibilityWalk, rootNamespace, ct);
            if (info is not null)
                builder.Add(info);
        }

        return builder.ToImmutable();
    }

    // The declaration used for diagnostic locations. Prefer the declaration that carries the base list (the one
    // stage one matched), falling back to the first for exotic partial splits.
    private static ClassDeclarationSyntax? FindDeclaration(INamedTypeSymbol classSymbol, CancellationToken ct) {
        ClassDeclarationSyntax? first = null;
        foreach (var reference in classSymbol.DeclaringSyntaxReferences) {
            if (reference.GetSyntax(ct) is not ClassDeclarationSyntax decl)
                continue;

            first ??= decl;
            if (decl.BaseList is not null)
                return decl;
        }

        return first;
    }

    // The contracts a [FeatureVariant] class is selected for — exactly what its [Service] registers under (shared
    // resolver), so a handler injecting any of them is wrapped in the async-resolving proxy. A [FeatureVariant]
    // without [Service] is reported by the variant generator (ELVAR007); here it simply contributes no contracts.
    private static EquatableArray<string> GetVariantContractFqns(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
            return EquatableArray<string>.Empty;

        var serviceAttr = ServiceContractResolver.FindServiceAttribute(classSymbol);
        if (serviceAttr is null)
            return EquatableArray<string>.Empty;

        return ServiceContractResolver.ResolveContractFqns(
            classSymbol, serviceAttr, SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static EquatableArray<string> FlattenSortedDistinct(ImmutableArray<EquatableArray<string>> groups) {
        if (groups.IsDefaultOrEmpty)
            return EquatableArray<string>.Empty;

        return groups
            .SelectMany(static group => group.AsImmutableArray)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToImmutableArray();
    }

    private static HandlerInfo? GetHandlerInfo(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        Compilation compilation,
        EquatableArray<HandlerDecoratorDiscovery.Declaration> decoratorDeclarations,
        bool isHost,
        IReadOnlyList<(string Namespace, bool Reads)> moduleAuditDefaults,
        bool? assemblyAuditDefault,
        EquatableArray<ModuleScanner.Module> modules,
        HashSet<string>? variantContracts,
        HashSet<string>? noRetryPolicies,
        ValidatableTypeWalker.Context? validationWalk,
        IReadOnlyList<(string Namespace, int TelemetryMode)> moduleTelemetryDefaults,
        IReadOnlyDictionary<string, int> serviceScopeFacts,
        VisibilityWalk? visibilityWalk,
        string rootNamespace,
        CancellationToken ct) {
        ct.ThrowIfCancellationRequested();

        // Re-validated against the current compilation: a cached candidate can drift (e.g. its base class in
        // another file stopped implementing IHandler<,>) without its own tree changing.
        if (classSymbol.IsAbstract || classSymbol.IsGenericType)
            return null;

        var handlerInterface = FindHandlerInterface(classSymbol);
        if (handlerInterface is null)
            return null;

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var requestType = handlerInterface.TypeArguments[0];
        var handlerFqn = classSymbol.ToDisplayString(fmt);
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        // A handler with declared errors (ADR-0170) has two response types. Its pipeline runs over its own result
        // (ADR-0210), so the decorators are closed over that; the transports, the schema and the handler's metadata see
        // Result<T>, which is what the rest of the discovery reads.
        var pipelineResponseType = handlerInterface.TypeArguments[1];
        var errorUnion = ParseErrorUnion(classDecl, classSymbol, pipelineResponseType, handlerFqn, diagnostics);
        var responseType = ErrorUnionShape.TransportResponse(pipelineResponseType, compilation);
        var requestFqn = requestType.ToDisplayString(fmt);
        var responseFqn = responseType.ToDisplayString(fmt);
        var handlerName = classSymbol.Name;
        var ns = classSymbol.ContainingNamespace?.ToDisplayString() ?? "";

        var decorators = ResolveDecorators(
            decoratorDeclarations, ns, modules, isHost, requestType, pipelineResponseType, compilation, fmt);

        var isEventConsumer = IsEventConsumerRequest(requestType, compilation);
        var scopeValue = ParseHandlerScope(classSymbol);
        // The operation's name and resources (ADR-0141): the name is the implicit permission and the audit action, the
        // resources the default tags a query is cached under and a command invalidates.
        var module = ModuleScanner.FindBest(ns, modules.AsImmutableArray);
        var operationName = OperationDefaults.OperationName(classSymbol, module?.Name);
        var resources = RpcMethodEmission.ReadResources(classSymbol, requestType, null).Resolve(operationName);
        var cacheable = ParseCacheable(
            classDecl, classSymbol, requestType, responseType, compilation, fmt, isEventConsumer, resources,
            diagnostics);
        var cacheInvalidation = ParseCacheInvalidation(
            classSymbol, requestType, responseType, compilation, isEventConsumer, cacheable is not null, scopeValue,
            resources);
        var resiliencePolicyName = ParseResilient(classDecl, classSymbol, requestType, compilation, diagnostics);
        diagnostics.AddRange(ValidateCacheMetadata(classSymbol, cacheable, cacheInvalidation));

        // A handler is an operation exactly when it carries [Operation] (ADR-0245): only an operation has a permission and
        // a way in (ADR-0246). A statement about callers on one that is not is ELAUTH019, and [Operation] on an event
        // consumer is ELAUTH022, after which the consumer is registered as no operation.
        var isOperation = OperationDefaults.IsOperation(classSymbol)
                          && !CheckOperationOnEventConsumer(
                              classSymbol, isEventConsumer, classDecl.Identifier.GetLocation(), handlerFqn,
                              diagnostics.Add);
        CheckCallerStatements(classSymbol, classDecl.Identifier.GetLocation(), handlerFqn, diagnostics.Add);
        CheckRequirePermissions(
            classSymbol, classDecl.Identifier.GetLocation(), handlerFqn, compilation, diagnostics.Add);
        CheckAnonymousResourceRule(classSymbol, classDecl.Identifier.GetLocation(), handlerFqn, diagnostics.Add);
        var (hasAuthorization, operationPermission, resourceBindings, memberPermissions) = ParseAuthorization(
            classDecl, classSymbol, requestType, responseType, compilation, isOperation, operationName,
            rootNamespace, diagnostics);

        var hasFeatureGates = ParseFeatureGates(classDecl, classSymbol, responseType, compilation, diagnostics);
        var hasOptionalSources = HasOptionalSources(classSymbol, responseType, compilation);

        var hasValidation = ParseValidation(
            classDecl, classSymbol, requestType, responseType, compilation, validationWalk, diagnostics);

        var idempotent = ParseIdempotent(
            classDecl, classSymbol, requestType, responseType, compilation, fmt, cacheable, diagnostics);

        // ELHTTP007: a streamed file is written after the pipeline and cannot be stored, so neither decorator could
        // replay it; attached, both would fail at the first call.
        if ((cacheable is not null || idempotent is not null)
            && TryGetResultValueFqn(responseType, fmt) == ElarionGeneratorConventions.StreamedFileResponseTypeFqn) {
            diagnostics.Add(DiagnosticInfo.Create(
                StreamedFileCannotBeReplayedDescriptor,
                classDecl.Identifier.GetLocation(),
                handlerFqn,
                cacheable is not null ? "[Cacheable]" : "[Idempotent]"));
            cacheable = null;
            idempotent = null;
        }

        // The inbox (ADR-0022): an integration-event consumer without explicit [Idempotent] gets a synthesized
        // Consumer-scoped policy by default, keyed on the delivered message id. [AllowDuplicates] opts out
        // (the transaction stage mirrors this, wrapping the opted-out consumer in the plain transaction).
        idempotent ??= ParseInbox(
            classDecl, classSymbol, requestType, responseType, compilation, fmt, diagnostics);

        // ELPIPE004 (warning): a retrying [Resilient] policy around a command without [Idempotent] risks double
        // execution. ResilienceDecorator sits OUTSIDE TransactionDecorator, whose finalizing commit deliberately
        // runs on CancellationToken.None — so a per-attempt Polly timeout abandons the attempt without waiting
        // for the delegate, the in-flight commit completes in the background, TimeoutRejectedException is not an
        // OCE so the retry fires, and the command executes and commits twice. [Idempotent] turns the retry into
        // a replay of the first committed outcome. A policy provably declared without retry in this compilation
        // is exempt; an unknown name (referenced assembly, imperative registration) warns conservatively.
        // Integration-event consumers never reach here: the default inbox (or their non-command request when
        // [AllowDuplicates] opts out) keeps them off the command path.
        if (resiliencePolicyName is not null && idempotent is null &&
            RequestImplementsMarker(requestType, compilation, CommandMarkerMetadataName) &&
            noRetryPolicies?.Contains(resiliencePolicyName) != true)
            diagnostics.Add(DiagnosticInfo.Create(
                ResilientCommandWithoutIdempotentDescriptor,
                classDecl.Identifier.GetLocation(),
                handlerFqn,
                resiliencePolicyName,
                requestFqn));

        var audit = ParseAudit(
            classSymbol, requestType, compilation, moduleAuditDefaults, assemblyAuditDefault,
            isEventConsumer, operationName, module?.Name);

        var variantContractDeps = GetVariantContractDeps(classSymbol, variantContracts, fmt);

        // The transaction stage (ADR-0146): a command, or an integration-event consumer that opted out of the inbox with
        // [AllowDuplicates], gets a unit of work of its own unless it declared [NoTransaction] or the idempotency stage
        // owns it ([Idempotent], the inbox). Queries and domain-event consumers run in the caller's transaction or none.
        // The handler of a queue's message or of a journal's entry (ADR-0275) has one as well: its effect and the end of its messages commit together.
        var journal = ParseJournal(classDecl, classSymbol, requestType, handlerFqn, diagnostics);
        var queue = ParseQueue(classDecl, classSymbol, requestType, handlerFqn, diagnostics);
        var hasTransaction = idempotent is null
                             && !HasNoTransaction(classSymbol)
                             && (RequestImplementsMarker(requestType, compilation, CommandMarkerMetadataName)
                                 || RequestImplementsMarker(requestType, compilation, IntegrationEventMetadataName)
                                 || queue is not null || journal is not null);
        // An integration-event consumer with [NoTransaction] has none where its delivery is a job (spec 0104), so it
        // declares nothing about one; under [Idempotent] the attribute changes nothing.
        var hasNoTransaction = HasNoTransaction(classSymbol);
        var idempotencyOwnsUnit = idempotent is not null && !(idempotent.Owner is not null && hasNoTransaction);
        // [Transaction] (ADR-0147): what the command declares about its unit of work, for whichever stage owns it.
        var transaction = ParseTransaction(
            classDecl, classSymbol, handlerFqn, hasTransaction, idempotencyOwnsUnit, HasExclusive(classSymbol),
            idempotent?.Owner is not null, diagnostics);
        // [Exclusive] (ADR-0156): the advisory locks the exclusive stage takes inside the unit of work.
        var exclusive = ParseExclusive(
            classDecl, classSymbol, requestType, handlerFqn, hasTransaction || idempotencyOwnsUnit, isEventConsumer,
            diagnostics);
        // [Job] and [JobKey] (ADR-0221): a command the job store enqueues and runs.
        var job = ParseJob(classDecl, classSymbol, requestType, compilation, handlerFqn, hasTransaction, diagnostics);
        // Section 4.9 of the concurrency proposal: a lock taken where no transaction of the handler's own holds it.
        if (!hasTransaction && idempotent is null && !isEventConsumer)
            CheckLocksWithoutUnitOfWork(classSymbol, compilation, handlerFqn, diagnostics, ct);

        // Event consumers answer the event bus, not a caller, so there is nobody to hide a member from.
        var visibility = isEventConsumer
            ? null
            : ParseVisibility(classDecl, classSymbol, responseType, visibilityWalk, diagnostics);

        // A previewable command (ADR-0104) gets the preview decorator; ELPREV001 when its response cannot carry a
        // fingerprint.
        var previewOutcomeFqn = ParsePreviewable(
            classDecl, classSymbol, requestType, responseType, compilation, fmt, diagnostics);

        // Declared upload limits (ADR-0100) get the upload-limits decorator; an event is never an upload request.
        var uploadLimits = isEventConsumer ? null : ParseUploadLimits(requestType, compilation, diagnostics);
        VerifySortMaps(classDecl, classSymbol, diagnostics);
        var rateLimit = isOperation && RateLimitDiscovery.ReadPolicy(classSymbol) is { } policy
            ? new RateLimitInfo(policy, operationName)
            : null;
        if (rateLimit is not null && !ResponseSupportsFailure(responseType, compilation)) {
            diagnostics.Add(DiagnosticInfo.Create(
                RateLimitResponseNotFailureCapable, classDecl.Identifier.GetLocation(), handlerFqn, responseFqn));
            rateLimit = null;
        }

        if (scopeValue == 1) {
            VerifySingletonHandler(
                classDecl, classSymbol, handlerFqn, fmt, serviceScopeFacts,
                decorators, hasTransaction, cacheable, cacheInvalidation, hasAuthorization, operationPermission is not null,
                hasFeatureGates, hasValidation,
                idempotent, audit, variantContractDeps, diagnostics, visibility is not null,
                uploadLimits is { Members.IsEmpty: false }, rateLimit is not null);
            VerifySingletonPreview(classDecl, handlerFqn, previewOutcomeFqn, diagnostics);
        }

        return new HandlerInfo(
            handlerFqn,
            handlerName,
            requestFqn,
            responseFqn,
            ns,
            decorators,
            resiliencePolicyName,
            cacheable,
            cacheInvalidation,
            hasAuthorization,
            operationPermission,
            resourceBindings,
            hasFeatureGates,
            hasValidation,
            idempotent,
            audit,
            variantContractDeps,
            // Event consumers register keyed by their own FQN so N of them coexist for one event; a command/query
            // stays unkeyed (exactly one handler per request, resolvable typed-direct).
            isEventConsumer || journal is not null ? handlerFqn : null,
            // [HandlerTelemetry] leveled resolution (ADR-0066): None means no observability decorator at all.
            ResolveTelemetryMode(classSymbol, compilation, moduleTelemetryDefaults) == 0,
            scopeValue,
            diagnostics.ToImmutable(),
            visibility,
            previewOutcomeFqn,
            uploadLimits,
            memberPermissions,
            hasTransaction,
            !isHost,
            transaction,
            exclusive,
            errorUnion,
            hasOptionalSources,
            job,
            isOperation,
            hasNoTransaction,
            queue,
            journal,
            rateLimit);
    }

    private const string OptionalSourceAttributeMetadataName = "Elarion.Abstractions.Modules.OptionalSourceAttribute";

    // Whether the optional-source gate attaches (ADR-0171): the handler names a module with [OptionalSource]. Like the
    // feature gate it answers not-found, so the response must be able to carry a failure; ModuleReadManifestGenerator
    // reports a handler whose response cannot (ELMOD026), which fails the build, so the gate is never silently skipped.
    private static bool HasOptionalSources(INamedTypeSymbol classSymbol, ITypeSymbol responseType, Compilation compilation) {
        var named = classSymbol.GetAttributes().Any(static attribute =>
            attribute.AttributeClass?.ToDisplayString() == OptionalSourceAttributeMetadataName &&
            attribute.ConstructorArguments.Length > 0 &&
            attribute.ConstructorArguments[0].Value is string module &&
            module.Trim().Length > 0);
        return named && ResponseSupportsFailure(responseType, compilation);
    }

    private const string NoTransactionAttributeMetadataName = "Elarion.Abstractions.Pipeline.NoTransactionAttribute";

    /// <summary>Whether the handler or a base class declares <c>[NoTransaction]</c>.</summary>
    internal static bool HasNoTransaction(INamedTypeSymbol handler) {
        for (var current = handler; current is not null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == NoTransactionAttributeMetadataName)
                    return true;

        return false;
    }

    // Decides whether the framework ValidationDecorator attaches to this handler (ADR-0027). Attachment is a
    // compile-time presence decision like authorization/feature gating: the request type's graph carries
    // DataAnnotations validation metadata (the shared ValidatableTypeWalker computation, identical to what the
    // ValidationResolverGenerator registers) and the compilation references Elarion.Validation. A validation
    // failure returns TResponse.Failure(AppError.Validation(...)), so the response must implement
    // IResultFailureFactory<TResponse> — otherwise ELVAL001, mirroring ELAUTH001.
    private static bool ParseValidation(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        ITypeSymbol responseType,
        Compilation compilation,
        ValidatableTypeWalker.Context? validationWalk,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        // No Elarion.Validation reference => no attach; the resolver generator's ELVAL002 already warns.
        if (validationWalk is null)
            return false;

        if (!ValidatableTypeWalker.IsValidatable(requestType, validationWalk))
            return false;

        if (!ResponseSupportsFailure(responseType, compilation)) {
            diagnostics.Add(DiagnosticInfo.Create(
                ValidationResponseNotFailureCapable,
                classDecl.Identifier.GetLocation(),
                classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                responseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
            return false;
        }

        return true;
    }

    // A handler whose constructor injects a variant contract is registered behind the async-resolving proxy so the
    // contract's variant is awaited (per user) before the handler is built. Returns the distinct variant contracts
    // the handler depends on, in constructor-parameter order; empty for the common (no-variant) case.
    private const string FromKeyedServicesAttributeFqn =
        "Microsoft.Extensions.DependencyInjection.FromKeyedServicesAttribute";

    private static EquatableArray<string> GetVariantContractDeps(
        INamedTypeSymbol classSymbol,
        HashSet<string>? variantContracts,
        SymbolDisplayFormat fmt) {
        if (variantContracts is null)
            return EquatableArray<string>.Empty;

        var constructor = SelectConstructor(classSymbol);
        if (constructor is null)
            return EquatableArray<string>.Empty;

        ImmutableArray<string>.Builder? builder = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in constructor.Parameters) {
            // A [FromKeyedServices(...)] parameter pins a specific keyed implementation — DI resolves it
            // directly, bypassing variant selection — so it must not force the proxy (or warm a switch the
            // handler never consults; with no default and no allocation that warm would even fail the call).
            if (IsKeyedServiceParameter(parameter))
                continue;

            var parameterFqn = parameter.Type.ToDisplayString(fmt);
            if (variantContracts.Contains(parameterFqn) && seen.Add(parameterFqn)) {
                builder ??= ImmutableArray.CreateBuilder<string>();
                builder.Add(parameterFqn);
            }
        }

        return builder is null ? EquatableArray<string>.Empty : builder.ToImmutable();
    }

    // --- Singleton handler verification (ADR-0066, ELSG011-013) ---

    private const string HandlerScopeAttributeMetadataName = "Elarion.Abstractions.HandlerScopeAttribute";

    /// <summary>
    /// The [HandlerScope(…)] value (ServiceScope enum int) of any handler, operation or not; Scoped (0) when undeclared.
    /// </summary>
    private static int ParseHandlerScope(INamedTypeSymbol classSymbol) {
        foreach (var attribute in classSymbol.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != HandlerScopeAttributeMetadataName)
                continue;

            if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int scope)
                return scope;
        }

        return 0;
    }

    /// <summary>One [Service] class's lifetime facts: every contract FQN plus its own FQN, with the scope.</summary>
    private static EquatableArray<ServiceScopeFact> GetServiceScopeFacts(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
            return EquatableArray<ServiceScopeFact>.Empty;

        var serviceAttr = ServiceContractResolver.FindServiceAttribute(classSymbol);
        if (serviceAttr is null)
            return EquatableArray<ServiceScopeFact>.Empty;

        var scope = 0;
        foreach (var named in serviceAttr.NamedArguments)
            if (named.Key == "Scope" && named.Value.Value is int declared)
                scope = declared;

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var builder = ImmutableArray.CreateBuilder<ServiceScopeFact>();
        foreach (var contract in ServiceContractResolver.ResolveContractFqns(classSymbol, serviceAttr, fmt))
            builder.Add(new ServiceScopeFact(contract, scope));
        builder.Add(new ServiceScopeFact(classSymbol.ToDisplayString(fmt), scope));
        return builder.ToImmutable();
    }

    private static EquatableArray<ServiceScopeFact> FlattenServiceScopeFacts(
        ImmutableArray<EquatableArray<ServiceScopeFact>> groups) {
        if (groups.IsDefaultOrEmpty)
            return EquatableArray<ServiceScopeFact>.Empty;

        return groups
            .SelectMany(static group => group.AsImmutableArray)
            .Distinct()
            .OrderBy(static fact => fact.Fqn, StringComparer.Ordinal)
            .ThenBy(static fact => fact.ScopeValue)
            .ToImmutableArray();
    }

    // A contract declared by two [Service] classes with DIFFERENT scopes is ambiguous: drop it to Unknown
    // (ELSG012) rather than trusting either declaration.
    private static IReadOnlyDictionary<string, int> BuildServiceScopeFactMap(
        EquatableArray<ServiceScopeFact> facts) {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var conflicted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fact in facts) {
            if (conflicted.Contains(fact.Fqn))
                continue;

            if (map.TryGetValue(fact.Fqn, out var existing)) {
                if (existing != fact.ScopeValue) {
                    map.Remove(fact.Fqn);
                    conflicted.Add(fact.Fqn);
                }

                continue;
            }

            map[fact.Fqn] = fact.ScopeValue;
        }

        return map;
    }

    private static void VerifySingletonHandler(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        string handlerFqn,
        SymbolDisplayFormat fmt,
        IReadOnlyDictionary<string, int> serviceScopeFacts,
        ImmutableArray<DecoratorInfo> decorators,
        bool hasTransaction,
        CacheableInfo? cacheable,
        CacheInvalidationInfo? cacheInvalidation,
        bool hasAuthorization,
        bool hasImplicitAuthorization,
        bool hasFeatureGates,
        bool hasValidation,
        IdempotentInfo? idempotent,
        AuditInfo? audit,
        EquatableArray<string> variantContractDeps,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        bool hasVisibility,
        bool hasUploadLimits,
        bool hasRateLimit) {
        var location = classDecl.Identifier.GetLocation();

        // ELSG013: every pipeline feature whose decorator resolves per-dispatch services when the chain is
        // built. A singleton chain is built once from the root provider, so these are captive-dependency bugs
        // (and with scope validation, startup failures). [Resilient] is deliberately absent: the resilience
        // runner is a singleton.
        void ScopedPipelineFeature(string feature) {
            diagnostics.Add(DiagnosticInfo.Create(
                SingletonHandlerScopedPipelineDescriptor, location, handlerFqn, feature));
        }

        if (idempotent is not null) ScopedPipelineFeature("[Idempotent] (or the default integration-event inbox)");
        if (hasTransaction)
            ScopedPipelineFeature("the transaction of a command (declare [NoTransaction] when it needs none)");
        if (audit is not null) ScopedPipelineFeature("[Auditable] audit recording");
        if (cacheable is not null) ScopedPipelineFeature("[Cacheable] result caching");
        if (cacheInvalidation is not null) ScopedPipelineFeature("[CacheInvalidate] cache invalidation");
        if (hasImplicitAuthorization)
            ScopedPipelineFeature(
                "the operation's implicit permission (declare [AllowAnonymous] when every caller may call it)");
        else if (hasAuthorization) ScopedPipelineFeature("an authorization requirement");
        if (hasFeatureGates) ScopedPipelineFeature("a [FeatureGate]");
        if (hasValidation) ScopedPipelineFeature("request validation");
        if (hasVisibility) ScopedPipelineFeature("a response member visible by permission ([VisibleWith])");
        if (hasUploadLimits) ScopedPipelineFeature("declared upload limits ([UploadLimits])");
        if (hasRateLimit) ScopedPipelineFeature("a rate limit ([RateLimit])");
        if (!variantContractDeps.IsEmpty) ScopedPipelineFeature("a feature-variant dependency");

        foreach (var decorator in decorators)
        foreach (var dependency in decorator.ExtraDependencies) {
            if (dependency.IsHandlerMetadata)
                continue;

            // An application decorator must only pull singleton dependencies into a singleton chain.
            if (serviceScopeFacts.TryGetValue(dependency.Fqn, out var scope) && scope == 1)
                continue;

            if (IsKnownSingletonFqn(dependency.Fqn))
                continue;

            ScopedPipelineFeature($"decorator '{decorator.OpenGenericFqn}' (dependency '{dependency.Fqn}')");
        }

        // ELSG011/ELSG012: every constructor dependency must be provably singleton.
        var constructor = SelectConstructor(classSymbol);
        if (constructor is null)
            return;

        foreach (var parameter in constructor.Parameters) {
            if (IsKeyedServiceParameter(parameter)) {
                // A keyed registration's lifetime is invisible here; conservative — verify or keep scoped.
                diagnostics.Add(DiagnosticInfo.Create(
                    SingletonHandlerUnverifiableDependencyDescriptor, location, handlerFqn,
                    parameter.Type.ToDisplayString(fmt)));
                continue;
            }

            switch (ServiceLifetimeKnowledge.Classify(parameter.Type, fmt, serviceScopeFacts)) {
                case ServiceLifetimeKnowledge.Classification.Singleton:
                    break;
                case ServiceLifetimeKnowledge.Classification.ScopedOrTransient:
                    diagnostics.Add(DiagnosticInfo.Create(
                        SingletonHandlerScopedDependencyDescriptor, location, handlerFqn,
                        parameter.Type.ToDisplayString(fmt), "scoped or transient"));
                    break;
                default:
                    diagnostics.Add(DiagnosticInfo.Create(
                        SingletonHandlerUnverifiableDependencyDescriptor, location, handlerFqn,
                        parameter.Type.ToDisplayString(fmt)));
                    break;
            }
        }
    }

    // The framework-singleton check reused for decorator extra dependencies (string FQNs, no symbol at hand).
    private static bool IsKnownSingletonFqn(string fqn) {
        return fqn is "global::System.TimeProvider"
                   or "global::Elarion.Abstractions.Serialization.IElarionJsonSerialization"
                   or "global::Elarion.Abstractions.Resilience.IResiliencePipelineRunner"
                   or "global::Elarion.Abstractions.Resilience.IResiliencePolicyCatalog"
                   or "global::Microsoft.Extensions.Logging.ILoggerFactory"
               || fqn.StartsWith("global::Microsoft.Extensions.Logging.ILogger<", StringComparison.Ordinal)
               || fqn.StartsWith("global::Microsoft.Extensions.Options.IOptions<", StringComparison.Ordinal);
    }

    private static bool IsKeyedServiceParameter(IParameterSymbol parameter) {
        foreach (var attribute in parameter.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == FromKeyedServicesAttributeFqn)
                return true;

        return false;
    }

    // The constructor DI resolves: the public instance constructor with the most parameters (greedy selection).
    private static IMethodSymbol? SelectConstructor(INamedTypeSymbol classSymbol) {
        IMethodSymbol? best = null;
        foreach (var constructor in classSymbol.InstanceConstructors) {
            if (constructor.DeclaredAccessibility != Accessibility.Public)
                continue;

            if (best is null || constructor.Parameters.Length > best.Parameters.Length)
                best = constructor;
        }

        return best;
    }

    // True when the request implements the named event marker (IDomainEvent/IIntegrationEvent) — i.e. the handler
    // is an event-consumer handler. Used to keep pipeline pieces that assume a command/query off consumers.
    internal static bool RequestImplementsMarker(ITypeSymbol requestType, Compilation compilation,
        string markerMetadataName) {
        var markerSymbol = compilation.GetTypeByMetadataName(markerMetadataName);
        if (markerSymbol is null)
            return false;

        foreach (var iface in requestType.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(iface, markerSymbol))
                return true;

        return SymbolEqualityComparer.Default.Equals(requestType, markerSymbol);
    }

    private static bool IsEventConsumerRequest(ITypeSymbol requestType, Compilation compilation) {
        return RequestImplementsMarker(requestType, compilation, DomainEventMetadataName) ||
               RequestImplementsMarker(requestType, compilation, IntegrationEventMetadataName);
    }

    private static INamedTypeSymbol? FindHandlerInterface(INamedTypeSymbol classSymbol) {
        foreach (var iface in classSymbol.AllInterfaces)
            if (iface.OriginalDefinition.ToDisplayString() == "Elarion.Abstractions.IHandler<TRequest, TResponse>")
                return iface;

        return null;
    }

    // [Resilient] is Inherited = false, so only the directly-declared attribute is read. A domain-event consumer
    // must never be resilient: its handler runs inline within the publisher's live transaction, so a Polly retry
    // would re-apply tracked mutations — ELPIPE003, and the policy is dropped so no ResilienceDecorator attaches.
    // (Integration-event consumers run on a fresh post-commit scope, so they may be resilient.)
    private static string? ParseResilient(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        Compilation compilation,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        var attribute = classSymbol.GetAttributes()
            .FirstOrDefault(candidate => candidate.AttributeClass?.ToDisplayString() == ResilientAttributeMetadataName);
        if (attribute is null ||
            attribute.ConstructorArguments.Length == 0 ||
            attribute.ConstructorArguments[0].Value is not string policyName ||
            string.IsNullOrWhiteSpace(policyName))
            return null;

        if (RequestImplementsMarker(requestType, compilation, DomainEventMetadataName)) {
            diagnostics.Add(DiagnosticInfo.Create(
                ResilientOnDomainEventDescriptor,
                classDecl.Identifier.GetLocation(),
                classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                requestType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
            return null;
        }

        return policyName;
    }

    // Reduces a [ResiliencePolicy] declaration to (name, retry-ness) for ELPIPE004. Retry-ness mirrors the
    // ResiliencePolicyRegistrationGenerator's parse: any retry option present enables retry generation with a
    // default MaxRetryAttempts of 3, so a declaration retries unless it configures no retry option at all
    // (timeout-only) or sets MaxRetryAttempts = 0 explicitly. Nameless/blank declarations are dropped — they
    // are ELRES001 territory and can never match a [Resilient] reference.
    private static PolicyRetryCandidate? GetPolicyRetryCandidate(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.Attributes.Length == 0)
            return null;

        var attribute = ctx.Attributes[0];
        if (attribute.ConstructorArguments.Length == 0 ||
            attribute.ConstructorArguments[0].Value is not string name ||
            string.IsNullOrWhiteSpace(name))
            return null;

        var hasRetryOption = false;
        var maxRetryAttempts = 3;
        foreach (var namedArgument in attribute.NamedArguments)
            switch (namedArgument.Key) {
                case "MaxRetryAttempts":
                    hasRetryOption = true;
                    if (namedArgument.Value.Value is int max)
                        maxRetryAttempts = max;
                    break;
                case "Delay":
                case "Backoff":
                case "MaxDelay":
                case "UseJitter":
                    hasRetryOption = true;
                    break;
            }

        return new PolicyRetryCandidate(name, hasRetryOption && maxRetryAttempts != 0);
    }

    // The provably-no-retry policy names: declared in this compilation and never with retry configured. A name
    // duplicated with any retrying declaration is excluded (duplicates are ELRES002 errors, but this stage must
    // not pick a winner). Sorted for a deterministic, value-equatable pipeline output.
    private static EquatableArray<string> FlattenNoRetryPolicyNames(
        ImmutableArray<PolicyRetryCandidate?> candidates) {
        if (candidates.IsDefaultOrEmpty)
            return EquatableArray<string>.Empty;

        HashSet<string>? retrying = null;
        HashSet<string>? noRetry = null;
        foreach (var candidate in candidates) {
            if (candidate is null)
                continue;

            if (candidate.HasRetry)
                (retrying ??= new HashSet<string>(StringComparer.Ordinal)).Add(candidate.Name);
            else
                (noRetry ??= new HashSet<string>(StringComparer.Ordinal)).Add(candidate.Name);
        }

        if (noRetry is null)
            return EquatableArray<string>.Empty;

        if (retrying is not null)
            noRetry.ExceptWith(retrying);

        return noRetry
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToImmutableArray();
    }

    // Yields every attribute declared on the handler and — because the authorization/feature-gate attributes all
    // declare Inherited = true — on each of its base types, from most-derived to least. This matches the runtime
    // HandlerMetadata path, which reads attributes with GetCustomAttributes(inherit: true). Ordering the
    // most-derived first means an [AllowAnonymous] override on a derived handler is seen before any base
    // requirement (though presence anywhere still opens the handler). Attributes whose own definition is
    // Inherited = false (e.g. [Cacheable]/[Idempotent]/[Resilient]) must NOT use this walker — they are read via
    // classSymbol.GetAttributes() so they stay directly-declared-only, consistent with their declaration.
    private static IEnumerable<AttributeData> EnumerateInheritedAttributes(INamedTypeSymbol classSymbol) {
        for (var current = classSymbol; current is not null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes())
                yield return attribute;
    }

    // Decides whether the authorization decorator attaches to this handler, and which implicit permission it passes
    // (ADR-0141, ADR-0245). The decorator is a framework stage, so attachment is a compile-time presence decision the
    // generator makes by inspecting the handler symbol. Every operation is authorized: by the requirements it declares,
    // or — when it declares no caller requirement — by the implicit one, an authenticated caller holding the permission
    // named like the operation. [AllowAnonymous] opens an operation. A handler that is no operation says nothing about
    // callers (ELAUTH019), so the decorator attaches to it only for its [RequireResource], inside its guard. A response
    // that cannot carry a refusal takes no implicit requirement (on an operation that is ELRPC002), while a declared
    // requirement on such a handler is ELAUTH001.
    private static (bool HasAuthorization, string? OperationPermission, EquatableArray<ResourceBindingInfo>
        ResourceBindings, EquatableArray<MemberPermissionDiscovery.Requirement> MemberPermissions) ParseAuthorization(
            ClassDeclarationSyntax classDecl,
            INamedTypeSymbol classSymbol,
            ITypeSymbol requestType,
            ITypeSymbol responseType,
            Compilation compilation,
            bool isOperation,
            string operationName,
            string rootNamespace,
            ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        EquatableArray<ResourceBindingInfo> noBindings = ImmutableArray<ResourceBindingInfo>.Empty;
        EquatableArray<MemberPermissionDiscovery.Requirement> noMemberPermissions =
            ImmutableArray<MemberPermissionDiscovery.Requirement>.Empty;

        var hasExplicit = false;
        var resourceAttributes = new List<AttributeData>();
        // The authorization attributes all declare Inherited = true, so a [Require*]/[AllowAnonymous] on a BASE
        // handler class must be honored — mirroring the runtime HandlerMetadata path, which reads them via
        // GetCustomAttributes(inherit: true). The AllowMultiple=true [Require*] accumulate across the chain.
        foreach (var attribute in EnumerateInheritedAttributes(classSymbol))
            switch (attribute.AttributeClass?.ToDisplayString()) {
                case RequireClaimAttributeMetadataName:
                case RequirePermissionAttributeMetadataName:
                case RequireRoleAttributeMetadataName:
                case RequirePolicyAttributeMetadataName:
                case MemberPermissionDiscovery.AttributeMetadataName:
                case OperationDefaults.RequireAuthenticatedAttribute:
                    // On a handler that is no operation these are ELAUTH019, so they attach nothing.
                    hasExplicit |= isOperation;
                    break;
                case RequireResourceAttributeMetadataName:
                    hasExplicit = true;
                    resourceAttributes.Add(attribute);
                    break;
            }

        // AllowAnonymous wins: the operation is public, so no decorator is attached (on a handler that is no operation it
        // is ELAUTH019).
        if (OperationDefaults.IsAnonymous(classSymbol))
            return (false, null, noBindings, noMemberPermissions);

        var canRefuse = ResponseSupportsFailure(responseType, compilation);
        var operationPermission = OperationDefaults.TakesImplicitRequirement(classSymbol, canRefuse)
            ? operationName
            : null;
        if (!hasExplicit && operationPermission is null)
            return (false, null, noBindings, noMemberPermissions);

        // Denial returns TResponse.Failure(...), which needs IResultFailureFactory<TResponse>. Without it a declared
        // check could not short-circuit and would be silently skipped — report ELAUTH001 instead of failing open.
        if (!canRefuse) {
            diagnostics.Add(DiagnosticInfo.Create(
                AuthorizationResponseNotFailureCapable,
                classDecl.Identifier.GetLocation(),
                classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                responseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
            return (false, null, noBindings, noMemberPermissions);
        }

        var bindings = BuildResourceBindings(classDecl, classSymbol, requestType, resourceAttributes, diagnostics);
        var memberPermissions = isOperation
            ? ReadMemberPermissions(classSymbol, requestType, compilation, rootNamespace, diagnostics)
            : noMemberPermissions;
        return (true, operationPermission, bindings, memberPermissions);
    }

    // ADR-0121: each [RequirePermissionFor] is bound like a [RequireResource] — a compile-checked member path emitted as
    // a typed accessor — with its AnyOf catalog references resolved against this compilation's root namespace.
    // Shared with the stream generator.
    internal static EquatableArray<MemberPermissionDiscovery.Requirement> ReadMemberPermissions(
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        Compilation compilation,
        string rootNamespace,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        return MemberPermissionDiscovery.Read(classSymbol, requestType, compilation, diagnostics.Add)
            .Select(requirement => requirement with {
                AnyOf = requirement.AnyOf
                    .Select(expression => MemberPermissionDiscovery.ResolveCatalog(expression, rootNamespace))
                    .ToEquatableArray()
            })
            .ToEquatableArray();
    }

    // ADR-0012 Tier 1: a [RequireResource] references the resource id by a compile-checked path on the request.
    // The path is validated against the request type and emitted as a typed accessor; an unresolvable path is
    // ELAUTH002 (never a runtime surprise).
    // ResourceDenial.NotFound's value in Elarion.Abstractions.
    private const int ResourceDenialNotFound = 1;

    internal static EquatableArray<ResourceBindingInfo> BuildResourceBindings(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        List<AttributeData> resourceAttributes,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        if (resourceAttributes.Count == 0)
            return ImmutableArray<ResourceBindingInfo>.Empty;

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var builder = ImmutableArray.CreateBuilder<ResourceBindingInfo>();
        foreach (var attribute in resourceAttributes) {
            if (AttributeBinding.HasUnboundArgument(attribute)) {
                diagnostics.Add(DiagnosticInfo.Create(
                    ResourceRequirementUnreadable,
                    classDecl.Identifier.GetLocation(),
                    classSymbol.ToDisplayString(fmt)));
                continue;
            }

            if (attribute.ConstructorArguments.Length == 0 ||
                attribute.ConstructorArguments[0].Value is not INamedTypeSymbol resourceType)
                continue;

            var operation = "read";
            var idPath = "Id";
            string? resourceTypeName = null;
            var denyAsNotFound = false;
            foreach (var named in attribute.NamedArguments)
                if (named.Key == "Operation" && named.Value.Value is string op && op.Length > 0)
                    operation = op;
                else if (named.Key == "Id" && named.Value.Value is string id && id.Length > 0)
                    idPath = id;
                else if (named.Key == "ResourceTypeName" && named.Value.Value is string typeName && typeName.Length > 0)
                    resourceTypeName = typeName;
                else if (named.Key == "DenyAs" && named.Value.Value is int denyAs)
                    denyAsNotFound = denyAs == ResourceDenialNotFound;

            if (!ResourcePathResolves(requestType, idPath)) {
                diagnostics.Add(DiagnosticInfo.Create(
                    ResourceIdPathNotFound,
                    classDecl.Identifier.GetLocation(),
                    classSymbol.ToDisplayString(fmt),
                    idPath,
                    requestType.ToDisplayString(fmt)));
                continue;
            }

            builder.Add(new ResourceBindingInfo(resourceType.ToDisplayString(fmt), operation, idPath,
                resourceTypeName, denyAsNotFound));
        }

        return builder.ToImmutable();
    }

    internal static bool ResourcePathResolves(ITypeSymbol requestType, string path) {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var current = requestType;
        foreach (var rawSegment in path.Split('.')) {
            var segment = rawSegment.Trim();
            if (segment.Length == 0)
                return false;

            var property = FindPublicInstanceProperty(current, segment);
            if (property is null)
                return false;

            current = property.Type;
        }

        return true;
    }

    private static IPropertySymbol? FindPublicInstanceProperty(ITypeSymbol type, string name) {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers(name))
                if (member is IPropertySymbol {
                        IsStatic: false, GetMethod: { DeclaredAccessibility: Accessibility.Public }
                    } property &&
                    property.DeclaredAccessibility == Accessibility.Public)
                    return property;

        return null;
    }

    // Decides whether the audit decorators attach (ADR-0045). Attachment is a compile-time presence decision
    // like authorization: an explicit [Auditable] (unless Enabled = false), or [ElarionAuditDefaults] at
    // module/assembly scope — under which every ICommand handler is audited, and with Reads = true every other
    // handler a caller invokes too (ADR-0228: a query, and a request that is neither a command nor a query). An
    // event consumer stays explicit-only: it runs on a delivery scope with no caller, so default-driven attachment
    // would only produce actor-less noise. No IResultFailureFactory guard is needed: the decorators never
    // short-circuit, they only observe. Attachment is additionally soft at runtime (no IAuditTrail => no-op),
    // so no diagnostic fires for a missing sink.
    private static AuditInfo? ParseAudit(
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        Compilation compilation,
        IReadOnlyList<(string Namespace, bool Reads)> moduleAuditDefaults,
        bool? assemblyAuditDefault,
        bool isEventConsumer,
        string operationName,
        string? moduleName) {
        AttributeData? auditable = null;
        // [Auditable] declares Inherited = false, but mirror the other gates' base-chain walk deliberately: a
        // shared audited base handler is a reasonable shape, and the runtime HandlerMetadata read is inherit-aware.
        foreach (var attribute in EnumerateInheritedAttributes(classSymbol))
            if (attribute.AttributeClass?.ToDisplayString() == AuditableAttributeMetadataName) {
                auditable = attribute;
                break;
            }

        var requiresTrail = true;
        if (auditable is not null) {
            foreach (var named in auditable.NamedArguments) {
                if (named.Key == "Enabled" && named.Value.Value is false)
                    return null;
                // [Auditable(RequiresTrail = false)]: the decorators attach as always, but the capability use is optional,
                // so a host without a trail is not refused for it (a packaged module's operation).
                if (named.Key == "RequiresTrail" && named.Value.Value is false)
                    requiresTrail = false;
            }
        }
        else {
            if (isEventConsumer ||
                ResolveAuditDefault(classSymbol, moduleAuditDefaults, assemblyAuditDefault) is not { } reads)
                return null;

            if (!reads && !RequestImplementsMarker(requestType, compilation, CommandMarkerMetadataName))
                return null;
        }

        // The action is the operation's name, resolved exactly like the RPC map resolves a wire name, so audit records
        // and the exported schema agree; the record's default resource is its prefix (ADR-0141).
        return new AuditInfo(operationName, moduleName, requiresTrail);
    }

    // The audit default in scope of a handler: null when neither the assembly nor a module it belongs to declares
    // one, otherwise whether read access is covered too. Reads are covered where any declaration in scope says so,
    // so a module cannot quietly drop what its assembly audits; a handler opts out with [Auditable(Enabled = false)].
    private static bool? ResolveAuditDefault(
        INamedTypeSymbol classSymbol,
        IReadOnlyList<(string Namespace, bool Reads)> moduleAuditDefaults,
        bool? assemblyAuditDefault) {
        if (assemblyAuditDefault is true)
            return true;

        var resolved = assemblyAuditDefault;
        var handlerNamespace = classSymbol.ContainingNamespace?.ToDisplayString() ?? "";
        foreach (var (moduleNamespace, reads) in moduleAuditDefaults) {
            if (!IsNamespaceInScope(handlerNamespace, moduleNamespace))
                continue;

            if (reads)
                return true;

            resolved = false;
        }

        return resolved;
    }

    private static bool? ResolveAssemblyAuditDefault(Compilation compilation) {
        var defaultsAttr = compilation.GetTypeByMetadataName(AuditDefaultsAttributeMetadataName);
        if (defaultsAttr is null)
            return null;

        return ReadAuditDefault(compilation.Assembly.GetAttributes(), defaultsAttr);
    }

    internal static bool ResponseSupportsFailure(ITypeSymbol responseType, Compilation compilation) {
        var failureFactory = compilation.GetTypeByMetadataName(ResultFailureFactoryMetadataName);
        if (failureFactory is null)
            return false;

        // A result with declared errors is read here as Result<T>, the response the transports see (ADR-0210), which
        // can fail; callers that read the handler interface directly (the permission catalog, the manifest) see the union.
        responseType = ErrorUnionShape.TransportResponse(responseType, compilation);
        var constructed = failureFactory.Construct(responseType);
        return SatisfiesType(responseType, constructed);
    }

    // Decides whether the feature-gate decorator attaches to this handler. Like authorization, attachment is a
    // compile-time presence decision (any [FeatureGate] on the handler), and a closed gate returns
    // TResponse.Failure(AppError.NotFound(...)) — so the response must implement IResultFailureFactory<TResponse>
    // (ELFEAT001) or the gate would be silently skipped. A [FeatureGate] with no/blank feature name is reported
    // (ELFEAT002) but is otherwise inert.
    private static bool ParseFeatureGates(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol responseType,
        Compilation compilation,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        // [FeatureGate] declares Inherited = true, so gates on a base handler class apply too — walk the base
        // chain to match the runtime HandlerMetadata path (GetCustomAttributes(inherit: true)).
        var gateAttributes = EnumerateInheritedAttributes(classSymbol)
            .Where(candidate => candidate.AttributeClass?.ToDisplayString() == FeatureGateAttributeMetadataName)
            .ToList();
        if (gateAttributes.Count == 0)
            return false;

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;

        if (!ResponseSupportsFailure(responseType, compilation)) {
            diagnostics.Add(DiagnosticInfo.Create(
                FeatureGateResponseNotFailureCapable,
                classDecl.Identifier.GetLocation(),
                classSymbol.ToDisplayString(fmt),
                responseType.ToDisplayString(fmt)));
            return false;
        }

        foreach (var attribute in gateAttributes)
            if (HasBlankFeatureName(attribute))
                diagnostics.Add(DiagnosticInfo.Create(
                    EmptyFeatureGateDescriptor,
                    classDecl.Identifier.GetLocation(),
                    classSymbol.ToDisplayString(fmt)));

        return gateAttributes.Any(HasEffectiveFeatureName);
    }

    // The feature names are the trailing `params string[]` constructor argument, which Roslyn surfaces as a single
    // array-kind TypedConstant regardless of which [FeatureGate] constructor was used.
    //
    // A gate whose argument did not bind names a constant another generator emits into this compilation (the
    // ElarionFeatureFlags.Names accessors): no generator sees it, but the compiled attribute holds the names, and the
    // decorator reads them from it at run time. Such a gate is effective, never blank — dropping it would fail open.
    internal static bool HasBlankFeatureName(AttributeData attribute) {
        if (AttributeBinding.HasUnboundArgument(attribute))
            return false;

        if (attribute.ConstructorArguments.Length == 0)
            return true;

        var featuresArg = attribute.ConstructorArguments[attribute.ConstructorArguments.Length - 1];
        if (featuresArg.Kind != TypedConstantKind.Array || featuresArg.Values.Length == 0)
            return true;

        foreach (var value in featuresArg.Values)
            if (value.Value is not string feature || string.IsNullOrWhiteSpace(feature))
                return true;

        return false;
    }

    internal static bool HasEffectiveFeatureName(AttributeData attribute) {
        if (AttributeBinding.HasUnboundArgument(attribute))
            return true;

        if (attribute.ConstructorArguments.Length == 0)
            return false;

        var featuresArg = attribute.ConstructorArguments[attribute.ConstructorArguments.Length - 1];
        return featuresArg.Kind == TypedConstantKind.Array &&
               featuresArg.Values.Any(static value =>
                   value.Value is string feature && !string.IsNullOrWhiteSpace(feature));
    }
}
