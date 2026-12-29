using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Generates per-handler <c>AddHandler</c> extension methods that register handlers
/// in DI wrapped in their configured decorator and cache pipeline.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed partial class HandlerRegistrationGenerator : IIncrementalGenerator {
    private static void ReportDecoratorDiagnostics(
        SourceProductionContext spc,
        EquatableArray<HandlerDecoratorDiscovery.Declaration> decorators,
        bool isHost) {
        foreach (var decorator in decorators) {
            foreach (var diagnostic in decorator.Diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            if (decorator.HostWide && !isHost && decorator.Kind != HandlerDecoratorDiscovery.DecoratorKind.Invalid)
                spc.ReportDiagnostic(DiagnosticInfo
                    .Create(HandlerDecoratorDiscovery.HostWideOutsideHost, decorator.Location, decorator.FullName)
                    .ToDiagnostic());
        }
    }

    private static void ReportJobSites(
        IncrementalGeneratorInitializationContext context, IncrementalValuesProvider<EquatableArray<DiagnosticInfo>> sites) {
        context.RegisterSourceOutput(sites, static (spc, diagnostics) => {
            foreach (var diagnostic in diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
        });
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        // Discovery is split into two stages (ADR-0006). Stage one identifies handler CANDIDATES per node —
        // concrete IHandler<,> implementations — and carries only their metadata names, so it is cached per
        // syntax tree and an edit re-binds only the edited file (never the whole compilation, the old
        // O(all-classes) per-keystroke cost). Stage two re-resolves each candidate from the CURRENT compilation
        // via IAssemblySymbol.GetTypeByMetadataName (symbol-table lookups, no tree binding) and parses the full
        // pipeline there. Stage two deliberately combines the compilation: a handler's effective pipeline
        // depends on cross-file state — the [HandlerDecorator] classes in scope and [Require*]/[FeatureGate] on base
        // classes — which must stay fresh rather than cached against a stale tree. Its cost is bounded by the number of actual handlers, and its value-equatable output keeps
        // emission cached when no handler model changed.
        // The set of feature-variant contracts ([FeatureVariant] targets) in the compilation. A handler whose
        // constructor depends on one is registered behind the async-resolving proxy, so the contract's variant can
        // be awaited per user. Deliberately excludes [ConfigurationVariant] contracts: their selection is a
        // synchronous configuration read, so their transparent registration resolves in ordinary construction and
        // the handler keeps the plain synchronous registration. Collected via the attribute syntax provider so it
        // stays incremental.
        var variantContracts = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                FeatureVariantAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => GetVariantContractFqns(ctx))
            .Collect()
            .Select(static (groups, _) => FlattenSortedDistinct(groups))
            .WithTrackingName("VariantContracts");

        // The policy names provably declared WITHOUT retry in this compilation (timeout-only, or an explicit
        // MaxRetryAttempts = 0). ELPIPE004 skips a [Resilient] command whose policy is in this set — it can
        // never re-run the handler. A name not in the set (retrying, declared in a referenced assembly, or
        // registered imperatively at runtime) is conservatively treated as retrying. Collected via the
        // attribute syntax provider so it stays incremental.
        var noRetryPolicies = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ResiliencePolicyAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => GetPolicyRetryCandidate(ctx))
            .Where(static candidate => candidate is not null)
            .Collect()
            .Select(static (candidates, _) => FlattenNoRetryPolicyNames(candidates))
            .WithTrackingName("NoRetryPolicies");

        // In-compilation [Service(Scope = …)] lifetime facts, consumed by the singleton-handler dependency
        // verification (ELSG011/ELSG012): each [Service] class contributes its contract FQNs and its own FQN
        // with the declared scope. Collected via the attribute syntax provider so it stays incremental.
        var serviceScopeFacts = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ServiceContractResolver.ServiceAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => GetServiceScopeFacts(ctx))
            .Collect()
            .Select(static (groups, _) => FlattenServiceScopeFacts(groups))
            .WithTrackingName("ServiceScopeFacts");

        var handlerCandidates = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, ct) => HandlerCandidates.Identify(ctx, ct))
            .Where(static candidate => candidate is not null)
            .WithTrackingName("HandlerCandidateNodes")
            .Collect()
            .Select(static (candidates, _) => HandlerCandidates.FlattenSortedDistinct(candidates))
            .WithTrackingName("HandlerCandidates");

        var modules = ModuleProviders.CollectModules(context);

        // The application decorators (ADR-0146) and whether this assembly is the host: in the host a host-wide
        // decorator attaches directly, elsewhere the pipeline asks the host's contributor for it.
        var decorators = HandlerDecoratorDiscovery.Collect(context);
        var isHost = ModuleProviders.IsHost(context);

        var handlerProvider = handlerCandidates
            .Combine(modules)
            .Combine(variantContracts)
            .Combine(noRetryPolicies)
            .Combine(serviceScopeFacts)
            .Combine(decorators.Combine(isHost))
            .Combine(ModuleProviders.RootNamespace(context))
            .Combine(context.CompilationProvider)
            .Select(static (source, ct) =>
                ResolveHandlers(
                    source.Left.Left.Left.Left.Left.Left.Left, source.Left.Left.Left.Left.Left.Left.Right,
                    source.Left.Left.Left.Left.Left.Right, source.Left.Left.Left.Left.Right, source.Left.Left.Left.Right,
                    source.Left.Left.Right.Left, source.Left.Left.Right.Right,
                    source.Left.Right, source.Right, ct))
            .WithTrackingName("Handlers");

        // The decorators' own diagnostics, once per decorator: their shape, their AppliesTo, and a host-wide decorator
        // outside the host (ELPIPE001/002/005/006/007).
        context.RegisterSourceOutput(
            decorators.Combine(isHost).WithTrackingName("HandlerDecoratorCheck"),
            static (spc, source) => ReportDecoratorDiagnostics(spc, source.Left, source.Right));

        context.RegisterSourceOutput(handlerProvider, static (spc, handlers) => {
            foreach (var handler in handlers)
                EmitHandlerRegistration(spc, handler);
        });

        context.RegisterSourceOutput(
            handlerProvider
                .Select(static (handlers, _) => CacheTagsOf(handlers))
                .Combine(ModuleProviders.GenerationEnabled(context))
                .Combine(ModuleProviders.RootNamespace(context))
                .WithTrackingName("CacheTags"),
            static (spc, source) => {
                if (source.Left is { Left: { Length: > 0 } tags, Right: true }) EmitCacheTags(spc, source.Right, tags);
            });

        context.RegisterSourceOutput(
            handlerProvider.WithTrackingName("JobNameCheck"),
            static (spc, handlers) => ReportDuplicateJobNames(spc, handlers));
        context.RegisterSourceOutput(
            handlerProvider.WithTrackingName("QueueNameCheck"),
            static (spc, handlers) => ReportDuplicateQueues(spc, handlers));
        context.RegisterSourceOutput(
            handlerProvider.WithTrackingName("JournalConsumerCheck"),
            static (spc, handlers) => ReportDuplicateConsumers(spc, handlers));

        // [Job] and [JobKey] on a class that is no handler (ELJOB003, ELJOB006); on a handler the discovery reads them.
        ReportJobSites(context, context.SyntaxProvider
            .ForAttributeWithMetadataName(
                JobAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CheckJobSite(ctx, false))
            .WithTrackingName("JobSites"));
        ReportJobSites(context, context.SyntaxProvider
            .ForAttributeWithMetadataName(
                JobKeyAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CheckJobSite(ctx, true))
            .WithTrackingName("JobKeySites"));
        // [Schedule] on a class that is no handler (ELJOB008); on a handler the discovery reads it.
        ReportJobSites(context, context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ScheduleAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CheckScheduleSite(ctx))
            .WithTrackingName("ScheduleSites"));
        // [AcrossTenants] on a class that is no handler (ELTEN002); on a handler the discovery reads it.
        ReportJobSites(context, context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AcrossTenantsAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CheckAcrossTenantsSite(ctx))
            .WithTrackingName("AcrossTenantsSites"));

        context.RegisterSourceOutput(
            handlerProvider.WithTrackingName("IdempotentOperationCheck"),
            static (spc, handlers) => ReportInconsistentIdempotentOperations(spc, handlers));

        // Every [UploadLimits] written in this compilation, checked against the request members the handlers enforce
        // (ELUPL002): a declaration no pipeline applies is an error, never a silently unchecked file.
        var uploadLimitsSites = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                UploadLimitsAttributeMetadataName,
                static (node, _) => node is PropertyDeclarationSyntax or ParameterSyntax,
                static (ctx, _) => CreateUploadLimitsSite(ctx))
            .Where(static site => site is not null)
            .Select(static (site, _) => site!)
            .Collect()
            .Select(static (sites, _) => sites
                .OrderBy(static s => s.Display, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("UploadLimitsSites");

        context.RegisterSourceOutput(
            handlerProvider.Combine(uploadLimitsSites).WithTrackingName("UploadLimitsCheck"),
            static (spc, source) => ReportMisplacedUploadLimits(spc, source.Left, source.Right));

        var moduleAggregationProvider = handlerProvider
            .Combine(modules)
            .Combine(ModuleProviders.GenerationEnabled(context))
            .WithTrackingName("HandlerModuleAggregation");

        context.RegisterSourceOutput(
            moduleAggregationProvider,
            static (spc, source) => {
                var ((handlers, modules), hasTrigger) = source;
                if (!hasTrigger)
                    return;

                EmitModuleAggregations(spc, handlers, modules);
            });
    }
}
