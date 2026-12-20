using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Emits compact assembly-level manifests for modules and transport handlers in the current compilation. Host-side
/// generators consume these manifests from references instead of recursively scanning referenced symbols.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ElarionManifestGenerator : IIncrementalGenerator {
    private const string AppModuleAttributeMetadataName = ElarionGeneratorConventions.AppModuleAttribute;
    private const string ModuleEndpointsAttributeMetadataName = ElarionGeneratorConventions.ModuleEndpointsAttribute;
    private const string ResourceFilterAttributeMetadataName = ElarionGeneratorConventions.ResourceFilterAttribute;

    /// <summary>
    /// A <c>[ModuleEndpoints]</c> class with no recognized hook contributes nothing — the attribute is dead
    /// weight, most likely a signature mistake (the hooks must be <c>static</c> with exactly one parameter).
    /// </summary>
    public static readonly DiagnosticDescriptor ModuleEndpointsWithoutHooks = new(
        "ELMOD005",
        "[ModuleEndpoints] class declares no endpoint hook",
        "Class '{0}' is annotated with [ModuleEndpoints(\"{1}\")] but declares neither a static "
        + "MapEndpoints(IEndpointRouteBuilder) nor a static ConfigureEndpointGroup(IEndpointRouteBuilder) hook; "
        + "it contributes nothing to the module",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true);

    /// <summary>
    /// An assembly names a module with <c>[assembly: ModulePart]</c> or <c>[assembly: ModuleContracts]</c> and declares
    /// an <c>[AppModule]</c> too, or names a module in both roles. An assembly belongs to one module in one role
    /// (ADR-0140): the module's own assembly declares the module, a part extends it, a contract assembly exports it.
    /// </summary>
    public static readonly DiagnosticDescriptor ConflictingModuleRole = new(
        "ELMOD015",
        "An assembly belongs to a module in more than one role",
        "Assembly '{0}' {1}; an assembly declares a module, is a part of one, or is the contract of one, and only one "
        + "of these",
        "Elarion.Modules",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// A module's <c>[ModuleDatabasePart]</c> declarations do not say one part per SQL database (ADR-0209): the module
    /// names a database itself as well, declares two parts for one database, a part for a database that runs no
    /// migrations, or a part with no assembly name. The start check matches a composed part to the module's declarations
    /// by assembly name, so each must be unambiguous.
    /// </summary>
    public static readonly DiagnosticDescriptor InvalidDatabaseParts = new(
        "ELMOD031",
        "A module's database parts are invalid",
        "Module '{0}' {1}; a module declares at most one part per SQL database, by its assembly name, and then names no "
        + "database itself",
        "Elarion.Modules",
        DiagnosticSeverity.Error,
        true);

    /// <summary>A discovered item plus the (value-equatable) diagnostics its transform produced — diagnostics
    /// are data (ADR-0006): raw <see cref="Diagnostic"/>s pin syntax trees and defeat caching.</summary>
    private sealed record ManifestItem<T>(T? Model, EquatableArray<DiagnosticInfo> Diagnostics);

    /// <summary>The fully-built manifest output: the final source text plus its diagnostics, both value-equatable,
    /// so the source-output stage is skipped whenever no discovered input actually changed.</summary>
    private sealed record ManifestOutput(string? Source, EquatableArray<DiagnosticInfo> Diagnostics);

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var modules = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AppModuleAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => AppModuleDiscovery.CreateModule(ctx))
            .Where(static module => module is not null)
            .Select(static (module, _) => module!)
            .Collect()
            .Select(static (entries, _) => entries
                .OrderBy(static m => m.ModuleName, StringComparer.Ordinal)
                .ThenBy(static m => m.TypeFqn, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("ManifestModules");

        var moduleEndpointHooks = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ModuleEndpointsAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => CreateModuleEndpoints(ctx))
            .Where(static item => item.Model is not null || !item.Diagnostics.IsEmpty)
            .Collect()
            .Select(static (items, _) => items.ToEquatableArray())
            .WithTrackingName("ManifestModuleEndpoints");

        var httpEndpoints = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                HttpEndpointEmission.HttpEndpointAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, ct) => CreateHttpEndpoint(ctx, ct))
            .Where(static item => item.Model is not null || !item.Diagnostics.IsEmpty)
            .Collect()
            .Select(static (items, _) => items.ToEquatableArray())
            .WithTrackingName("ManifestHttpEndpoints");

        var rpcMethods = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                RpcMethodEmission.OperationAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, ct) => CreateRpcMethod(ctx, ct))
            .Where(static item => item.Model is not null || !item.Diagnostics.IsEmpty)
            .Collect()
            .Select(static (items, _) => items.ToEquatableArray())
            .WithTrackingName("ManifestRpcMethods");

        // [ProducesError] declarations a handler inherits from its pipeline decorators, its module and its assembly
        // live in other files, so they are merged in a second stage against the current compilation (ADR-0080).
        // This generator owns the diagnostics for those declarations.
        var scopedRpcMethods = rpcMethods
            .Combine(ModuleProviders.CollectModules(context))
            .Combine(HandlerDecoratorDiscovery.Collect(context)
                .Combine(ModuleProviders.IsHost(context)))
            .Combine(context.CompilationProvider)
            .Combine(ModuleProviders.RootNamespace(context))
            .Select(static (source, ct) =>
                ApplyErrorScopes(source.Left.Left.Left.Left, source.Left.Left.Left.Right, source.Left.Left.Right.Left,
                    source.Left.Left.Right.Right, source.Left.Right, source.Right, ct))
            .WithTrackingName("ManifestRpcErrorScopes");

        // The client contracts of the endpoints off the operation wire (ADR-0219) are completed by the same stages.
        var scopedHttpEndpoints = httpEndpoints
            .Combine(ModuleProviders.CollectModules(context))
            .Combine(HandlerDecoratorDiscovery.Collect(context)
                .Combine(ModuleProviders.IsHost(context)))
            .Combine(context.CompilationProvider)
            .Combine(ModuleProviders.RootNamespace(context))
            .Select(static (source, ct) => {
                var ((((items, modules), (decorators, isHost)), compilation), rootNamespace) = source;
                var scoped = HttpEndpointEmission.ApplyContractScopes(
                    items.Where(static item => item.Model is not null).Select(static item => item.Model!).ToEquatableArray(),
                    modules, decorators, isHost, compilation, rootNamespace, ct);
                var index = 0;
                var result = new List<ManifestItem<HttpEndpointEmission.Model>>(items.Length);
                foreach (var item in items)
                    result.Add(item.Model is null ? item : item with { Model = scoped[index++] });
                return result.ToEquatableArray();
            })
            .WithTrackingName("ManifestHttpContractScopes");

        var resourceFilters = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ResourceFilterAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => ResourceFilterDiscovery.CreateResourceFilter(ctx))
            .Where(static filter => filter is not null)
            .Select(static (filter, _) => filter!)
            .Collect()
            .Select(static (filters, _) => filters.ToEquatableArray())
            .WithTrackingName("ManifestResourceFilters");

        var requiredPermissions = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                PermissionDiscovery.RequirePermissionAttributeMetadataName,
                static (node, _) => PermissionDiscovery.IsTypeCarrier(node),
                static (ctx, _) => PermissionDiscovery.ReadPermissions(ctx))
            .Where(static guard => guard is not null)
            .Select(static (guard, _) => guard!)
            .Collect();

        var declaredPermissions = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                PermissionDiscovery.DeclarePermissionAttributeMetadataName,
                static (node, _) => PermissionDiscovery.IsTypeCarrier(node),
                static (ctx, _) => PermissionDiscovery.ReadPermissions(ctx))
            .Where(static guard => guard is not null)
            .Select(static (guard, _) => guard!)
            .Collect();

        // The permission each operation requires by default (ADR-0141), resolved against the current compilation like
        // the handler registration generator resolves the one it enforces.
        var operationPermissions = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, ct) => HandlerCandidates.Identify(ctx, ct))
            .Where(static candidate => candidate is not null)
            .Collect()
            .Select(static (candidates, _) => HandlerCandidates.FlattenSortedDistinct(candidates))
            .Combine(ModuleProviders.CollectModules(context))
            .Combine(context.CompilationProvider)
            .Select(static (source, ct) => PermissionDiscovery.ResolveOperationPermissions(
                source.Left.Left, source.Left.Right, source.Right, ct))
            .WithTrackingName("ManifestOperationPermissions");

        var permissions = requiredPermissions.Combine(declaredPermissions).Combine(operationPermissions)
            .Select(static (pair, _) =>
                pair.Left.Left.AddRange(pair.Left.Right).AddRange(pair.Right.AsImmutableArray).ToEquatableArray())
            .WithTrackingName("ManifestPermissions");

        var roles = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                PermissionDiscovery.RequireRoleAttributeMetadataName,
                static (node, _) => PermissionDiscovery.IsTypeCarrier(node),
                static (ctx, _) => PermissionDiscovery.ReadRoles(ctx))
            .Where(static guard => guard is not null)
            .Select(static (guard, _) => guard!)
            .Collect()
            .Select(static (guards, _) => guards.ToEquatableArray())
            .WithTrackingName("ManifestRoles");

        var permissionSets = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                PermissionDiscovery.PermissionSetAttributeMetadataName,
                static (node, _) => PermissionDiscovery.IsTypeCarrier(node),
                static (ctx, _) => PermissionDiscovery.ReadPermissionSets(ctx))
            .Where(static carrier => carrier is not null)
            .Select(static (carrier, _) => carrier!)
            .Collect()
            .Select(static (carriers, _) => carriers.ToEquatableArray())
            .WithTrackingName("ManifestPermissionSets");

        var featureVariants = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                VariantDiscovery.FeatureVariantAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => VariantDiscovery.CreateVariants(ctx, false))
            .Collect()
            .Select(static (groups, _) => groups.ToEquatableArray())
            .WithTrackingName("ManifestFeatureVariants");

        var configurationVariants = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                VariantDiscovery.ConfigurationVariantAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => VariantDiscovery.CreateVariants(ctx, true))
            .Collect()
            .Select(static (groups, _) => groups.ToEquatableArray())
            .WithTrackingName("ManifestConfigurationVariants");

        var settingContainers = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                SettingDefinitionDiscovery.DefinitionsAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => SettingDefinitionDiscovery.CreateContainer(ctx))
            .Where(static container => container is { Settings.IsEmpty: false })
            .Select(static (container, _) => new ElarionManifest.SettingContainer(container!.Fqn, container.IsPublic))
            .Collect()
            .Select(static (items, _) => items.ToEquatableArray())
            .WithTrackingName("ManifestSettingContainers");

        var codeFlags = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                FeatureFlagDiscovery.FeatureFlagAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => FeatureFlagDiscovery.CreateDeclarations(ctx, true))
            .Collect()
            .Select(static (groups, _) => groups.ToEquatableArray())
            .WithTrackingName("ManifestCodeFeatureFlags");

        var backendFlags = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                FeatureFlagDiscovery.BackendFeatureFlagAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => FeatureFlagDiscovery.CreateDeclarations(ctx, false))
            .Collect()
            .Select(static (groups, _) => groups.ToEquatableArray())
            .WithTrackingName("ManifestBackendFeatureFlags");

        // The module model (ADR-0140): the part this assembly is, the dependencies its modules' types inject, and the
        // roles the assembly attributes claim.
        var scanned = ModuleProviders.CollectModules(context);
        var dependencies = ModuleDependencyDiscovery.Collect(context, scanned);
        var part = ModuleProviders.ModulePart(context);
        var assemblyRoles = context.CompilationProvider
            .Select(static (compilation, _) => ReadRoles(compilation))
            .WithTrackingName("ManifestModuleRoles");
        var moduleModel = dependencies.Combine(part).Combine(assemblyRoles)
            .Select(static (source, _) => new ModuleModel(source.Left.Left, source.Left.Right, source.Right))
            .WithTrackingName("ManifestModuleModel");

        var output = modules.Combine(moduleEndpointHooks).Combine(scopedHttpEndpoints).Combine(scopedRpcMethods)
            .Combine(resourceFilters).Combine(permissions).Combine(roles).Combine(featureVariants)
            .Combine(configurationVariants).Combine(settingContainers).Combine(codeFlags).Combine(backendFlags)
            .Combine(moduleModel).Combine(permissionSets)
            .Select(static (source, ct) => {
                var (((((((((((((moduleEntries, moduleEndpointsItems), httpEndpointEntries), rpcMethodEntries),
                    resourceFilterEntries), permissionGuards), roleGuards), featureVariantGroups),
                    configurationVariantGroups), settingContainerEntries), codeFlagGroups), backendFlagGroups),
                    model), permissionSetCarriers) = source;
                ct.ThrowIfCancellationRequested();
                return BuildManifestOutput(
                    moduleEntries, moduleEndpointsItems, httpEndpointEntries, rpcMethodEntries,
                    resourceFilterEntries, permissionGuards, roleGuards,
                    featureVariantGroups, configurationVariantGroups, settingContainerEntries, codeFlagGroups,
                    backendFlagGroups, model, permissionSetCarriers);
            })
            .WithTrackingName("Manifest");

        context.RegisterSourceOutput(output, static (spc, result) => {
            foreach (var diagnostic in result.Diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            if (result.Source is not null)
                spc.AddSource("ElarionManifest.g.cs", SourceText.From(result.Source, Encoding.UTF8));
        });
    }

    // Variant discovery (one manifest entry per service contract) is shared with the variant-catalog
    // generator via VariantDiscovery, so the manifest and the registry cannot drift. Resource-filter
    // discovery is shared with the bootstrapper via ResourceFilterDiscovery for the same reason.

    // A [ModuleEndpoints] contributor: the named module plus which convention hooks the class declares. A class
    // with no usable hook is reported (ELMOD005) and not published — an empty entry could never map anything.
    private static ManifestItem<ElarionManifest.ModuleEndpoints> CreateModuleEndpoints(
        GeneratorAttributeSyntaxContext ctx) {
        var hooks = AppModuleDiscovery.CreateModuleEndpoints(ctx);
        if (hooks is null)
            return new ManifestItem<ElarionManifest.ModuleEndpoints>(null, EquatableArray<DiagnosticInfo>.Empty);

        if (!hooks.HasMapEndpoints && !hooks.HasConfigureEndpointGroup)
            return new ManifestItem<ElarionManifest.ModuleEndpoints>(
                null,
                new[] {
                    DiagnosticInfo.Create(
                        ModuleEndpointsWithoutHooks,
                        ctx.TargetSymbol.Locations.FirstOrDefault(),
                        ctx.TargetSymbol.ToDisplayString(),
                        hooks.ModuleName)
                }.ToEquatableArray());

        return new ManifestItem<ElarionManifest.ModuleEndpoints>(hooks, EquatableArray<DiagnosticInfo>.Empty);
    }

    private static ManifestItem<HttpEndpointEmission.Model> CreateHttpEndpoint(
        GeneratorAttributeSyntaxContext ctx,
        CancellationToken ct) {
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var model = HttpEndpointEmission.CreateModel(ctx, diagnostics.Add, ct);
        return new ManifestItem<HttpEndpointEmission.Model>(model, diagnostics.ToImmutable().ToEquatableArray());
    }

    private static ManifestItem<RpcMethodEmission.Model> CreateRpcMethod(
        GeneratorAttributeSyntaxContext ctx,
        CancellationToken ct) {
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var model = RpcMethodEmission.CreateModel(ctx, diagnostics.Add, ct);
        return new ManifestItem<RpcMethodEmission.Model>(model, diagnostics.ToImmutable().ToEquatableArray());
    }

    // Merges the inherited error declarations into each discovered operation; scope diagnostics (an invalid or
    // conflicting declaration on a decorator, module or assembly) travel as one extra model-less item.
    private static EquatableArray<ManifestItem<RpcMethodEmission.Model>> ApplyErrorScopes(
        EquatableArray<ManifestItem<RpcMethodEmission.Model>> items,
        EquatableArray<ModuleScanner.Module> modules,
        EquatableArray<HandlerDecoratorDiscovery.Declaration> decorators,
        bool isHost,
        Compilation compilation,
        string rootNamespace,
        CancellationToken ct) {
        var models = items
            .Where(static item => item.Model is not null)
            .Select(static item => item.Model!)
            .ToEquatableArray();
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var scoped = ClientRequirementScopes.Apply(
            ErrorContractScopes.Apply(models, modules, decorators, isHost, compilation, diagnostics.Add, ct), modules,
            compilation,
            rootNamespace, ct);

        var result = new List<ManifestItem<RpcMethodEmission.Model>>(items.Length + 1);
        var index = 0;
        foreach (var item in items)
            result.Add(item.Model is null ? item : item with { Model = scoped[index++] });

        if (diagnostics.Count > 0)
            result.Add(new ManifestItem<RpcMethodEmission.Model>(null, diagnostics.ToImmutable().ToEquatableArray()));

        return result.ToEquatableArray();
    }

    private static ManifestOutput BuildManifestOutput(
        EquatableArray<ElarionManifest.Module> moduleEntries,
        EquatableArray<ManifestItem<ElarionManifest.ModuleEndpoints>> moduleEndpointsItems,
        EquatableArray<ManifestItem<HttpEndpointEmission.Model>> httpEndpointItems,
        EquatableArray<ManifestItem<RpcMethodEmission.Model>> rpcMethodItems,
        EquatableArray<ElarionManifest.ResourceFilter> resourceFilters,
        EquatableArray<PermissionDiscovery.PermissionGuard> permissionGuards,
        EquatableArray<PermissionDiscovery.RoleGuard> roleGuards,
        EquatableArray<EquatableArray<ElarionManifest.Variant>> featureVariantGroups,
        EquatableArray<EquatableArray<ElarionManifest.Variant>> configurationVariantGroups,
        EquatableArray<ElarionManifest.SettingContainer> settingContainerEntries,
        EquatableArray<EquatableArray<FeatureFlagDiscovery.Declaration>> codeFlagGroups,
        EquatableArray<EquatableArray<FeatureFlagDiscovery.Declaration>> backendFlagGroups,
        ModuleModel model,
        EquatableArray<PermissionDiscovery.PermissionSetCarrier> permissionSetCarriers) {
        var diagnostics = new List<DiagnosticInfo>();
        ReportConflictingRoles(model.Roles, moduleEntries, diagnostics);
        foreach (var item in moduleEndpointsItems)
        foreach (var diagnostic in item.Diagnostics)
            diagnostics.Add(diagnostic);

        foreach (var item in httpEndpointItems)
        foreach (var diagnostic in item.Diagnostics)
            diagnostics.Add(diagnostic);

        foreach (var item in rpcMethodItems)
        foreach (var diagnostic in item.Diagnostics)
            diagnostics.Add(diagnostic);

        // Same-compilation duplicate module names are reported here — this generator always runs — and only
        // the deterministic winner is published, so downstream manifest consumers never see the duplicate.
        var modules = ModuleScanner.DeduplicateByName(
                moduleEntries, static m => m.ModuleName, static m => m.TypeFqn, diagnostics)
            .Select(module => module with {
                DependsOn = ModuleDependencyDiscovery.Of(model.Dependencies, module.ModuleName)
            })
            .ToList();
        foreach (var module in modules)
            ReportInvalidDatabaseParts(module, diagnostics);

        var modulePart = model.Part is { } part
            ? new ElarionManifest.ModulePart(
                part.Name,
                "global::" + (part.Namespace.Length > 0 ? part.Namespace + "." : string.Empty)
                           + ModuleDefaultsEmitter.SiblingClassName(part.TypeName),
                ModuleDependencyDiscovery.Of(model.Dependencies, part.Name))
            : null;

        var moduleEndpointHooks = moduleEndpointsItems
            .Where(static item => item.Model is not null)
            .Select(static item => item.Model!)
            .ToArray();
        var httpEndpoints = httpEndpointItems
            .Where(static item => item.Model is not null)
            .Select(static item => item.Model!)
            .ToArray();
        var rpcMethods = rpcMethodItems
            .Where(static item => item.Model is not null)
            .Select(static item => item.Model!)
            .ToArray();

        var permissionSet = new HashSet<ElarionManifest.Permission>();
        foreach (var guard in permissionGuards)
        foreach (var value in guard.Values)
            permissionSet.Add(new ElarionManifest.Permission(guard.Namespace, value.Resource, value.Verb, guard.Kind));
        var permissions = permissionSet
            .OrderBy(static p => p.Resource, StringComparer.Ordinal)
            .ThenBy(static p => p.Verb, StringComparer.Ordinal)
            .ThenBy(static p => p.Namespace, StringComparer.Ordinal)
            .ThenBy(static p => p.Kind)
            .ToArray();

        var roleSet = new HashSet<ElarionManifest.Role>();
        foreach (var guard in roleGuards)
        foreach (var value in guard.Values)
            roleSet.Add(new ElarionManifest.Role(guard.Namespace, value));
        var roles = roleSet
            .OrderBy(static r => r.Value, StringComparer.Ordinal)
            .ThenBy(static r => r.Namespace, StringComparer.Ordinal)
            .ToArray();

        var variantSet = new HashSet<ElarionManifest.Variant>();
        foreach (var group in featureVariantGroups)
        foreach (var variant in group)
            variantSet.Add(variant);
        foreach (var group in configurationVariantGroups)
        foreach (var variant in group)
            variantSet.Add(variant);
        var variants = variantSet
            .OrderBy(static v => v.SelectorKey, StringComparer.Ordinal)
            .ThenBy(static v => v.ContractFqn, StringComparer.Ordinal)
            .ThenBy(static v => v.Value, StringComparer.Ordinal)
            .ThenBy(static v => v.Namespace, StringComparer.Ordinal)
            .ToArray();

        // Every named declaration is published — including one the flag generator rejects locally — so a
        // duplicate across assemblies is visible to the consumer that references both.
        var featureFlags = codeFlagGroups.Concat(backendFlagGroups)
            .SelectMany(static group => group)
            .Where(static declaration => declaration.HasValidName)
            .Select(static declaration => declaration.ToManifest())
            .Distinct()
            .OrderBy(static f => f.Name, StringComparer.Ordinal)
            .ThenBy(static f => f.Namespace, StringComparer.Ordinal)
            .ThenBy(static f => f.IsCode)
            .ToArray();

        // A set of a module declaration, each module and name once; the catalog generator reports the invalid ones, and
        // a set of a type that declares no module is not published.
        var permissionSetEntries = permissionSetCarriers
            .Where(static carrier => carrier.ModuleName is not null)
            .SelectMany(static carrier => carrier.Sets.Select(set => new ElarionManifest.PermissionSet(
                carrier.ModuleName!, set.Name, set.Label, set.Description,
                set.Permissions.Distinct().OrderBy(static p => p, StringComparer.Ordinal).ToEquatableArray())))
            .GroupBy(static set => (set.ModuleName, set.Name))
            .Select(static group => group.First())
            .OrderBy(static set => set.ModuleName, StringComparer.Ordinal)
            .ThenBy(static set => set.Name, StringComparer.Ordinal)
            .ToArray();

        if (modulePart is null && modules.Count == 0 && moduleEndpointHooks.Length == 0 && httpEndpoints.Length == 0
            && rpcMethods.Length == 0 && resourceFilters.IsEmpty && permissions.Length == 0 && roles.Length == 0
            && variants.Length == 0 && settingContainerEntries.IsEmpty && featureFlags.Length == 0
            && permissionSetEntries.Length == 0)
            return new ManifestOutput(null, diagnostics.ToEquatableArray());

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ElarionManifestGenerator");
        sb.AppendLine("// Do not edit this file manually.");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        AppendAssemblyMetadata(sb, ElarionManifest.SchemaKey, ElarionManifest.SchemaVersion);
        var registrars = new List<ElarionManifest.ResourceFilter>();

        if (modulePart is not null)
            AppendAssemblyMetadata(sb, ElarionManifest.ModulePartKey, ElarionManifest.EncodeModulePart(modulePart));

        foreach (var module in modules.OrderBy(static m => m.ModuleName, StringComparer.Ordinal)
                     .ThenBy(static m => m.TypeFqn, StringComparer.Ordinal))
            AppendAssemblyMetadata(sb, ElarionManifest.ModuleKey, ElarionManifest.EncodeModule(module));

        // A module's parts for its databases implement its internal store (ADR-0209): the module's assembly grants each
        // its internals, so the project lists no InternalsVisibleTo of its own.
        foreach (var friend in modules.SelectMany(static m => m.DatabaseParts)
                     .Where(static p => p.Assembly.Length > 0)
                     .Select(static p => p.PublicKey is { Length: > 0 } key ? p.Assembly + ", PublicKey=" + key : p.Assembly)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(static f => f, StringComparer.Ordinal))
            sb.AppendLine(
                $"[assembly: global::System.Runtime.CompilerServices.InternalsVisibleToAttribute({SymbolDisplay.FormatLiteral(friend, true)})]");

        foreach (var hooks in moduleEndpointHooks.OrderBy(static h => h.ModuleName, StringComparer.Ordinal)
                     .ThenBy(static h => h.TypeFqn, StringComparer.Ordinal))
            AppendAssemblyMetadata(sb, ElarionManifest.ModuleEndpointsKey,
                ElarionManifest.EncodeModuleEndpoints(hooks));

        foreach (var endpoint in httpEndpoints.OrderBy(static e => e.Verb, StringComparer.Ordinal)
                     .ThenBy(static e => e.Route, StringComparer.Ordinal)
                     .ThenBy(static e => e.EndpointName, StringComparer.Ordinal))
            AppendAssemblyMetadata(sb, ElarionManifest.HttpEndpointKey, ElarionManifest.EncodeHttpEndpoint(endpoint));

        foreach (var method in rpcMethods.OrderBy(static m => m.MethodName, StringComparer.Ordinal)
                     .ThenBy(static m => m.RequestTypeFqn, StringComparer.Ordinal))
            AppendAssemblyMetadata(sb, ElarionManifest.RpcMethodKey, ElarionManifest.EncodeRpcMethod(method));

        foreach (var filter in resourceFilters.OrderBy(static f => f.SpecFqn, StringComparer.Ordinal)) {
            AppendAssemblyMetadata(sb, ElarionManifest.ResourceFilterKey, ElarionManifest.EncodeResourceFilter(filter));
            if (filter.RegistrarFqn is not null) registrars.Add(filter);
        }

        foreach (var permission in permissions)
            AppendAssemblyMetadata(sb, ElarionManifest.PermissionKey, ElarionManifest.EncodePermission(permission));

        foreach (var role in roles)
            AppendAssemblyMetadata(sb, ElarionManifest.RoleKey, ElarionManifest.EncodeRole(role));

        foreach (var set in permissionSetEntries)
            AppendAssemblyMetadata(sb, ElarionManifest.PermissionSetKey, ElarionManifest.EncodePermissionSet(set));

        foreach (var variant in variants)
            AppendAssemblyMetadata(sb, ElarionManifest.VariantKey, ElarionManifest.EncodeVariant(variant));

        foreach (var container in settingContainerEntries.OrderBy(static c => c.ContainerFqn, StringComparer.Ordinal))
            AppendAssemblyMetadata(sb, ElarionManifest.SettingContainerKey,
                ElarionManifest.EncodeSettingContainer(container));

        foreach (var flag in featureFlags)
            AppendAssemblyMetadata(sb, ElarionManifest.FeatureFlagKey, ElarionManifest.EncodeFeatureFlag(flag));

        foreach (var filter in registrars) AppendResourceFilterRegistrar(sb, filter);

        return new ManifestOutput(sb.ToString(), diagnostics.ToEquatableArray());
    }

    // The public registrar of a non-public [ResourceFilter]: the host bootstrapper of another assembly calls it, because
    // it cannot name the filter itself. It registers exactly what the bootstrapper would (a TryAdd, so a composed rule
    // the application registered wins).
    private static void AppendResourceFilterRegistrar(StringBuilder sb, ElarionManifest.ResourceFilter filter) {
        const string tryAdd = "global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions";
        var registrar = filter.RegistrarFqn!.Substring("global::".Length);
        var lastDot = registrar.LastIndexOf('.');
        var className = lastDot < 0 ? registrar : registrar.Substring(lastDot + 1);
        var serviceType = $"{ElarionGeneratorConventions.QueryAuthorizerTypeFqn}<{filter.EntityFqn}>";

        sb.AppendLine();
        // A block-scoped namespace: the file also holds the assembly attributes, which a file-scoped one would not allow.
        if (lastDot >= 0) {
            sb.AppendLine($"namespace {registrar.Substring(0, lastDot)}");
            sb.AppendLine("{");
        }

        sb.AppendLine($"/// <summary>Registers the non-public <c>[ResourceFilter]</c> <c>{filter.SpecFqn.Replace("global::", string.Empty)}</c> for the host bootstrapper.</summary>");
        sb.AppendLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine("    public static void Register(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        sb.AppendLine("    {");
        sb.AppendLine(filter.IsShared
            ? $"        {tryAdd}.TryAddScoped<{serviceType}, {filter.SpecFqn}>(services);"
            : $"        {tryAdd}.TryAddSingleton<{serviceType}>(services, {filter.SpecFqn}.{ElarionGeneratorConventions.ResourceFilterSpecificationMember});");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        if (lastDot >= 0) sb.AppendLine("}");
    }

    /// <summary>The module model of the assembly: the derived dependencies of its modules, the part it is, and the roles
    /// its assembly attributes claim.</summary>
    private sealed record ModuleModel(
        EquatableArray<ModuleDependencyDiscovery.ModuleDependencies> Dependencies,
        ModuleScanner.Module? Part,
        AssemblyRoles Roles);

    /// <summary>The modules the assembly names as a part and as a contract (ADR-0140).</summary>
    private sealed record AssemblyRoles(string AssemblyName, string? Part, string? Contracts);

    private static AssemblyRoles ReadRoles(Compilation compilation) {
        string? part = null;
        string? contracts = null;
        foreach (var attribute in compilation.Assembly.GetAttributes()) {
            if (attribute.ConstructorArguments.Length != 1 ||
                attribute.ConstructorArguments[0].Kind == TypedConstantKind.Array ||
                attribute.ConstructorArguments[0].Value is not string name)
                continue;

            switch (attribute.AttributeClass?.ToDisplayString()) {
                case ElarionGeneratorConventions.ModulePartAttribute:
                    part ??= name;
                    break;
                case ElarionGeneratorConventions.ModuleContractsAttribute:
                    contracts ??= name;
                    break;
            }
        }

        return new AssemblyRoles(compilation.AssemblyName ?? string.Empty, part, contracts);
    }

    private static void ReportInvalidDatabaseParts(ElarionManifest.Module module, List<DiagnosticInfo> diagnostics) {
        if (module.DatabaseParts.IsEmpty)
            return;

        void Report(string problem) {
            diagnostics.Add(DiagnosticInfo.Create(InvalidDatabaseParts, (Location?)null, module.ModuleName, problem));
        }

        if (module.Database is not null)
            Report($"names the database {module.Database} and declares parts for databases");
        foreach (var group in module.DatabaseParts.GroupBy(static p => p.Database).Where(static g => g.Count() > 1))
            Report($"declares {group.Count()} parts for {group.Key}");
        foreach (var assembly in module.DatabaseParts.GroupBy(static p => p.Assembly, StringComparer.OrdinalIgnoreCase)
                     .Where(static g => g.Key.Length > 0 && g.Select(static p => p.Database).Distinct().Count() > 1))
            Report($"declares '{assembly.Key}' as its part for more than one database");
        foreach (var part in module.DatabaseParts) {
            if (part.Assembly.Trim().Length == 0)
                Report($"declares a part for {part.Database} with no assembly name");
            if (part.Database is not ("PostgreSql" or "Sqlite"))
                Report($"declares a part for {part.Database}, which runs no migrations");
        }
    }

    private static void ReportConflictingRoles(
        AssemblyRoles roles, EquatableArray<ElarionManifest.Module> modules, List<DiagnosticInfo> diagnostics) {
        var declared = string.Join(", ", modules.Select(static m => "'" + m.ModuleName + "'").Distinct());
        if (roles.Part is not null && roles.Contracts is not null)
            diagnostics.Add(DiagnosticInfo.Create(
                ConflictingModuleRole, (Location?)null, roles.AssemblyName,
                $"is a part of module '{roles.Part}' and the contract of module '{roles.Contracts}'"));
        if (roles.Part is not null && modules.Length > 0)
            diagnostics.Add(DiagnosticInfo.Create(
                ConflictingModuleRole, (Location?)null, roles.AssemblyName,
                $"is a part of module '{roles.Part}' and declares the module {declared}"));
        if (roles.Contracts is not null && modules.Length > 0)
            diagnostics.Add(DiagnosticInfo.Create(
                ConflictingModuleRole, (Location?)null, roles.AssemblyName,
                $"is the contract of module '{roles.Contracts}' and declares the module {declared}"));
    }

    private static void AppendAssemblyMetadata(StringBuilder sb, string key, string value) {
        sb.Append("[assembly: global::System.Reflection.AssemblyMetadataAttribute(");
        sb.Append(SymbolDisplay.FormatLiteral(key, true));
        sb.Append(", ");
        sb.Append(SymbolDisplay.FormatLiteral(value, true));
        sb.AppendLine(")]");
    }
}
