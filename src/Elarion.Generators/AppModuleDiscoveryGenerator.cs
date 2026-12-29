using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Generates the fixed-name <c>ElarionBootstrapper</c> class that auto-discovers all classes annotated
/// with <c>[AppModule]</c> and emits feature-flag-gated calls to their convention-based
/// static methods (<c>ConfigureServices</c>, <c>MapEndpoints</c>), plus
/// <c>[ModuleEndpoints]</c> contributor classes declaring endpoint hooks for a module from outside its assembly
/// (current compilation and referenced manifests), called inside the named module's feature gate.
/// <para>
/// It additionally groups <c>[HttpEndpoint]</c> and <c>[Operation]</c> handlers by their owning module
/// (longest-prefix namespace match) and emits per-module methods — <c>Map{Module}Http</c>,
/// <c>Add{Module}Handlers</c>, and <c>Get{Module}McpMetadata</c> — plus gated aggregate entry points
/// (<c>MapElarionEndpoints</c>, <c>RegisterHandlers</c>, <c>GetMcpMetadata</c>). <c>RegisterHandlers</c> builds
/// the single transport-neutral <c>OperationDispatcher</c> (the named bus); each operation carries its
/// <c>OperationTransports</c> flags, so the operation wire and MCP each expose only the subset they serve. A
/// handler chooses its surfaces via <c>[Operation(..., Transports = OperationTransports.Rpc | OperationTransports.Mcp)]</c>
/// (both by default), so an operation can be on the operation wire only, on MCP only, or on both. This makes a disabled module
/// disappear across every transport surface, and
/// the per-module methods are emitted as extension methods, so they double as the customization hook (e.g.
/// <c>app.MapGroup("/billing").RequireAuthorization(policy).MapBillingHttp()</c>).
/// Transport-specific emission/discovery is shared with the flat generators via
/// <see cref="HttpEndpointEmission"/>, <see cref="RpcMethodEmission"/>, and <see cref="McpMetadataEmission"/>.
/// </para>
/// <para>
/// It runs in the application assembly (ADR-0152): an executable that is no test project, unless the
/// <c>ElarionBootstrapper</c> build property says otherwise. The generator emits the
/// fixed-name <c>ElarionBootstrapper</c> static into the host's root namespace (ADR-0018), consumes per-assembly
/// Elarion manifests from references, directly reads modules, transport handlers, and resource filters declared
/// in the current compilation (so a single-project host — Program and modules in one csproj — wires its
/// transports without a referenced module assembly), and topologically sorts discovered modules by declared
/// dependencies.
/// </para>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class AppModuleDiscoveryGenerator : IIncrementalGenerator {
    private const string AppModuleAttributeMetadataName = ElarionGeneratorConventions.AppModuleAttribute;

    private const string ModuleEndpointsAttributeMetadataName = ElarionGeneratorConventions.ModuleEndpointsAttribute;

    private const string UnmatchedModuleName = "<Unmatched>";

    private static readonly DiagnosticDescriptor SharedModuleNamespace = new(
        "ELMOD001",
        "Multiple app modules share a namespace",
        "Modules '{0}' and '{1}' share namespace '{2}'; generated transport handlers in that namespace are "
        + "associated with the alphabetically first matching module",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor ModuleEndpointsUnknownModule = new(
        "ELMOD004",
        "[ModuleEndpoints] names an unknown module",
        "Class '{0}' is annotated with [ModuleEndpoints(\"{1}\")] but no discovered [AppModule] is named '{1}'; "
        + "its endpoint hooks are not mapped",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor DuplicateResourceFilter = new(
        "ELMOD007",
        "Entity has more than one registered [ResourceFilter]",
        "Entity '{0}' has more than one registered [ResourceFilter] ({1}); an injected "
        + "IQueryAuthorizer and the filter-backed [RequireResource] check resolve only one of them. Set Register = false "
        + "on the filters that are building blocks, and keep the one that is the whole rule.",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true);

    internal static readonly DiagnosticDescriptor ModuleOperationCollision = new(
        "ELMOD019",
        "Two modules declare the same operation name",
        "Modules '{1}' and '{2}' both declare the operation '{0}'; an operation name is its URL and must belong to "
        + "one module. Rename the operation in one of them, for example by starting it with a resource of that module.",
        "Elarion.Modules",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor DependencyCycle = new(
        "ELMOD009",
        "Modules depend on each other",
        "The modules {0} depend on each other, through the types they inject or the read surfaces they read, so no "
        + "dependency orders them; they initialize together, by name: {1}. A mutual dependency is allowed when each "
        + "module needs the other; neither may rely on the other having initialized first.",
        "Elarion.Modules",
        DiagnosticSeverity.Info,
        true);

    private static readonly DiagnosticDescriptor MissingDependency = new(
        "ELMOD012",
        "A module depends on a module the application does not compose",
        "Module '{0}' injects a type of module '{1}', which the application does not compose; {2}, or stop injecting its "
        + "types",
        "Elarion.Modules",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor PartOfMissingModule = new(
        "ELMOD013",
        "A module part names a module the application does not compose",
        "Assembly part '{0}' belongs to module '{1}', which the application does not compose; reference the "
        + "assembly that declares [AppModule(\"{1}\")], or remove the part",
        "Elarion.Modules",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor UnknownSwitchableModule = new(
        "ELMOD014",
        "[SwitchableModules] names a module the application does not compose",
        "[assembly: SwitchableModules] names '{0}', but no composed [AppModule] is named '{0}'; the name switches "
        + "nothing",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor UnknownOptInModule = new(
        "ELMOD036",
        "[OptInModules] names no opt-in module",
        "[assembly: OptInModules] names '{0}', {1}",
        "Elarion.Modules",
        DiagnosticSeverity.Error,
        true);

    private const string TryAddExtensions =
        "global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions";

    private sealed record ClassTarget(string? Namespace, string ClassName);

    /// <summary>
    /// A <c>[ModuleEndpoints]</c> contributor merged from the current compilation (with a location for
    /// diagnostics) or a referenced assembly's manifest (no location). Hook-less classes never get this far —
    /// the manifest generator reports them (ELMOD005) and skips them.
    /// </summary>
    private sealed record ModuleEndpointsEntry(
        string ModuleName,
        string TypeFqn,
        bool HasMapEndpoints,
        bool HasConfigureEndpointGroup,
        LocationInfo Location
    );

    private sealed record ModuleEntry(
        string ModuleName,
        string Namespace,
        string TypeFqn,
        EquatableArray<string> DependsOn,
        bool HasConfigureServices,
        bool HasMapEndpoints,
        bool HasConfigureEndpointGroup,
        bool EmitDefaultServices,
        string? Schema,
        string? Database,
        EquatableArray<ElarionManifest.DatabasePart> DatabaseParts,
        string? HttpApi = null,
        bool OptIn = false,
        // The module's generated services class has the method that records its uses (ADR-0306); one compiled before it
        // existed records them in its registration.
        bool RecordsUses = false
    ) {
        /// <summary>Whether the host names the module in <c>[assembly: SwitchableModules]</c>, so configuration can
        /// switch it off; set once the composition is known.</summary>
        public bool Switchable { get; init; }
    }

    /// <summary>Grouped transport handlers, keyed by owning module name, plus the unmatched buckets.</summary>
    private sealed record TransportMaps(
        IReadOnlyDictionary<string, List<HttpEndpointEmission.Model>> HttpByModule,
        IReadOnlyList<HttpEndpointEmission.Model> UnmatchedHttp,
        IReadOnlyDictionary<string, List<RpcMethodEmission.Model>> RpcByModule,
        IReadOnlyList<RpcMethodEmission.Model> UnmatchedRpc,
        IReadOnlyDictionary<string, List<ElarionManifest.ResourceFilter>> ResourceFiltersByModule,
        IReadOnlyList<ElarionManifest.ResourceFilter> UnmatchedResourceFilters
    ) {
        public bool HasHttp => HttpByModule.Count > 0 || UnmatchedHttp.Count > 0;

        /// <summary>The HTTP APIs the composed routes declare (ADR-0233), in ordinal order.</summary>
        public IReadOnlyList<string> HttpApis { get; } = HttpByModule.Values.SelectMany(static endpoints => endpoints)
            .Concat(UnmatchedHttp)
            .Select(static endpoint => endpoint.HttpApi).OfType<string>()
            .Distinct(StringComparer.Ordinal).OrderBy(static api => api, StringComparer.Ordinal).ToList();

        public bool HasResourceFilters => ResourceFiltersByModule.Count > 0 || UnmatchedResourceFilters.Count > 0;

        public bool HasRpc => HasRpcSurface(static m => m.OnRpc);

        // The tool metadata table describes MCP tools and agent tools alike (ADR-0207).
        public bool HasMcp => HasRpcSurface(static m => m.OnMcp || m.OnAgent);

        /// <summary>
        /// Any registered <c>[Operation]</c> at all, on <c>OperationTransports.None</c> too (it is mapped with no transport)
        /// — drives the shared registry.
        /// </summary>
        public bool HasHandlers => RpcByModule.Count > 0 || UnmatchedRpc.Count > 0;

        private bool HasRpcSurface(Func<RpcMethodEmission.Model, bool> predicate) {
            foreach (var list in RpcByModule.Values)
            foreach (var method in list)
                if (predicate(method))
                    return true;

            foreach (var method in UnmatchedRpc)
                if (predicate(method))
                    return true;

            return false;
        }
    }

    private const string BootstrapperTypeName = "ElarionBootstrapper";

    /// <summary>The fully-built bootstrapper output: the final source text plus its diagnostics, both
    /// value-equatable, so the source-output stage (and the re-parse of the emitted file) is skipped whenever
    /// no input actually changed.</summary>
    private sealed record BootstrapperOutput(
        string? Source,
        string? Entry,
        EquatableArray<DiagnosticInfo> Diagnostics);

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var manifestProvider = context.MetadataReferencesProvider
            .Select(static (reference, ct) => ElarionManifestReader.Read(reference, ct))
            .Collect();

        // The generated bootstrapper is framework-named (ElarionBootstrapper) and emitted into the host's root
        // namespace, so every Elarion host exposes the same composition root (ADR-0018). Triggered by the
        // assembly attribute, not a user-declared partial.
        var rootNamespace = context.CompilationProvider
            .Select(static (compilation, _) => compilation.AssemblyName ?? string.Empty)
            .Combine(context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
                options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var ns) ? ns : null))
            .Select(static (pair, _) => string.IsNullOrEmpty(pair.Right) ? pair.Left : pair.Right!);

        // Current-compilation [AppModule] declarations, discovered per node (cached per tree, ADR-0006) instead
        // of a whole-assembly symbol walk on every keystroke. Top-level types only, matching the old walk over
        // namespace type members.
        var currentModules = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AppModuleAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CreateModuleEntry(ctx))
            .Where(static entry => entry is not null)
            .Select(static (entry, _) => entry!)
            .Collect()
            .Select(static (entries, _) => entries
                .OrderBy(static e => e.TypeFqn, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("BootstrapperModules");

        // Current-compilation [ModuleEndpoints] contributors (typically the host mapping routes on behalf of a
        // web-free module assembly); referenced assemblies contribute through their manifests instead.
        var currentModuleEndpoints = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ModuleEndpointsAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => CreateModuleEndpointsEntry(ctx))
            .Where(static entry => entry is not null)
            .Select(static (entry, _) => entry!)
            .Collect()
            .Select(static (entries, _) => entries
                .OrderBy(static e => e.ModuleName, StringComparer.Ordinal)
                .ThenBy(static e => e.TypeFqn, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("BootstrapperModuleEndpoints");

        // Current-compilation transport handlers ([HttpEndpoint]/[Operation]) and [ResourceFilter] specs. A
        // single-project host (Program + modules in one csproj) has no manifest to consume them from — its own
        // manifest is emitted into this same compilation, and manifests are only read off references — so the
        // bootstrapper discovers them per node here and merges them with the referenced manifests. Shape
        // diagnostics (ELHTTP001/ELHTTP004/ELRPC002/ELMCP003) are deliberately not re-reported: the manifest
        // generator always runs alongside this one and owns them.
        var currentHttpEndpoints = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                HttpEndpointEmission.HttpEndpointAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, ct) => HttpEndpointEmission.CreateModel(ctx, null, ct))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!)
            .Collect()
            .Select(static (models, _) => models
                .OrderBy(static m => m.EndpointName, StringComparer.Ordinal)
                .ThenBy(static m => m.RequestTypeFqn, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("BootstrapperHttpEndpoints");

        var currentRpcMethods = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                RpcMethodEmission.OperationAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, ct) => RpcMethodEmission.CreateModel(ctx, null, ct))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!)
            .Collect()
            .Select(static (models, _) => models
                .OrderBy(static m => m.MethodName, StringComparer.Ordinal)
                .ThenBy(static m => m.RequestTypeFqn, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName("BootstrapperRpcMethods");

        // The error declarations a handler inherits from its pipeline decorators, module and assembly (ADR-0080),
        // and the authentication its authorization defaults require, merged against the current compilation exactly
        // as the manifest generator does; that generator reports their diagnostics.
        var scannedModules = ModuleProviders.CollectModules(context);
        var decorators = HandlerDecoratorDiscovery.Collect(context);
        var scopedRpcMethods = currentRpcMethods
            .Combine(scannedModules)
            .Combine(decorators)
            .Combine(context.CompilationProvider)
            .Combine(rootNamespace)
            .Select(static (source, ct) => {
                var ((((methods, modules), declarations), compilation), rootNs) = source;
                // The bootstrapper only runs in the host, so its own host-wide decorators wrap its handlers.
                return ClientRequirementScopes.Apply(
                    ErrorContractScopes.Apply(methods, modules, declarations, true, compilation, null, ct), modules,
                    compilation, rootNs, ct);
            })
            .WithTrackingName("BootstrapperRpcErrorScopes");

        // The client contracts of the endpoints off the operation wire (ADR-0219) are completed by the same two stages.
        var scopedHttpEndpoints = currentHttpEndpoints
            .Combine(scannedModules)
            .Combine(decorators)
            .Combine(context.CompilationProvider)
            .Combine(rootNamespace)
            .Select(static (source, ct) => {
                var ((((endpoints, modules), declarations), compilation), rootNs) = source;
                return HttpEndpointEmission.ApplyContractScopes(
                    endpoints, modules, declarations, true, compilation, rootNs, ct);
            })
            .WithTrackingName("BootstrapperHttpContractScopes");

        // The host-wide decorators (ADR-0146), for the pipeline contributor that wraps the handlers of referenced
        // assemblies, and for the errors those handlers' operations inherit from them.
        var hostPipeline = decorators
            .Combine(context.CompilationProvider)
            .Select(static (source, ct) => HostPipelineEmission.Build(source.Left, source.Right, ct))
            .WithTrackingName("BootstrapperHostPipeline");

        var currentResourceFilters = ResourceFilterDiscovery.Collect(context)
            .WithTrackingName("BootstrapperResourceFilters");

        // Deliberately compilation-fresh, cheap per-keystroke probes (symbol-table lookups only): the assembly
        // trigger, and which referenced modules' generated ConfigureDefaultServices siblings exist. Both project
        // to small equatable values, so downstream stays cached when they don't change.
        var trigger = ModuleProviders.IsHost(context);
        var referencedSiblings = manifestProvider
            .Combine(context.CompilationProvider)
            .Select(static (source, _) => ProbeReferencedSiblings(source.Left, source.Right))
            .WithTrackingName("BootstrapperSiblings");
        // Whether the host can register migration streams (ADR-0143): Elarion.Sql is referenced.
        var hasMigrationStreams = context.CompilationProvider
            .Select(static (compilation, _) =>
                compilation.GetTypeByMetadataName(MigrationStreamMetadataName) is not null);

        // The module model of the current compilation (ADR-0140): its modules' derived dependencies, the part it is
        // (when it is one), and the modules the host names as switchable and as opted in.
        var moduleModel = ModuleDependencyDiscovery.Collect(context, scannedModules)
            .Combine(ModuleProviders.ModulePart(context))
            .Combine(context.CompilationProvider.Select(static (compilation, _) =>
                HostOptIns.ReadNames(compilation, ElarionGeneratorConventions.SwitchableModulesAttribute)))
            .Combine(HostOptIns.Collect(context))
            .Select(static (source, _) => new CurrentModuleModel(
                source.Left.Left.Left, source.Left.Left.Right, source.Left.Right, source.Right))
            .WithTrackingName("BootstrapperModuleModel");

        // The composition entry's inputs (ADR-0152, ADR-0153): what the references contribute (assembly services,
        // package defaults, ports), the current compilation's own ports, and which framework types the host can call.
        var hostReferences = HostReferences.Collect(context);
        var currentPorts = PortDiscovery.Collect(context);
        var contractPorts = PortDiscovery.ReferencedContracts(context);
        var hostFeatures = context.CompilationProvider
            .Select(static (compilation, _) => new HostFeatures(
                compilation.GetTypeByMetadataName(CompositionMetadataName) is not null,
                compilation.GetTypeByMetadataName(EndpointMapMetadataName) is not null,
                compilation.GetTypeByMetadataName(McpMetadataSourceMetadataName) is not null))
            .WithTrackingName("BootstrapperHostFeatures");
        var composition = hostReferences
            .Combine(currentPorts)
            .Combine(contractPorts)
            .Combine(hostFeatures)
            .Combine(ComposedAssemblies.Collect(context))
            .Combine(ModuleReadDiscovery.CollectForHost(context))
            .Select(static (source, _) => new CompositionInputs(
                source.Left.Left.Left.Left.Left,
                source.Left.Left.Left.Left.Right.Ports.Concat(source.Left.Left.Left.Right).ToEquatableArray(),
                source.Left.Left.Right,
                source.Left.Right,
                source.Right));

        var model = manifestProvider
            .Combine(currentModules)
            .Combine(currentModuleEndpoints)
            .Combine(scopedHttpEndpoints)
            .Combine(scopedRpcMethods)
            .Combine(currentResourceFilters)
            .Combine(referencedSiblings)
            .Combine(trigger)
            .Combine(rootNamespace)
            .Combine(moduleModel)
            .Combine(hasMigrationStreams)
            .Combine(hostPipeline)
            .Combine(composition)
            .Select(static (source, ct) => {
                var ((((((((((((manifests, modules), moduleEndpoints), httpEndpoints), rpcMethods), resourceFilters),
                    siblings), hasTrigger), rootNs), current), migrationStreams), host), inputs) = source;
                return BuildBootstrapperOutput(
                    manifests, modules, moduleEndpoints, httpEndpoints, rpcMethods, resourceFilters,
                    siblings, hasTrigger, rootNs, current, migrationStreams, host, inputs, ct);
            })
            .WithTrackingName("Bootstrapper");

        context.RegisterSourceOutput(model, static (spc, output) => {
            foreach (var diagnostic in output.Diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            if (output.Source is not null)
                spc.AddSource("ElarionBootstrapper.g.cs", SourceText.From(output.Source, Encoding.UTF8));
            if (output.Entry is not null)
                spc.AddSource("ElarionEntry.g.cs", SourceText.From(output.Entry, Encoding.UTF8));
        });
    }

    private const string CompositionMetadataName = "Elarion.Hosting.ElarionComposition";
    private const string CompositionFqn = "global::Elarion.Hosting.ElarionComposition";
    private const string EndpointMapMetadataName = "Elarion.AspNetCore.ElarionEndpointMap";
    private const string McpMetadataSourceMetadataName = "Elarion.JsonRpc.Mcp.IRpcMcpMetadataSource";
    private const string ElarionBuilderFqn = "global::Elarion.Abstractions.Hosting.IElarionBuilder";

    /// <summary>
    /// The framework types the host can call: the composition entry (core), the endpoint map (ASP.NET) and the MCP tool
    /// table (JSON-RPC).
    /// </summary>
    /// <param name="HasComposition">The host references Elarion core, whose composition entry it calls.</param>
    /// <param name="HasEndpointMap">The host references Elarion.AspNetCore, whose endpoint map it registers.</param>
    /// <param name="HasMcpMetadata">
    /// The host references Elarion.JsonRpc, whose types describe the MCP tool table. A host without it (a worker, a test
    /// host) serves no MCP and gets no table.
    /// </param>
    private sealed record HostFeatures(bool HasComposition, bool HasEndpointMap, bool HasMcpMetadata);

    /// <summary>The composition entry's inputs: the references' contributions, the ports of the compilation and of the
    /// referenced contract assemblies, the host's features, and what the modules read of each other (ADR-0171).</summary>
    private sealed record CompositionInputs(
        HostReferences References,
        EquatableArray<PortDiscovery.Port> OwnPorts,
        HostFeatures Features,
        ComposedAssemblies Assemblies,
        ModuleReadDiscovery.HostReads Reads);

    private static BootstrapperOutput BuildBootstrapperOutput(
        ImmutableArray<ManifestReadResult> manifests,
        EquatableArray<ModuleEntry> currentModules,
        EquatableArray<ModuleEndpointsEntry> currentModuleEndpoints,
        EquatableArray<HttpEndpointEmission.Model> currentHttpEndpoints,
        EquatableArray<RpcMethodEmission.Model> currentRpcMethods,
        EquatableArray<ElarionManifest.ResourceFilter> currentResourceFilters,
        ReferencedSiblings referencedSiblings,
        bool hasTrigger,
        string rootNs,
        CurrentModuleModel current,
        bool hasMigrationStreams,
        HostPipelineEmission.Model hostPipeline,
        CompositionInputs inputs,
        CancellationToken ct) {
        // The composition entry lives in Elarion core: an executable that references only the contracts gets none.
        if (!hasTrigger || !inputs.Features.HasComposition)
            return new BootstrapperOutput(null, null, EquatableArray<DiagnosticInfo>.Empty);

        var diagnostics = new List<DiagnosticInfo>();
        foreach (var result in manifests)
            if (result.Diagnostic is { } manifestDiagnostic)
                diagnostics.Add(manifestDiagnostic);

        // An opt-in module the host does not name is not composed (ADR-0317): from here on nothing sees an entry of it.
        var available = current.OptIns.Available(manifests);
        ReportOptIns(current.OptIns, manifests, currentModules, available, diagnostics);
        manifests = current.OptIns.Compose(manifests, currentModules.Select(static module => module.ModuleName));
        var optInModules = inputs.Assemblies.Available(current.OptIns);
        inputs = inputs with {
            References = inputs.References.Compose(current.OptIns),
            Assemblies = inputs.Assemblies.Compose(current.OptIns)
        };

        var manifest = ElarionManifest.Data.Combine(manifests.Select(static r => r.Data));
        var recordingUses = new HashSet<string>(referencedSiblings.RecordingUses.AsImmutableArray, StringComparer.Ordinal);
        var currentEntries = currentModules
            .Select(entry => entry with {
                DependsOn = ModuleDependencyDiscovery.Of(current.Dependencies, entry.ModuleName)
            })
            .ToEquatableArray();
        var entries = CollectModuleEntries(currentEntries, manifest.Modules,
            new HashSet<string>(referencedSiblings.Modules.AsImmutableArray, StringComparer.Ordinal), recordingUses, diagnostics);
        var parts = CollectModuleParts(manifest.ModuleParts, current, entries, diagnostics);
        var switchable = CollectSwitchable(current.Switchable, entries, diagnostics);
        var dependencies = CollectDependencies(entries, parts, available, diagnostics);
        // The read dependencies (ADR-0171), derived from the SQL the modules name: they order the modules and their
        // migration streams, but never the switches, since a switched-off source keeps its tables.
        var reads = ModuleReadDiscovery.Compose(
            inputs.Reads,
            entries.Select(static e => new ModuleReadDiscovery.KnownModule(e.ModuleName, e.Schema)).ToList(),
            diagnostics);
        var order = MergeReadDependencies(dependencies, reads);
        var sorted = TopologicalSort(entries, order, diagnostics);
        ct.ThrowIfCancellationRequested();

        // A type of the current compilation belongs to the part it is, or to its own module whose namespace contains
        // it; namespaces never match across assemblies (ADR-0140).
        var currentScopes = currentModules
            .Select(static entry => new ModuleScanner.Module(entry.ModuleName, entry.Namespace, string.Empty, string.Empty))
            .ToList();
        var currentPart = current.Part?.Name;

        var transport = CollectTransportMaps(
            manifests, currentHttpEndpoints, currentRpcMethods, currentResourceFilters,
            ns => currentPart ?? ModuleScanner.FindBest(ns, currentScopes)?.Name, entries, hostPipeline, diagnostics);
        var contributors = CollectModuleEndpointContributors(
            currentModuleEndpoints, manifest.ModuleEndpointHooks, entries, diagnostics);

        var composed = sorted
            .Select(entry => entry with { Switchable = switchable.Contains(entry.ModuleName) })
            .ToList();
        // The part this assembly is gets the method in the same pass.
        if (current.Part is not null)
            recordingUses.Add(PartRegistrar(current.Part));
        var composition = new Composition(
            composed, switchable, dependencies, order, reads, parts, recordingUses, hasMigrationStreams, optInModules);
        var target = new ClassTarget(rootNs.Length == 0 ? null : rootNs, BootstrapperTypeName);
        var code = BuildSource(target, composition, transport, contributors, hostPipeline, inputs);
        return new BootstrapperOutput(code, BuildEntry(target), diagnostics.ToEquatableArray());
    }

    /// <summary>The module model of the bootstrapper's own compilation (ADR-0140).</summary>
    private sealed record CurrentModuleModel(
        EquatableArray<ModuleDependencyDiscovery.ModuleDependencies> Dependencies,
        ModuleScanner.Module? Part,
        EquatableArray<string> Switchable,
        HostOptIns OptIns);

    /// <summary>
    /// The composed modules in initialization order, which of them the host lets configuration switch off, the
    /// modules each depends on through the types it injects, the modules each comes after (those and the sources it
    /// reads, ADR-0171), what each reads and publishes, the parts each is extended by, the registrars of parts that record
    /// what the part uses (ADR-0306), whether the host can register migration streams, and the opt-in modules the host
    /// references and does not name (ADR-0317).
    /// </summary>
    private sealed record Composition(
        List<ModuleEntry> Modules,
        HashSet<string> Switchable,
        Dictionary<string, List<string>> Dependencies,
        Dictionary<string, List<string>> Order,
        ModuleReadDiscovery.ReadComposition Reads,
        Dictionary<string, List<ElarionManifest.ModulePart>> Parts,
        HashSet<string> RecordingUses,
        bool HasMigrationStreams,
        IReadOnlyList<ComposedAssemblies.ModuleAssembly> Available);

    // The modules each module comes after: those it injects, the sources it reads, and the optional sources it reads
    // that the application composes.
    private static Dictionary<string, List<string>> MergeReadDependencies(
        Dictionary<string, List<string>> dependencies,
        ModuleReadDiscovery.ReadComposition reads) {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pair in dependencies) {
            var names = new SortedSet<string>(pair.Value, StringComparer.Ordinal);
            if (reads.Reads.TryGetValue(pair.Key, out var required))
                names.UnionWith(required);
            if (reads.OptionalReads.TryGetValue(pair.Key, out var optional))
                names.UnionWith(optional.Where(dependencies.ContainsKey));
            names.Remove(pair.Key);
            result[pair.Key] = names.ToList();
        }

        return result;
    }

    // The names of [assembly: OptInModules] that opt into nothing (ELMOD036), and a module of the host's own assembly that
    // declares itself opt-in (ELMOD037): the application is the one that would name it.
    private static void ReportOptIns(
        HostOptIns optIns,
        ImmutableArray<ManifestReadResult> manifests,
        EquatableArray<ModuleEntry> currentModules,
        IReadOnlyList<string> available,
        List<DiagnosticInfo> diagnostics) {
        foreach (var module in currentModules.Where(static module => module.OptIn))
            diagnostics.Add(DiagnosticInfo.Create(
                ElarionManifest.InvalidOptIn, (Location?)null, module.ModuleName,
                "is declared in the application's own assembly, which composes it; leave OptIn out"));

        var modules = manifests.SelectMany(static result => result.Data.Modules).ToList();
        var known = new HashSet<string>(
            modules.Where(static module => module.OptIn).Select(static module => module.ModuleName), StringComparer.Ordinal);
        foreach (var name in optIns.Named) {
            if (known.Contains(name))
                continue;

            var isComposed = modules.Any(module => module.ModuleName == name)
                             || currentModules.Any(module => module.ModuleName == name);
            diagnostics.Add(DiagnosticInfo.Create(
                UnknownOptInModule, (Location?)null, name,
                isComposed
                    ? "which the application composes without being named; remove the name"
                    : "but no referenced assembly has an opt-in module of that name"
                      + (available.Count == 0
                          ? string.Empty
                          : "; those it does not name are " + string.Join(", ", available.Select(static n => $"'{n}'")))));
        }
    }

    // The parts of every composed module: from referenced manifests, and the current compilation when it is a part.
    // A part of a module the application does not compose is an error (ELMOD013): its registrations would have no
    // switch to run under.
    private static Dictionary<string, List<ElarionManifest.ModulePart>> CollectModuleParts(
        IReadOnlyList<ElarionManifest.ModulePart> manifestParts,
        CurrentModuleModel current,
        List<ModuleEntry> modules,
        List<DiagnosticInfo> diagnostics) {
        var known = new HashSet<string>(modules.Select(static m => m.ModuleName), StringComparer.Ordinal);
        var all = new List<ElarionManifest.ModulePart>();
        if (current.Part is { } part)
            all.Add(new ElarionManifest.ModulePart(
                part.Name,
                PartRegistrar(part),
                ModuleDependencyDiscovery.Of(current.Dependencies, part.Name)));
        all.AddRange(manifestParts);

        var byModule = new Dictionary<string, List<ElarionManifest.ModulePart>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in all) {
            if (!seen.Add(entry.RegistrarFqn))
                continue;

            if (!known.Contains(entry.ModuleName)) {
                diagnostics.Add(DiagnosticInfo.Create(
                    PartOfMissingModule, (Location?)null, DisplayTypeName(entry.RegistrarFqn), entry.ModuleName));
                continue;
            }

            Bucket(byModule, entry.ModuleName).Add(entry);
        }

        foreach (var list in byModule.Values)
            list.Sort(static (a, b) => string.Compare(a.RegistrarFqn, b.RegistrarFqn, StringComparison.Ordinal));

        return byModule;
    }

    private static string PartRegistrar(ModuleScanner.Module part) {
        return "global::" + (part.Namespace.Length > 0 ? part.Namespace + "." : string.Empty)
                          + ModuleDefaultsEmitter.SiblingClassName(part.TypeName);
    }

    private static HashSet<string> CollectSwitchable(
        EquatableArray<string> names, List<ModuleEntry> modules, List<DiagnosticInfo> diagnostics) {
        var known = new HashSet<string>(modules.Select(static m => m.ModuleName), StringComparer.Ordinal);
        var switchable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            if (known.Contains(name))
                switchable.Add(name);
            else
                diagnostics.Add(DiagnosticInfo.Create(UnknownSwitchableModule, (Location?)null, name));

        return switchable;
    }

    // A module's dependencies are those of its own types and of its parts' types, without itself. A dependency on a
    // module the application does not compose is an error (ELMOD012) and orders nothing.
    private static Dictionary<string, List<string>> CollectDependencies(
        List<ModuleEntry> modules,
        Dictionary<string, List<ElarionManifest.ModulePart>> parts,
        IReadOnlyList<string> available,
        List<DiagnosticInfo> diagnostics) {
        var known = new HashSet<string>(modules.Select(static m => m.ModuleName), StringComparer.Ordinal);
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var module in modules) {
            var names = new SortedSet<string>(module.DependsOn, StringComparer.Ordinal);
            if (parts.TryGetValue(module.ModuleName, out var moduleParts))
                foreach (var part in moduleParts)
                    names.UnionWith(part.DependsOn);

            names.Remove(module.ModuleName);
            var dependencies = new List<string>();
            foreach (var name in names)
                if (known.Contains(name))
                    dependencies.Add(name);
                else
                    diagnostics.Add(DiagnosticInfo.Create(
                        MissingDependency, (Location?)null, module.ModuleName, name,
                        available.Contains(name)
                            ? $"name it in [assembly: OptInModules(\"{name}\")]"
                            : $"reference the assembly that declares [AppModule(\"{name}\")]"));

            result[module.ModuleName] = dependencies;
        }

        return result;
    }

    /// <summary>
    /// Merges <c>[ModuleEndpoints]</c> contributors from the current compilation and referenced manifests,
    /// bucketed by module name. A contributor naming a module no discovery produced is reported (ELMOD004) and
    /// skipped — mapping it ungated would defeat the feature gate the attribute exists to reuse.
    /// </summary>
    private static Dictionary<string, List<ModuleEndpointsEntry>> CollectModuleEndpointContributors(
        EquatableArray<ModuleEndpointsEntry> currentEntries,
        IReadOnlyList<ElarionManifest.ModuleEndpoints> manifestEntries,
        List<ModuleEntry> modules,
        List<DiagnosticInfo> diagnostics) {
        var knownModules = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in modules)
            knownModules.Add(module.ModuleName);

        var merged = new List<ModuleEndpointsEntry>();
        foreach (var entry in currentEntries)
            merged.Add(entry);
        foreach (var hooks in manifestEntries)
            merged.Add(new ModuleEndpointsEntry(
                hooks.ModuleName, hooks.TypeFqn, hooks.HasMapEndpoints, hooks.HasConfigureEndpointGroup, default));

        var byModule = new Dictionary<string, List<ModuleEndpointsEntry>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in merged) {
            if (!seen.Add(string.Join("\u001f", entry.ModuleName, entry.TypeFqn)))
                continue;

            if (!knownModules.Contains(entry.ModuleName)) {
                diagnostics.Add(DiagnosticInfo.Create(
                    ModuleEndpointsUnknownModule, entry.Location, DisplayTypeName(entry.TypeFqn), entry.ModuleName));
                continue;
            }

            Bucket(byModule, entry.ModuleName).Add(entry);
        }

        // Contributors run in stable type-name order after the module's own hooks.
        foreach (var list in byModule.Values)
            list.Sort(static (a, b) => string.Compare(a.TypeFqn, b.TypeFqn, StringComparison.Ordinal));

        return byModule;
    }

    private static string DisplayTypeName(string typeFqn) {
        return typeFqn.StartsWith("global::", StringComparison.Ordinal) ? typeFqn.Substring(8) : typeFqn;
    }

    /// <summary>What the generated services classes of the referenced modules and parts have.</summary>
    /// <param name="Modules">The module types whose class exists.</param>
    /// <param name="RecordingUses">The classes, of modules and of parts, that record what the module uses (ADR-0306).</param>
    private sealed record ReferencedSiblings(EquatableArray<string> Modules, EquatableArray<string> RecordingUses);

    private static ReferencedSiblings ProbeReferencedSiblings(
        ImmutableArray<ManifestReadResult> manifests,
        Compilation compilation) {
        var modules = new SortedSet<string>(StringComparer.Ordinal);
        var recording = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var result in manifests) {
            foreach (var module in result.Data.Modules) {
                var fqn = module.TypeFqn + ModuleDefaultsEmitter.ClassSuffix;
                if (compilation.GetTypeByMetadataName(DisplayTypeName(fqn)) is not { } sibling)
                    continue;

                modules.Add(module.TypeFqn);
                if (RecordsUses(sibling))
                    recording.Add(fqn);
            }

            foreach (var part in result.Data.ModuleParts)
                if (compilation.GetTypeByMetadataName(DisplayTypeName(part.RegistrarFqn)) is { } registrar && RecordsUses(registrar))
                    recording.Add(part.RegistrarFqn);
        }

        return new ReferencedSiblings(modules.ToEquatableArray(), recording.ToEquatableArray());

        static bool RecordsUses(INamedTypeSymbol type) {
            return !type.GetMembers(ModuleDefaultsEmitter.RecordUsesMethod).IsEmpty;
        }
    }

    private static TransportMaps CollectTransportMaps(
        ImmutableArray<ManifestReadResult> manifests,
        EquatableArray<HttpEndpointEmission.Model> currentHttpEndpoints,
        EquatableArray<RpcMethodEmission.Model> currentRpcMethods,
        EquatableArray<ElarionManifest.ResourceFilter> currentResourceFilters,
        Func<string, string?> currentOwner,
        List<ModuleEntry> modules,
        HostPipelineEmission.Model hostPipeline,
        List<DiagnosticInfo> diagnostics) {
        var byName = new Dictionary<string, ModuleEntry>(StringComparer.Ordinal);
        foreach (var module in modules)
            byName[module.ModuleName] = module;

        ModuleEntry? Resolve(string? owner) {
            return owner is not null && byName.TryGetValue(owner, out var module) ? module : null;
        }

        // Each entry's module is resolved inside the assembly that declares it (ADR-0140): the current compilation's
        // entries against its own modules (or the part it is), a referenced manifest's entries against that manifest.
        // Current-compilation entries come first (mirrors CollectModuleEntries): a handler that somehow also appears
        // in a referenced manifest deduplicates to the local entry.
        var httpOwners = new List<(HttpEndpointEmission.Model Model, string? Owner)>();
        foreach (var entry in currentHttpEndpoints)
            httpOwners.Add((entry, currentOwner(entry.HandlerNamespace)));
        foreach (var result in manifests)
        foreach (var entry in result.Data.HttpEndpoints)
            httpOwners.Add((entry.ClientContract is null
                    ? entry
                    : entry with { ClientContract = HostPipelineEmission.WithErrors(entry.ClientContract, hostPipeline) },
                result.Data.OwnerOf(entry.HandlerNamespace)));

        var httpByModule = new Dictionary<string, List<HttpEndpointEmission.Model>>(StringComparer.Ordinal);
        var unmatchedHttp = new List<HttpEndpointEmission.Model>();
        var httpSeen = new HashSet<string>(StringComparer.Ordinal);
        // A route's HTTP API is its handler's, else its module's (ADR-0233), resolved before the duplicate check: two
        // HTTP APIs may serve one route template under prefixes of their own.
        var httpEntries = httpOwners
            .Where(pair => httpSeen.Add(HttpEndpointKey(pair.Model)))
            .Select(pair => pair.Model.HttpApi is null && Resolve(pair.Owner) is { HttpApi: { } moduleApi }
                ? (Model: pair.Model with { HttpApi = moduleApi }, pair.Owner)
                : pair)
            .ToList();
        httpEntries.Sort(static (a, b) => {
            var byVerb = string.Compare(a.Model.Verb, b.Model.Verb, StringComparison.Ordinal);
            if (byVerb != 0)
                return byVerb;
            var byRoute = string.Compare(a.Model.Route, b.Model.Route, StringComparison.Ordinal);
            return byRoute != 0
                ? byRoute
                : string.Compare(a.Model.EndpointName, b.Model.EndpointName, StringComparison.Ordinal);
        });
        HttpEndpointEmission.ReportDuplicateRoutes(httpEntries.Select(static pair => pair.Model).ToList(), diagnostics);
        foreach (var (entry, owner) in httpEntries) {
            var module = Resolve(owner);
            if (module is null) {
                unmatchedHttp.Add(entry);
                diagnostics.Add(DiagnosticInfo.Create(
                    HttpEndpointEmission.UnmatchedModule, (Location?)null, entry.EndpointName));
                continue;
            }

            Bucket(httpByModule, module.ModuleName).Add(entry);
        }

        ReportDuplicateClientNames(httpByModule, unmatchedHttp, diagnostics);

        var rpcOwners = new List<(RpcMethodEmission.Model Model, string? Owner)>();
        foreach (var entry in currentRpcMethods)
            rpcOwners.Add((entry, currentOwner(entry.HandlerNamespace)));
        // An operation of a referenced assembly is also wrapped by this host's host-wide decorators (ADR-0146), which
        // its own manifest could not know; the current compilation's operations got them in ErrorContractScopes.
        foreach (var result in manifests)
        foreach (var entry in result.Data.RpcMethods)
            rpcOwners.Add((HostPipelineEmission.WithErrors(entry, hostPipeline),
                result.Data.OwnerOf(entry.HandlerNamespace)));

        var rpcByModule = new Dictionary<string, List<RpcMethodEmission.Model>>(StringComparer.Ordinal);
        var unmatchedRpc = new List<RpcMethodEmission.Model>();
        var rpcSeen = new HashSet<string>(StringComparer.Ordinal);
        var rpcEntries = rpcOwners
            .Where(pair => rpcSeen.Add(RpcMethodKey(pair.Model)))
            .ToList();
        rpcEntries.Sort(static (a, b) =>
            string.Compare(a.Model.MethodName, b.Model.MethodName, StringComparison.Ordinal));
        foreach (var (entry, owner) in rpcEntries) {
            var module = Resolve(owner);
            // Resolve an inferred operation into its final, module-qualified name now that the owning module is
            // known, so the registry route and the MCP metadata table agree on one name.
            var resolved = ResolveOperationName(entry, module?.ModuleName);
            if (module is null) {
                unmatchedRpc.Add(resolved);
                diagnostics.Add(DiagnosticInfo.Create(
                    RpcMethodEmission.UnmatchedModule, (Location?)null, resolved.MethodName));
                continue;
            }

            Bucket(rpcByModule, module.ModuleName).Add(resolved);
        }

        // Final names may differ from the pre-sort operation names; re-sort each bucket for deterministic output.
        foreach (var list in rpcByModule.Values)
            list.Sort(RpcMethodOrder);
        unmatchedRpc.Sort(RpcMethodOrder);

        // Operation names key the single shared bus, so a collision (across modules, or an inferred name clashing
        // with an explicit one) would silently drop a handler at runtime — report it at compile time instead.
        ReportDuplicateOperationNames(rpcByModule, unmatchedRpc, diagnostics);
        ReportUnreadResources(rpcByModule, unmatchedRpc, diagnostics);

        // A filter of this compilation is accessible here whatever its accessibility, so it is registered directly;
        // only a referenced assembly's non-public filter goes through the registrar that assembly emitted.
        var filterOwners = new List<(ElarionManifest.ResourceFilter Filter, string? Owner)>();
        foreach (var filter in currentResourceFilters)
            filterOwners.Add((filter with { RegistrarFqn = null }, currentOwner(filter.Namespace)));
        foreach (var result in manifests)
        foreach (var filter in result.Data.ResourceFilters)
            filterOwners.Add((filter, result.Data.OwnerOf(filter.Namespace)));

        var resourceFiltersByModule =
            new Dictionary<string, List<ElarionManifest.ResourceFilter>>(StringComparer.Ordinal);
        var unmatchedResourceFilters = new List<ElarionManifest.ResourceFilter>();
        var filterEntries = filterOwners.Distinct().ToList();
        filterEntries.Sort(static (a, b) => string.Compare(a.Filter.SpecFqn, b.Filter.SpecFqn, StringComparison.Ordinal));
        ReportDuplicateResourceFilters(filterEntries.Select(static pair => pair.Filter).Distinct().ToList(), diagnostics);
        foreach (var (filter, owner) in filterEntries) {
            var module = Resolve(owner);
            // A filter under no module is registered ungated rather than silently dropped (mirrors transports).
            if (module is null)
                unmatchedResourceFilters.Add(filter);
            else
                Bucket(resourceFiltersByModule, module.ModuleName).Add(filter);
        }

        return new TransportMaps(
            httpByModule, unmatchedHttp, rpcByModule, unmatchedRpc, resourceFiltersByModule, unmatchedResourceFilters);
    }

    private static string HttpEndpointKey(HttpEndpointEmission.Model entry) {
        return string.Join("\u001f", entry.EndpointName, entry.RequestTypeFqn, entry.ResponseTypeFqn, entry.Verb, entry.Route);
    }

    // The schema names an endpoint off the operation wire like its operation (ADR-0219), so two handler classes of one
    // module with one name collide there although their routes differ.
    private static void ReportDuplicateClientNames(
        Dictionary<string, List<HttpEndpointEmission.Model>> httpByModule,
        List<HttpEndpointEmission.Model> unmatchedHttp,
        List<DiagnosticInfo> diagnostics) {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);

        void Scan(List<HttpEndpointEmission.Model> entries, string? module) {
            foreach (var entry in entries) {
                // An operation's contract is not a client name of its own: the client calls the operation.
                if (entry.ClientContract is not { OnRpc: false } contract)
                    continue;

                var name = HttpEndpointEmission.ClientName(contract, module);
                if (seen.TryGetValue(name, out var existing))
                    diagnostics.Add(DiagnosticInfo.Create(
                        HttpEndpointEmission.DuplicateClientName, (Location?)null, existing, entry.EndpointName, name));
                else
                    seen[name] = entry.EndpointName;
            }
        }

        foreach (var pair in httpByModule.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            Scan(pair.Value, pair.Key);
        Scan(unmatchedHttp, null);
    }

    private static string RpcMethodKey(RpcMethodEmission.Model entry) {
        return string.Join("\u001f", entry.MethodName, entry.RequestTypeFqn, entry.ResponseTypeFqn);
    }

    // Each registered filter becomes IQueryAuthorizer<TEntity>, and one service resolves to one registration: with two
    // filters for an entity, an injected authorizer (and the filter-backed point check) would silently be only one of
    // them. Reported once per entity, naming every filter, in the sorted order the registrations are emitted in.
    private static void ReportDuplicateResourceFilters(
        List<ElarionManifest.ResourceFilter> filters, List<DiagnosticInfo> diagnostics) {
        foreach (var group in filters
                     .GroupBy(static filter => (filter.EntityFqn, filter.IsSql))
                     .Where(static group => group.Count() > 1)
                     .OrderBy(static group => group.Key.EntityFqn, StringComparer.Ordinal)
                     .ThenBy(static group => group.Key.IsSql))
            diagnostics.Add(DiagnosticInfo.Create(
                DuplicateResourceFilter,
                (Location?)null,
                DisplayName(group.Key.EntityFqn),
                string.Join(", ", group.Select(static filter => DisplayName(filter.SpecFqn)))));

        static string DisplayName(string fqn) {
            return fqn.StartsWith("global::", StringComparison.Ordinal) ? fqn.Substring("global::".Length) : fqn;
        }
    }

    // A resource a command declares with [Writes] that no query of the host reads invalidates nothing in the generated
    // client — usually a typo (ADR-0124). Checked here because only the host sees every module's queries, its
    // referenced libraries' included. A method from a manifest older than resources counts as reading its name's
    // resource, so an old library never causes a false warning.
    private static void ReportUnreadResources(
        Dictionary<string, List<RpcMethodEmission.Model>> rpcByModule,
        List<RpcMethodEmission.Model> unmatchedRpc,
        List<DiagnosticInfo> diagnostics) {
        var all = rpcByModule.Values.SelectMany(static list => list).Concat(unmatchedRpc).ToList();
        var read = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in all) {
            if (method.Resources is null) {
                if (RpcMethodEmission.ResourceDeclaration.NameResource(method.MethodName) is { } nameResource)
                    read.Add(nameResource);
            }
            else if (method.Resources.IsQuery) {
                read.UnionWith(method.Resources.Resolve(method.MethodName));
            }
        }

        foreach (var method in all.OrderBy(static method => method.MethodName, StringComparer.Ordinal)) {
            if (method.Resources is not { IsQuery: false, IsExplicit: true } resources)
                continue;

            foreach (var resource in resources.Declared)
                if (!read.Contains(resource))
                    diagnostics.Add(DiagnosticInfo.Create(
                        RpcMethodEmission.UnreadResource, (Location?)null, method.MethodName, resource));
        }
    }

    private static void ReportDuplicateOperationNames(
        Dictionary<string, List<RpcMethodEmission.Model>> rpcByModule,
        List<RpcMethodEmission.Model> unmatchedRpc,
        List<DiagnosticInfo> diagnostics) {
        // The bus keys names case-insensitively, so detect collisions the same way. Two composed modules that declare
        // one operation name are an error naming both (ADR-0162): the name is the operation's URL, and a module's own
        // client would call the other module's handler. A collision inside one module, or with a handler under no
        // module, stays ELRPC003.
        var owners = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Scan(List<RpcMethodEmission.Model> entries, string? module) {
            foreach (var entry in entries) {
                if (owners.TryGetValue(entry.MethodName, out var owner)) {
                    if (!reported.Add(entry.MethodName))
                        continue;
                    diagnostics.Add(owner is not null && module is not null
                                    && !string.Equals(owner, module, StringComparison.Ordinal)
                        ? DiagnosticInfo.Create(
                            ModuleOperationCollision, (Location?)null, entry.MethodName, owner, module)
                        : DiagnosticInfo.Create(
                            RpcMethodEmission.DuplicateOperationName, (Location?)null, entry.MethodName));
                    continue;
                }

                owners[entry.MethodName] = module;
            }
        }

        foreach (var pair in rpcByModule.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            Scan(pair.Value, pair.Key);
        Scan(unmatchedRpc, null);
    }

    private static int RpcMethodOrder(RpcMethodEmission.Model a, RpcMethodEmission.Model b) {
        var byName = string.Compare(a.MethodName, b.MethodName, StringComparison.Ordinal);
        return byName != 0 ? byName : string.Compare(a.RequestTypeFqn, b.RequestTypeFqn, StringComparison.Ordinal);
    }

    // An inferred name becomes "{module}.{operation}" (module camel-cased); an explicit name is used verbatim.
    // Unmatched inferred handlers keep the bare operation (no module to qualify with).
    private static RpcMethodEmission.Model ResolveOperationName(RpcMethodEmission.Model entry, string? moduleName) {
        if (!entry.IsNameInferred)
            return entry;

        var name = moduleName is null
            ? entry.MethodName
            : $"{RpcMethodEmission.CamelCaseModule(moduleName)}.{entry.MethodName}";
        return entry with { MethodName = name, IsNameInferred = false };
    }

    private static List<T> Bucket<T>(Dictionary<string, List<T>> map, string key) {
        if (!map.TryGetValue(key, out var list)) {
            list = [];
            map[key] = list;
        }

        return list;
    }

    private static List<ModuleEntry> CollectModuleEntries(
        EquatableArray<ModuleEntry> currentModules,
        IReadOnlyList<ElarionManifest.Module> manifestModules,
        HashSet<string> referencedSiblings,
        HashSet<string> recordingUses,
        List<DiagnosticInfo> diagnostics) {
        // Current-compilation modules first: when the same module appears in the manifest too, deduplication
        // keeps the first entry, so the current-compilation one (EmitDefaultServices: true) wins.
        var entries = new List<ModuleEntry>();
        foreach (var entry in currentModules)
            entries.Add(entry);

        foreach (var module in manifestModules)
            entries.Add(ToModuleEntry(module, referencedSiblings.Contains(module.TypeFqn),
                recordingUses.Contains(module.TypeFqn + ModuleDefaultsEmitter.ClassSuffix)));

        entries = DeduplicateModules(entries);

        // Same-named modules from different types (two assemblies, or one assembly plus its own manifest echo)
        // would emit duplicate switch cases (CS0152) and duplicate per-module methods (CS0111) in the
        // bootstrapper. Report each duplicate (ELMOD006) and keep one deterministic winner per name.
        entries = ModuleScanner.DeduplicateByName(
            entries, static e => e.ModuleName, static e => e.TypeFqn, diagnostics);

        // Sort by name for deterministic output.
        entries.Sort(static (a, b) =>
            string.Compare(a.ModuleName, b.ModuleName, StringComparison.Ordinal));

        ReportSharedModuleNamespaces(entries, diagnostics);

        return entries;
    }

    private static ModuleEntry ToModuleEntry(ElarionManifest.Module module, bool emitDefaultServices, bool recordsUses) {
        return new ModuleEntry(
            module.ModuleName,
            module.Namespace,
            module.TypeFqn,
            module.DependsOn,
            module.HasConfigureServices,
            module.HasMapEndpoints,
            module.HasConfigureEndpointGroup,
            emitDefaultServices,
            module.Schema,
            module.Database,
            module.DatabaseParts,
            module.HttpApi,
            module.OptIn,
            recordsUses);
    }

    private static List<ModuleEntry> DeduplicateModules(IEnumerable<ModuleEntry> entries) {
        var result = new List<ModuleEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries) {
            var key = string.Join("\u001f", entry.ModuleName, entry.TypeFqn);
            if (seen.Add(key))
                result.Add(entry);
        }

        return result;
    }

    private static void
        ReportSharedModuleNamespaces(IEnumerable<ModuleEntry> entries, List<DiagnosticInfo> diagnostics) {
        var byNamespace = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (byNamespace.TryGetValue(entry.Namespace, out var existing))
                diagnostics.Add(DiagnosticInfo.Create(
                    SharedModuleNamespace, (Location?)null, existing, entry.ModuleName, entry.Namespace));
            else
                byNamespace[entry.Namespace] = entry.ModuleName;
    }

    // The per-node [AppModule] transform (cached per tree), sharing the full-fidelity read with the manifest
    // generator via AppModuleDiscovery. Top-level types only, matching the old walk over namespace type members;
    // everything read lives on the module type itself, so a stale cache entry is impossible without editing the
    // module's file.
    private static ModuleEntry? CreateModuleEntry(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol { ContainingType: null })
            return null;

        var module = AppModuleDiscovery.CreateModule(ctx);
        if (module is null)
            return null;

        // Current-compilation modules: the ConfigureDefaultServices skeleton is generated in the same pass.
        return ToModuleEntry(module, true, true);
    }

    // The per-node [ModuleEndpoints] transform (cached per tree), sharing the read with the manifest generator.
    // A class with no usable hook is dropped silently; the manifest generator (which always runs alongside this
    // one) reports it as ELMOD005.
    private static ModuleEndpointsEntry? CreateModuleEndpointsEntry(GeneratorAttributeSyntaxContext ctx) {
        var hooks = AppModuleDiscovery.CreateModuleEndpoints(ctx);
        if (hooks is null || (!hooks.HasMapEndpoints && !hooks.HasConfigureEndpointGroup))
            return null;

        return new ModuleEndpointsEntry(
            hooks.ModuleName,
            hooks.TypeFqn,
            hooks.HasMapEndpoints,
            hooks.HasConfigureEndpointGroup,
            LocationInfo.From(ctx.TargetSymbol));
    }

    /// <summary>
    /// Orders modules by their derived dependencies (ADR-0140), so a module's dependencies initialize before it. Among
    /// modules that are ready at the same time, the module names in ordinal order.
    /// </summary>
    /// <remarks>
    /// Modules that depend on each other (a cycle, found as a strongly connected component of the dependency graph) are
    /// placed as one unit: after everything any of them depends on, before everything that depends on any of them, and
    /// among themselves by name, since no dependency orders them. Each cycle is reported (ELMOD009, Info). For an
    /// acyclic graph this is Kahn's algorithm.
    /// </remarks>
    private static List<ModuleEntry> TopologicalSort(
        List<ModuleEntry> entries,
        Dictionary<string, List<string>> dependencies,
        List<DiagnosticInfo> diagnostics) {
        if (entries.Count == 0)
            return entries;

        var byName = new Dictionary<string, ModuleEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
            byName[entry.ModuleName] = entry;

        var readyOrder = StringComparer.Ordinal;
        var components = FindDependencyCycles(entries, dependencies);
        foreach (var component in components) {
            component.Sort(readyOrder);
            if (component.Count > 1)
                diagnostics.Add(DiagnosticInfo.Create(
                    DependencyCycle,
                    (Location?)null,
                    string.Join(", ", component.Select(static name => "'" + name + "'")),
                    string.Join(", ", component)));
        }

        // Kahn's algorithm over the components; a component is keyed by its first member in name order.
        var componentOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < components.Count; i++)
            foreach (var name in components[i])
                componentOf[name] = i;

        var dependents = new List<SortedSet<int>>(components.Count);
        var inDegree = new int[components.Count];
        for (var i = 0; i < components.Count; i++)
            dependents.Add(new SortedSet<int>());

        foreach (var entry in entries) {
            var to = componentOf[entry.ModuleName];
            foreach (var dep in dependencies[entry.ModuleName]) {
                var from = componentOf[dep];
                if (from != to && dependents[from].Add(to))
                    inDegree[to]++;
            }
        }

        var readyComponents = Comparer<int>.Create((left, right) =>
            readyOrder.Compare(components[left][0], components[right][0]));
        var ready = new List<int>();
        for (var i = 0; i < components.Count; i++)
            if (inDegree[i] == 0)
                InsertReady(ready, i, readyComponents);

        var sorted = new List<ModuleEntry>(entries.Count);
        while (ready.Count > 0) {
            var current = ready[0];
            ready.RemoveAt(0);
            foreach (var name in components[current])
                sorted.Add(byName[name]);

            foreach (var dependent in dependents[current]) {
                inDegree[dependent]--;
                if (inDegree[dependent] == 0)
                    InsertReady(ready, dependent, readyComponents);
            }
        }

        return sorted;
    }

    /// <summary>
    /// The strongly connected components of the module dependency graph (Tarjan's algorithm): each module alone, or
    /// the modules of one dependency cycle together.
    /// </summary>
    private static List<List<string>> FindDependencyCycles(
        List<ModuleEntry> entries,
        Dictionary<string, List<string>> dependencies) {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var components = new List<List<string>>();

        foreach (var entry in entries)
            if (!index.ContainsKey(entry.ModuleName))
                Visit(entry.ModuleName);

        return components;

        void Visit(string name) {
            var order = index.Count;
            index[name] = order;
            lowLink[name] = order;
            stack.Push(name);
            onStack.Add(name);
            foreach (var dep in dependencies[name])
                if (!index.ContainsKey(dep)) {
                    Visit(dep);
                    lowLink[name] = Math.Min(lowLink[name], lowLink[dep]);
                } else if (onStack.Contains(dep)) {
                    lowLink[name] = Math.Min(lowLink[name], index[dep]);
                }

            if (lowLink[name] != index[name])
                return;

            var component = new List<string>();
            string member;
            do {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            } while (member != name);

            components.Add(component);
        }
    }

    private static void InsertReady<T>(List<T> ready, T item, IComparer<T> order) {
        var insertAt = ready.BinarySearch(item, order);
        if (insertAt < 0)
            insertAt = ~insertAt;

        ready.Insert(insertAt, item);
    }

    private static string BuildSource(
        ClassTarget target,
        Composition composition,
        TransportMaps transport,
        Dictionary<string, List<ModuleEndpointsEntry>> contributorsByModule,
        HostPipelineEmission.Model hostPipeline,
        CompositionInputs inputs) {
        var entries = composition.Modules;
        var mapsEndpoints = inputs.Features.HasEndpointMap;
        // The tool table goes with every host that references Elarion.JsonRpc, tools or not: its declarations are what
        // a tool selection is checked against (ADR-0234), and a table without MCP entries registers no MCP server.
        var describesMcp = inputs.Features.HasMcpMetadata;
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.AppModuleDiscoveryGenerator");
        sb.AppendLine("// Do not edit this file manually.");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();

        // Usings are added only for HTTP mapping, so hosts without [HttpEndpoint] handlers get the exact same
        // output as before. The handler registry and MCP metadata are emitted fully-qualified (no using needed).
        if (transport.HasHttp && mapsEndpoints) {
            sb.AppendLine("using Elarion.AspNetCore;");
            sb.AppendLine("using Microsoft.AspNetCore.Builder;");
            sb.AppendLine("using Microsoft.AspNetCore.Http;");
            sb.AppendLine();
        }

        if (target.Namespace is not null) {
            sb.AppendLine($"namespace {target.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static partial class {target.ClassName}");
        sb.AppendLine("{");

        // --- Compose: the generated half of the composition entry (ADR-0152) ---
        sb.AppendLine(
            "    /// <summary>Composes every module, kernel service and package default of the host; the host calls it through <c>builder.AddElarion(…)</c>.</summary>");
        sb.AppendLine($"    internal static void Compose({ElarionBuilderFqn} elarion)");
        sb.AppendLine("    {");
        sb.AppendLine("        var services = elarion.Services;");
        sb.AppendLine("        var configuration = elarion.Configuration;");
        // Refuse a composition configuration cannot start: a module switched off that the host did not name as
        // switchable, or an enabled module that depends on a disabled one (ADR-0140).
        sb.AppendLine($"        {ModuleSwitchesFqn}.EnsureStartable(configuration, {ModuleSwitchTableName});");
        AppendMigrationStreams(sb, composition);
        // The canonical JSON accessor every subsystem reads. Each module's generated services class contributes the
        // module's JSON contexts to it (ADR-0149), gated with the module like the rest of its registrations.
        sb.AppendLine(
            "        global::Microsoft.Extensions.DependencyInjection.ElarionJsonServiceCollectionExtensions.AddElarionJson(services);");
        foreach (var entry in entries) {
            // Generated defaults (handlers, services, validators, jobs, node timers, event consumers) first, then those
            // of the module's parts (ADR-0140), then the module's optional hand-written ConfigureServices for custom
            // registrations. All gated. The sibling is skipped for referenced modules whose assembly predates the
            // skeleton generator.
            if (entry.EmitDefaultServices)
                EmitModuleCall(
                    sb,
                    entry,
                    $"{entry.TypeFqn}{ModuleDefaultsEmitter.ClassSuffix}.ConfigureDefaultServices(services);");

            if (composition.Parts.TryGetValue(entry.ModuleName, out var parts))
                foreach (var part in parts)
                    EmitModuleCall(sb, entry, $"{part.RegistrarFqn}.ConfigureDefaultServices(services);");

            if (entry.HasConfigureServices)
                EmitModuleCall(
                    sb,
                    entry,
                    $"{entry.TypeFqn}.ConfigureServices(services, configuration);");
        }

        // Data-level authorization filters ([ResourceFilter]) are registered as IQueryAuthorizer<T>, gated per module.
        // Discovered from each assembly's Elarion manifest, so a referenced module library's filters register here too.
        if (transport.HasResourceFilters) {
            foreach (var entry in entries)
                if (transport.ResourceFiltersByModule.ContainsKey(entry.ModuleName))
                    EmitModuleCall(sb, entry, $"{ResourceFiltersMethodName(entry.ModuleName)}(services);");

            if (transport.UnmatchedResourceFilters.Count > 0)
                sb.AppendLine($"        {ResourceFiltersMethodName(UnmatchedModuleName)}(services);");
        }

        // The host-wide decorators for the pipelines of handlers in referenced assemblies (ADR-0146).
        HostPipelineEmission.AppendRegistration(sb, hostPipeline, TryAddExtensions);
        AppendCompositionEntry(sb, target, composition, transport, inputs);
        sb.AppendLine("    }");
        sb.AppendLine();

        // --- MapElarionEndpoints (module MapEndpoints + [ModuleEndpoints] contributors + generated [HttpEndpoint] mapping, all gated) ---
        // Everything maps into one prefix-less route group that is returned, so the host attaches conventions to
        // every Elarion-mapped endpoint at once (e.g. .RequireAuthorization()); module hooks receive the group as
        // their IEndpointRouteBuilder, so they map exactly as onto the root builder.
        if (mapsEndpoints) {
        sb.AppendLine(
            "    /// <summary>Calls MapEndpoints (module-declared and [ModuleEndpoints] contributors) and maps generated [HttpEndpoint] handlers on all enabled modules, inside one prefix-less route group.</summary>");
        sb.AppendLine(
            "    /// <returns>The route group holding every mapped endpoint, so the host can add conventions to all of them (for example <c>.RequireAuthorization()</c>).</returns>");
        sb.AppendLine("    internal static global::Microsoft.AspNetCore.Routing.RouteGroupBuilder MapElarionEndpoints(");
        sb.AppendLine("        this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints,");
        sb.AppendLine("        global::Microsoft.Extensions.Configuration.IConfiguration configuration)");
        sb.AppendLine("    {");
        sb.AppendLine(
            $"        var {ElarionEndpointGroup} = global::Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions.MapGroup(endpoints, string.Empty);");
        // The routes of an HTTP API are the host's to map, with MapElarionHttpApi (ADR-0233).
        foreach (var entry in entries)
            EmitModuleEndpointMapping(
                sb,
                entry,
                transport.HttpByModule.TryGetValue(entry.ModuleName, out var moduleHttp)
                && moduleHttp.Any(static endpoint => endpoint.HttpApi is null),
                contributorsByModule.TryGetValue(entry.ModuleName, out var contributors) ? contributors : []);

        if (transport.UnmatchedHttp.Any(static endpoint => endpoint.HttpApi is null))
            sb.AppendLine($"        {HttpMethodName(UnmatchedModuleName)}({ElarionEndpointGroup});");

        sb.AppendLine($"        return {ElarionEndpointGroup};");
        sb.AppendLine("    }");
        sb.AppendLine();

        if (transport.HttpApis.Count > 0)
            AppendHttpApiMapping(sb, entries, transport, contributorsByModule);
        }

        // --- RegisterHandlers (generated [Operation] registration onto the neutral bus, gated) — only when handlers exist ---
        if (transport.HasHandlers) {
            sb.AppendLine(
                "    /// <summary>Registers all [Operation] operations for all enabled modules onto the shared handler dispatcher (the named bus).</summary>");
            sb.AppendLine(
                "    internal static global::Elarion.Abstractions.Dispatch.OperationDispatcher RegisterHandlers(");
            sb.AppendLine("        this global::Elarion.Abstractions.Dispatch.OperationDispatcher dispatcher,");
            sb.AppendLine("        global::Microsoft.Extensions.Configuration.IConfiguration configuration)");
            sb.AppendLine("    {");
            foreach (var entry in entries)
                if (ModuleHasHandlers(transport, entry.ModuleName))
                    EmitModuleCall(sb, entry, $"{HandlersMethodName(entry.ModuleName)}(dispatcher);");

            if (transport.UnmatchedRpc.Count > 0)
                sb.AppendLine($"        {HandlersMethodName(UnmatchedModuleName)}(dispatcher);");

            sb.AppendLine("        return dispatcher;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // --- GetMcpMetadata (generated MCP tool table, gated) — when the host references Elarion.JsonRpc, whose types
        // describe it ---
        if (describesMcp) {
            sb.AppendLine("    /// <summary>Collects MCP tool metadata for all enabled modules.</summary>");
            sb.AppendLine($"    internal static {McpMetadataEmission.Ns}.IRpcMcpMetadataSource GetMcpMetadata(");
            sb.AppendLine("        this global::Microsoft.Extensions.Configuration.IConfiguration configuration)");
            sb.AppendLine("    {");
            sb.AppendLine(
                $"        var methods = new global::System.Collections.Generic.List<{McpMetadataEmission.Ns}.RpcMcpMethodMetadata>();");
            foreach (var entry in entries)
                if (ModuleHasMcp(transport, entry.ModuleName))
                    EmitModuleCall(sb, entry, $"methods.AddRange({McpMetadataMethodName(entry.ModuleName)}());");

            if (McpMetadataEmission.AnyMcp(transport.UnmatchedRpc))
                sb.AppendLine($"        methods.AddRange({McpMetadataMethodName(UnmatchedModuleName)}());");

            sb.AppendLine($"        return new {McpMetadataEmission.Ns}.RpcMcpMetadataSource(methods, GetToolDeclarations());");
            sb.AppendLine("    }");
            sb.AppendLine();
            AppendToolDeclarations(sb, entries, transport);
        }

        // --- IsModuleEnabled ---
        sb.AppendLine(
            "    /// <summary>Returns whether a composed module is on: a module the host names as switchable unless configuration switches it off, every other composed module always; a name no composed module carries is off.</summary>");
        sb.AppendLine("    public static bool IsModuleEnabled(");
        sb.AppendLine("        this global::Microsoft.Extensions.Configuration.IConfiguration configuration,");
        sb.AppendLine("        string moduleName)");
        sb.AppendLine("    {");
        sb.AppendLine("        return moduleName switch");
        sb.AppendLine("        {");
        foreach (var entry in entries)
            if (entry.Switchable)
                sb.AppendLine(
                    $"            {SourceString(entry.ModuleName)} => {ModuleSwitchesFqn}.IsEnabled(configuration, {SourceString(entry.ModuleName)}),");
            else
                sb.AppendLine($"            {SourceString(entry.ModuleName)} => true,");

        sb.AppendLine("            _ => false,");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();

        AppendModuleSwitchTable(sb, composition);

        // --- GetRegisteredModuleNames ---
        sb.AppendLine("    /// <summary>Returns all discovered module names (for diagnostics).</summary>");
        sb.AppendLine("    public static string[] GetAllModuleNames()");
        sb.AppendLine("    {");
        if (entries.Count == 0) {
            sb.AppendLine("        return global::System.Array.Empty<string>();");
        }
        else {
            sb.Append("        return new string[] { ");
            for (var i = 0; i < entries.Count; i++) {
                if (i > 0) sb.Append(", ");
                sb.Append(SourceString(entries[i].ModuleName));
            }

            sb.AppendLine(" };");
        }

        sb.AppendLine("    }");

        // --- GetClientCapabilityManifest (ADR-0030) ---
        AppendClientCapabilityManifest(sb, entries);

        // --- Per-module transport methods (group hooks) ---
        if (mapsEndpoints)
            AppendHttpMethods(sb, entries, transport);
        AppendHandlersMethods(sb, entries, transport);
        if (describesMcp)
            AppendMcpMetadataMethods(sb, entries, transport);
        AppendResourceFilterMethods(sb, entries, transport);

        // --- The host's pipeline contributor (ADR-0146) ---
        HostPipelineEmission.AppendContributor(sb, hostPipeline);

        sb.AppendLine("}");

        return sb.ToString();
    }

    private const string OperationDispatcherFqn = "global::Elarion.Abstractions.Dispatch.OperationDispatcher";

    /// <summary>
    /// The rest of the composition entry (ADR-0152, ADR-0153): the kernel services of the host and every referenced
    /// assembly, never gated; the one handler dispatcher, built once; the session; the MCP metadata and the endpoint
    /// map when the host has them; the ports of every composed module, gated with it; and last the default
    /// registration of every referenced package, which reads what the modules above use.
    /// </summary>
    private static void AppendCompositionEntry(
        StringBuilder sb,
        ClassTarget target,
        Composition composition,
        TransportMaps transport,
        CompositionInputs inputs) {
        var ownServices = Generators.AssemblyServices.Fqn(target.Namespace ?? string.Empty);
        sb.AppendLine("        // The kernel services and resilience policies of every assembly (ADR-0152), never gated.");
        foreach (var services in inputs.References.AssemblyServices.Where(s => s != ownServices))
            sb.AppendLine($"        {services}.Register(services);");
        sb.AppendLine($"        {ownServices}.Register(services);");

        // The one handler dispatcher every transport adapts, with the framework's session operation (ADR-0031).
        var register = transport.HasHandlers ? $"RegisterHandlers(new {OperationDispatcherFqn}(), configuration)" : $"new {OperationDispatcherFqn}()";
        sb.AppendLine(
            $"        global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<{OperationDispatcherFqn}>(services, _ =>");
        sb.AppendLine(
            $"            global::Elarion.Session.ElarionSessionServiceCollectionExtensions.MapElarionSession({register}).Freeze());");
        sb.AppendLine(
            "        global::Elarion.Session.ElarionSessionServiceCollectionExtensions.AddElarionSession(services, GetClientCapabilityManifest(configuration));");
        if (inputs.Features.HasMcpMetadata)
            sb.AppendLine(
                $"        global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<{McpMetadataEmission.Ns}.IRpcMcpMetadataSource>(services, GetMcpMetadata(configuration));");
        if (inputs.Features.HasEndpointMap)
            sb.AppendLine(
                "        global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, new global::Elarion.AspNetCore.ElarionEndpointMap(MapElarionEndpoints));");
        // The declared HTTP APIs (ADR-0233), before the packages' defaults: the OpenAPI package adds a document for each.
        if (inputs.Features.HasEndpointMap && transport.HttpApis.Count > 0)
            sb.AppendLine(
                "        global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, new global::Elarion.AspNetCore.ElarionHttpApiMap(new string[] { "
                + string.Join(", ", transport.HttpApis.Select(SourceString)) + " }, MapElarionHttpApi));");

        // What every composed module uses (ADR-0306), switched off or not: the tables follow the build, and two nodes of one
        // database may be configured differently. A module compiled before the method existed recorded its uses above.
        foreach (var module in composition.Modules) {
            var sibling = module.TypeFqn + ModuleDefaultsEmitter.ClassSuffix;
            if (module.RecordsUses)
                sb.AppendLine($"        {sibling}.{ModuleDefaultsEmitter.RecordUsesMethod}(services, {SwitchedOff(module)});");
            if (composition.Parts.TryGetValue(module.ModuleName, out var parts))
                foreach (var part in parts.Where(part => composition.RecordingUses.Contains(part.RegistrarFqn)))
                    sb.AppendLine(
                        $"        {part.RegistrarFqn}.{ModuleDefaultsEmitter.RecordUsesMethod}(services, {SwitchedOff(module)});");
        }

        // The modules with an operation on the operation wire, so a web host maps /rpc only when an operation is on it.
        foreach (var module in composition.Modules)
            if (transport.RpcByModule.TryGetValue(module.ModuleName, out var methods)
                && methods.FirstOrDefault(static m => m.OnRpc) is { } method)
                sb.AppendLine($"        {CapabilityUseEmission.OfModule("Rpc", module.ModuleName, method.MethodName, switchedOff: SwitchedOff(module))}");
        if (transport.UnmatchedRpc.FirstOrDefault(static m => m.OnRpc) is { } unmatched)
            sb.AppendLine($"        {CapabilityUseEmission.OfModule("Rpc", UnmatchedModuleName, unmatched.MethodName, switchedOff: "false")}");

        // The ports of every composed module (ADR-0153), gated with the module: a switched-off module requires nothing.
        var modules = composition.Modules.ToDictionary(static m => m.ModuleName, StringComparer.Ordinal);
        foreach (var port in inputs.References.Ports.Concat(inputs.OwnPorts).Distinct()
                     .OrderBy(static p => p.Module, StringComparer.Ordinal)
                     .ThenBy(static p => p.TypeFqn, StringComparer.Ordinal)) {
            if (!modules.TryGetValue(port.Module, out var module))
                continue;

            var method = port.IsRequired ? "RequirePort" : "DeclareExtensionPoint";
            EmitModuleCall(sb, module,
                $"{CompositionFqn}.{method}(elarion, {SourceString(port.Module)}, typeof({port.TypeFqn}));");
        }

        AppendCompositionDescription(sb, composition, transport, inputs);

        // The packages' defaults, after everything they read (ADR-0152).
        foreach (var defaults in inputs.References.PackageDefaults)
            sb.AppendLine($"        {defaults}.Register(elarion);");
    }

    private const string DatabasePartFqn = "global::Elarion.Hosting.ElarionModuleDatabasePart";
    private const string ComposedAssemblyFqn = "global::Elarion.Hosting.ElarionComposedAssembly";
    private const string ComposedModuleFqn = "global::Elarion.Hosting.ElarionComposedModule";
    private const string AvailableModuleFqn = "global::Elarion.Hosting.ElarionAvailableModule";

    /// <summary>
    /// What the build knows of the composition, for the composition document (ADR-0163): the host's assembly and every
    /// composed module with its assemblies and versions, dependencies, switch, schema and ports. Not gated: the
    /// document lists a module that configuration switches off too.
    /// </summary>
    private static void AppendCompositionDescription(StringBuilder sb, Composition composition, TransportMaps transport,
        CompositionInputs inputs) {
        var assemblies = inputs.Assemblies;
        var ports = inputs.References.Ports.Concat(inputs.OwnPorts).Distinct().ToList();
        sb.AppendLine("        // What the build knows of the composition, for the composition document (ADR-0163), switched off or not.");
        sb.AppendLine("        global::Elarion.Hosting.ElarionComposition.Describe(elarion, new global::Elarion.Hosting.ElarionCompositionDescription");
        sb.AppendLine("        {");
        sb.AppendLine($"            Application = {ComposedAssembly(assemblies.Application)},");
        sb.AppendLine($"            Modules = new {ComposedModuleFqn}[]");
        sb.AppendLine("            {");
        foreach (var module in composition.Modules) {
            var declared = assemblies.Of(module.ModuleName, ComposedAssemblies.Role.Declares).FirstOrDefault()
                           ?? assemblies.Application;
            sb.AppendLine($"                new {ComposedModuleFqn}");
            sb.AppendLine("                {");
            sb.AppendLine($"                    Name = {SourceString(module.ModuleName)},");
            sb.AppendLine($"                    Assembly = {ComposedAssembly(declared)},");
            if (assemblies.Of(module.ModuleName, ComposedAssemblies.Role.Contracts).FirstOrDefault() is { } contracts)
                sb.AppendLine($"                    Contracts = {ComposedAssembly(contracts)},");
            var parts = assemblies.Of(module.ModuleName, ComposedAssemblies.Role.Part).ToList();
            if (parts.Count > 0)
                sb.AppendLine(
                    $"                    Parts = new {ComposedAssemblyFqn}[] {{ {string.Join(", ", parts.Select(p => ComposedPart(p, module)))} }},");
            if (composition.Dependencies.TryGetValue(module.ModuleName, out var dependencies) && dependencies.Count > 0)
                sb.AppendLine(
                    $"                    DependsOn = new string[] {{ {string.Join(", ", dependencies.Select(SourceString))} }},");
            if (module.Switchable)
                sb.AppendLine("                    IsSwitchable = true,");
            if (module.OptIn)
                sb.AppendLine("                    IsOptIn = true,");
            if (module.Schema is not null)
                sb.AppendLine($"                    Schema = {SourceString(module.Schema)},");
            if (module.Database is not null)
                sb.AppendLine($"                    Database = {AppModuleDiscovery.DatabaseKindExpression(module.Database)},");
            if (!module.DatabaseParts.IsEmpty)
                sb.AppendLine(
                    $"                    DatabaseParts = new {DatabasePartFqn}[] {{ {string.Join(", ", module.DatabaseParts.Select(DatabasePart))} }},");
            AppendNames(sb, "                    ", "Reads", composition.Reads.Reads, module.ModuleName);
            AppendNames(sb, "                    ", "OptionalReads", composition.Reads.OptionalReads, module.ModuleName);
            AppendNames(sb, "                    ", "ReadSurface", composition.Reads.Surfaces, module.ModuleName);
            AppendPortTypes(sb, "RequiredPorts", ports, module.ModuleName, true);
            AppendPortTypes(sb, "ExtensionPoints", ports, module.ModuleName, false);
            AppendOperations(sb, transport, module.ModuleName);
            sb.AppendLine("                },");
        }

        sb.AppendLine("            },");
        if (composition.Available.Count > 0) {
            sb.AppendLine($"            AvailableModules = new {AvailableModuleFqn}[]");
            sb.AppendLine("            {");
            foreach (var module in composition.Available)
                sb.AppendLine(
                    $"                new {AvailableModuleFqn} {{ Name = {SourceString(module.Module)}, Assembly = {ComposedAssembly(module.Assembly)} }},");
            sb.AppendLine("            },");
        }

        sb.AppendLine("        });");
    }

    private static void AppendNames(StringBuilder sb, string indent, string property,
        Dictionary<string, List<string>> names, string module) {
        if (names.TryGetValue(module, out var list) && list.Count > 0)
            sb.AppendLine($"{indent}{property} = new string[] {{ {string.Join(", ", list.Select(SourceString))} }},");
    }

    private static void AppendPortTypes(StringBuilder sb, string property, List<PortDiscovery.Port> ports,
        string module, bool required) {
        var types = ports
            .Where(port => port.IsRequired == required && string.Equals(port.Module, module, StringComparison.Ordinal))
            .Select(static port => port.TypeFqn)
            .OrderBy(static type => type, StringComparer.Ordinal)
            .ToList();
        if (types.Count > 0)
            sb.AppendLine(
                $"                    {property} = new global::System.Type[] {{ {string.Join(", ", types.Select(static t => $"typeof({t})"))} }},");
    }

    // The module's operations on the operation wire (ADR-0162): their names are their URLs, which a deployment's proxy
    // or rate limit names. Sorted and distinct by the bus's case-insensitive key; a duplicate is ELRPC003's to report.
    private static void AppendOperations(StringBuilder sb, TransportMaps transport, string module) {
        if (!transport.RpcByModule.TryGetValue(module, out var methods))
            return;

        var names = methods.Where(static m => m.OnRpc)
            .Select(static m => m.MethodName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToList();
        if (names.Count > 0)
            sb.AppendLine(
                $"                    Operations = new string[] {{ {string.Join(", ", names.Select(SourceString))} }},");
    }

    private static string ComposedAssembly(ComposedAssemblies.Assembly assembly) {
        return $"new {ComposedAssemblyFqn} {{ Name = {SourceString(assembly.Name)}, Version = {SourceString(assembly.Version)} }}";
    }

    // A part, with the database its module declares it for (ADR-0209), matched by assembly name.
    private static string ComposedPart(ComposedAssemblies.Assembly part, ModuleEntry module) {
        var declared = module.DatabaseParts.FirstOrDefault(p =>
            string.Equals(p.Assembly, part.Name, StringComparison.OrdinalIgnoreCase));
        if (declared is null)
            return ComposedAssembly(part);

        return $"new {ComposedAssemblyFqn} {{ Name = {SourceString(part.Name)}, Version = {SourceString(part.Version)}, "
               + $"Database = {AppModuleDiscovery.DatabaseKindExpression(declared.Database)} }}";
    }

    // A part the module declares for one database (ADR-0209).
    private static string DatabasePart(ElarionManifest.DatabasePart part) {
        return $"new {DatabasePartFqn} {{ Database = {AppModuleDiscovery.DatabaseKindExpression(part.Database)}, "
               + $"Assembly = {SourceString(part.Assembly)} }}";
    }

    // The expression that says whether configuration switches the module off.
    private static string SwitchedOff(ModuleEntry module) {
        return module.Switchable ? $"!IsModuleEnabled(configuration, {SourceString(module.ModuleName)})" : "false";
    }

    /// <summary>
    /// The host's entry point: <c>builder.AddElarion(elarion =&gt; …)</c> on any <c>IHostApplicationBuilder</c>. Emitted
    /// into <c>Microsoft.Extensions.Hosting</c>, so it is in scope wherever the builder is, and internal, so each host
    /// sees only its own.
    /// </summary>
    private static string BuildEntry(ClassTarget target) {
        var bootstrapper = target.Namespace is null
            ? $"global::{target.ClassName}"
            : $"global::{target.Namespace}.{target.ClassName}";
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.AppModuleDiscoveryGenerator (composition entry)");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Microsoft.Extensions.Hosting;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>The composition entry of this host (ADR-0152).</summary>");
        sb.AppendLine("internal static class ElarionHostApplicationBuilderExtensions");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Composes the host: the database and the options <paramref name=\"configure\"/> names, then every module, kernel");
        sb.AppendLine("    /// service and package default, then the framework's defaults, and a start check that refuses to start a host");
        sb.AppendLine("    /// with a gap. Call it once.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    /// <param name=\"builder\">The host's application builder.</param>");
        sb.AppendLine("    /// <param name=\"configure\">The host's choices, for example <c>elarion =&gt; elarion.UsePostgreSql(connectionString)</c>.</param>");
        sb.AppendLine("    /// <returns>The builder, for chaining.</returns>");
        sb.AppendLine("    public static TBuilder AddElarion<TBuilder>(");
        sb.AppendLine("        this TBuilder builder,");
        sb.AppendLine($"        global::System.Action<{ElarionBuilderFqn}>? configure = null)");
        sb.AppendLine("        where TBuilder : global::Microsoft.Extensions.Hosting.IHostApplicationBuilder");
        sb.AppendLine("    {");
        sb.AppendLine($"        {CompositionFqn}.Compose(builder, configure, {bootstrapper}.Compose, static (services, validate) =>");
        sb.AppendLine("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(");
        sb.AppendLine("                services,");
        sb.AppendLine("                new global::Microsoft.Extensions.DependencyInjection.ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));");
        sb.AppendLine("        return builder;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private const string MigrationStreamMetadataName = "Elarion.Migrations.MigrationStream";
    private const string MigrationStreamFqn = "global::Elarion.Migrations.MigrationStream";
    private const string MigrationStreamScopeFqn = "global::Elarion.Migrations.MigrationStreamScope";

    /// <summary>
    /// Registers the migration stream of every composed module that declares its schema (ADR-0143), outside the
    /// module switches: a switched-off module's steps still run and its tables stay. A stream's scopes are the
    /// module's own assembly under its namespace and each of its parts as a whole (ADR-0140's membership); it depends
    /// on the streams of the modules it depends on or reads (ADR-0171), directly or through modules without a stream,
    /// and carries the module's read surface. Emitted only when the host references Elarion.Sql.
    /// </summary>
    private static void AppendMigrationStreams(StringBuilder sb, Composition composition) {
        if (!composition.HasMigrationStreams)
            return;

        var streams = composition.Modules.Where(static m => m.Schema is not null).ToList();
        if (streams.Count == 0)
            return;

        var withStream = new HashSet<string>(streams.Select(static m => m.ModuleName), StringComparer.Ordinal);
        sb.AppendLine("        // The migration streams of the modules that own a schema (ADR-0143), switched off or not.");
        foreach (var module in streams) {
            sb.AppendLine(
                $"        global::Microsoft.Extensions.DependencyInjection.MigrationServiceCollectionExtensions.AddElarionMigrationStream(services, new {MigrationStreamFqn}");
            sb.AppendLine("            {");
            sb.AppendLine($"                Name = {SourceString(module.ModuleName)},");
            sb.AppendLine($"                Schema = {SourceString(module.Schema!)},");
            var dependsOn = StreamDependencies(module.ModuleName, composition.Order, withStream);
            if (dependsOn.Count > 0)
                sb.AppendLine(
                    $"                DependsOn = new string[] {{ {string.Join(", ", dependsOn.Select(SourceString))} }},");
            AppendNames(sb, "                ", "ReadSurface", composition.Reads.Surfaces, module.ModuleName);
            sb.AppendLine($"                Scopes = new {MigrationStreamScopeFqn}[]");
            sb.AppendLine("                {");
            var ns = module.Namespace.Length == 0 ? "null" : SourceString(module.Namespace);
            sb.AppendLine($"                    new {MigrationStreamScopeFqn}(typeof({module.TypeFqn}).Assembly, {ns}),");
            if (composition.Parts.TryGetValue(module.ModuleName, out var parts))
                foreach (var part in parts)
                    sb.AppendLine($"                    new {MigrationStreamScopeFqn}(typeof({part.RegistrarFqn}).Assembly, null),");
            sb.AppendLine("                },");
            sb.AppendLine("            });");
        }
    }

    // The modules with a stream that a module depends on, directly or through modules without one, sorted.
    private static List<string> StreamDependencies(
        string module,
        Dictionary<string, List<string>> dependencies,
        HashSet<string> withStream) {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal) { module };
        var pending = new Stack<string>();
        pending.Push(module);
        while (pending.Count > 0) {
            if (!dependencies.TryGetValue(pending.Pop(), out var direct))
                continue;

            foreach (var dependency in direct) {
                if (!visited.Add(dependency))
                    continue;

                if (withStream.Contains(dependency))
                    found.Add(dependency);
                else
                    pending.Push(dependency);
            }
        }

        return found.ToList();
    }

    private const string ModuleSwitchesFqn = "global::Elarion.Modules.ModuleSwitches";
    private const string ModuleSwitchFqn = "global::Elarion.Modules.ModuleSwitch";
    private const string ModuleSwitchTableName = "__elarionModuleSwitches";

    /// <summary>
    /// Emits the table <c>ModuleSwitches.EnsureStartable</c> checks configuration against: every composed module, whether
    /// the host names it as switchable, and the modules it depends on (ADR-0140).
    /// </summary>
    private static void AppendModuleSwitchTable(StringBuilder sb, Composition composition) {
        sb.AppendLine($"    private static readonly {ModuleSwitchFqn}[] {ModuleSwitchTableName} = new {ModuleSwitchFqn}[]");
        sb.AppendLine("    {");
        foreach (var entry in composition.Modules) {
            sb.Append($"        new {ModuleSwitchFqn} {{ Name = {SourceString(entry.ModuleName)}");
            if (entry.Switchable)
                sb.Append(", IsSwitchable = true");
            if (composition.Dependencies.TryGetValue(entry.ModuleName, out var dependencies) && dependencies.Count > 0)
                sb.Append($", DependsOn = new string[] {{ {string.Join(", ", dependencies.Select(SourceString))} }}");
            sb.AppendLine(" },");
        }

        sb.AppendLine("    };");
        sb.AppendLine();
    }

    /// <summary>
    /// Emits the deployment-resolved client-capability manifest the session bootstrap handler consumes: every module
    /// with its <c>IsModuleEnabled</c> state. The client-visible flags are not part of it: they come from the runtime
    /// feature-flag catalog (ADR-0079). The composition entry registers the session with it.
    /// </summary>
    private static void AppendClientCapabilityManifest(StringBuilder sb, List<ModuleEntry> entries) {
        const string ManifestFqn = "global::Elarion.Abstractions.Modules.ClientCapabilityManifest";
        const string ModuleManifestFqn = "global::Elarion.Abstractions.Modules.ClientModuleManifest";

        sb.AppendLine();
        sb.AppendLine(
            "    /// <summary>Builds the deployment-resolved client-capability manifest (the module map) the session bootstrap projects.</summary>");
        sb.AppendLine($"    internal static {ManifestFqn} GetClientCapabilityManifest(");
        sb.AppendLine("        this global::Microsoft.Extensions.Configuration.IConfiguration configuration)");
        sb.AppendLine("    {");
        sb.AppendLine($"        return new {ManifestFqn}");
        sb.AppendLine("        {");
        sb.AppendLine($"            Modules = new {ModuleManifestFqn}[]");
        sb.AppendLine("            {");
        foreach (var entry in entries) {
            sb.AppendLine(
                $"                new {ModuleManifestFqn} {{ Name = {SourceString(entry.ModuleName)}, "
                + $"Enabled = IsModuleEnabled(configuration, {SourceString(entry.ModuleName)}) }},");
        }

        sb.AppendLine("            },");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
    }

    private static void AppendResourceFilterMethods(StringBuilder sb, List<ModuleEntry> entries,
        TransportMaps transport) {
        foreach (var entry in entries)
            if (transport.ResourceFiltersByModule.TryGetValue(entry.ModuleName, out var filters) && filters.Count > 0)
                AppendResourceFilterMethod(sb, entry.ModuleName, filters);

        if (transport.UnmatchedResourceFilters.Count > 0)
            AppendResourceFilterMethod(sb, UnmatchedModuleName, transport.UnmatchedResourceFilters);
    }

    private static void AppendResourceFilterMethod(
        StringBuilder sb, string moduleName, IReadOnlyList<ElarionManifest.ResourceFilter> filters) {
        sb.AppendLine();
        sb.AppendLine(
            $"    /// <summary>Registers the resource filters of the '{moduleName}' module: as IQueryAuthorizer&lt;T&gt;, or as the point check of a SQL record.</summary>");
        sb.AppendLine(
            $"    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection {ResourceFiltersMethodName(moduleName)}(");
        sb.AppendLine("        this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        sb.AppendLine("    {");
        foreach (var filter in filters) {
            if (filter.RegistrarFqn is { } registrar) {
                // A non-public filter of a referenced assembly: its assembly's public registrar does the same TryAdd.
                sb.AppendLine($"        {registrar}.Register(services);");
                continue;
            }

            sb.AppendLine($"        {ResourceFilterDiscovery.Registration(filter)}");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
    }

    private static void AppendHttpMethods(StringBuilder sb, List<ModuleEntry> entries, TransportMaps transport) {
        foreach (var entry in entries) {
            if (!transport.HttpByModule.TryGetValue(entry.ModuleName, out var endpoints))
                continue;

            AppendHttpMethod(sb, entry.ModuleName, endpoints);
        }

        if (transport.UnmatchedHttp.Count > 0)
            AppendHttpMethod(sb, UnmatchedModuleName, transport.UnmatchedHttp);
    }

    private static void AppendHttpMethod(StringBuilder sb, string moduleName,
        IReadOnlyList<HttpEndpointEmission.Model> endpoints) {
        // Tag each operation with its owning module so OpenAPI groups them; unmatched endpoints carry no tag.
        var moduleTag = moduleName == UnmatchedModuleName ? null : moduleName;
        var ownRoutes = endpoints.Where(static endpoint => endpoint.HttpApi is null).ToList();
        if (ownRoutes.Count > 0) {
            sb.AppendLine();
            sb.AppendLine(
                $"    /// <summary>Maps the [HttpEndpoint] handlers in the '{moduleName}' module that belong to no HTTP API onto <paramref name=\"app\"/>.</summary>");
            sb.AppendLine(
                $"    public static global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder {HttpMethodName(moduleName)}(");
            sb.AppendLine("        this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)");
            sb.AppendLine("    {");
            for (var i = 0; i < ownRoutes.Count; i++)
                HttpEndpointEmission.AppendRegistration(sb, ownRoutes[i], "        ", "app", moduleTag, i);
            sb.AppendLine("        return app;");
            sb.AppendLine("    }");
        }

        // The routes of the module's HTTP APIs (ADR-0233), one block per HTTP API, for MapElarionHttpApi.
        var apiRoutes = endpoints.Where(static endpoint => endpoint.HttpApi is not null)
            .GroupBy(static endpoint => endpoint.HttpApi!, StringComparer.Ordinal)
            .OrderBy(static api => api.Key, StringComparer.Ordinal)
            .ToList();
        if (apiRoutes.Count > 0) {
            sb.AppendLine();
            sb.AppendLine(
                $"    /// <summary>Maps the [HttpEndpoint] handlers in the '{moduleName}' module that belong to the HTTP API <paramref name=\"api\"/> onto <paramref name=\"app\"/>.</summary>");
            sb.AppendLine(
                $"    internal static void {HttpApiMethodName(moduleName)}(global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app, string api)");
            sb.AppendLine("    {");
            var index = 0;
            foreach (var api in apiRoutes) {
                sb.AppendLine($"        if (api == {SourceString(api.Key)})");
                sb.AppendLine("        {");
                foreach (var endpoint in api)
                    HttpEndpointEmission.AppendRegistration(sb, endpoint, "            ", "app", moduleTag, index++);
                sb.AppendLine("        }");
            }

            sb.AppendLine("    }");
        }

        // The never-invoked OpenAPI shape methods the registrations above attach as MethodInfo metadata.
        foreach (var endpoint in endpoints)
            HttpEndpointEmission.AppendApiShapeMethod(sb, endpoint);
    }

    /// <summary>
    /// Emits <c>MapElarionHttpApi</c> (ADR-0233): for the HTTP API it is given, each module's routes in it, inside the
    /// module's switch, onto the group its <c>ConfigureEndpointGroup</c> hooks return for the HTTP API's group, and the
    /// routes of no module.
    /// </summary>
    private static void AppendHttpApiMapping(
        StringBuilder sb,
        List<ModuleEntry> entries,
        TransportMaps transport,
        Dictionary<string, List<ModuleEndpointsEntry>> contributorsByModule) {
        sb.AppendLine("    /// <summary>Maps the routes of the HTTP API <paramref name=\"api\"/> of every enabled module into <paramref name=\"endpoints\"/>, the group the host maps it under.</summary>");
        sb.AppendLine("    internal static void MapElarionHttpApi(");
        sb.AppendLine("        global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints,");
        sb.AppendLine("        global::Microsoft.Extensions.Configuration.IConfiguration configuration,");
        sb.AppendLine("        string api)");
        sb.AppendLine("    {");
        foreach (var entry in entries) {
            if (!transport.HttpByModule.TryGetValue(entry.ModuleName, out var endpoints))
                continue;

            var apis = endpoints.Select(static endpoint => endpoint.HttpApi).OfType<string>()
                .Distinct(StringComparer.Ordinal).OrderBy(static api => api, StringComparer.Ordinal).ToList();
            if (apis.Count == 0)
                continue;

            var groupHooks = new List<string>();
            if (entry.HasConfigureEndpointGroup)
                groupHooks.Add(entry.TypeFqn);
            if (contributorsByModule.TryGetValue(entry.ModuleName, out var contributors))
                foreach (var contributor in contributors)
                    if (contributor.HasConfigureEndpointGroup)
                        groupHooks.Add(contributor.TypeFqn);

            var condition = string.Join(" || ", apis.Select(static api => $"api == {SourceString(api)}"));
            if (entry.Switchable)
                condition = $"({condition}) && IsModuleEnabled(configuration, {SourceString(entry.ModuleName)})";
            sb.AppendLine($"        if ({condition})");
            sb.AppendLine("        {");
            var target = "endpoints";
            if (groupHooks.Count > 0) {
                target = $"{ModuleMethodNamePart(entry.ModuleName)}Endpoints";
                sb.AppendLine($"            var {target} = {groupHooks[0]}.ConfigureEndpointGroup(endpoints);");
                for (var i = 1; i < groupHooks.Count; i++)
                    sb.AppendLine($"            {target} = {groupHooks[i]}.ConfigureEndpointGroup({target});");
            }

            sb.AppendLine($"            {HttpApiMethodName(entry.ModuleName)}({target}, api);");
            sb.AppendLine("        }");
        }

        if (transport.UnmatchedHttp.Any(static endpoint => endpoint.HttpApi is not null))
            sb.AppendLine($"        {HttpApiMethodName(UnmatchedModuleName)}(endpoints, api);");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static void AppendHandlersMethods(StringBuilder sb, List<ModuleEntry> entries, TransportMaps transport) {
        foreach (var entry in entries)
            if (ModuleHasHandlers(transport, entry.ModuleName))
                AppendHandlersMethod(sb, entry.ModuleName, transport.RpcByModule[entry.ModuleName]);

        if (transport.UnmatchedRpc.Count > 0)
            AppendHandlersMethod(sb, UnmatchedModuleName, transport.UnmatchedRpc);
    }

    private static void AppendHandlersMethod(StringBuilder sb, string moduleName,
        IReadOnlyList<RpcMethodEmission.Model> methods) {
        sb.AppendLine();
        sb.AppendLine(
            $"    /// <summary>Registers the [Operation] operations in the '{moduleName}' module onto <paramref name=\"dispatcher\"/> (with each operation's transport flags).</summary>");
        sb.AppendLine(
            $"    public static global::Elarion.Abstractions.Dispatch.OperationDispatcher {HandlersMethodName(moduleName)}(");
        sb.AppendLine("        this global::Elarion.Abstractions.Dispatch.OperationDispatcher dispatcher)");
        sb.AppendLine("    {");
        foreach (var method in methods)
            RpcMethodEmission.AppendMapHandler(
                sb, method, "        ", "dispatcher", moduleName == UnmatchedModuleName ? null : moduleName);

        sb.AppendLine("        return dispatcher;");
        sb.AppendLine("    }");
    }

    // Every composed module and every operation, switched off by configuration or not, so configuration never breaks a
    // tool selection and a misspelled name never passes for a module that is off (ADR-0234).
    private static void AppendToolDeclarations(StringBuilder sb, List<ModuleEntry> entries, TransportMaps transport) {
        sb.AppendLine("    /// <summary>Returns every module and operation the composition declares, for checking a tool selection.</summary>");
        sb.AppendLine($"    internal static {McpMetadataEmission.Ns}.ToolDeclarations GetToolDeclarations()");
        sb.AppendLine("    {");
        sb.AppendLine($"        return new {McpMetadataEmission.Ns}.ToolDeclarations");
        sb.AppendLine("        {");
        sb.AppendLine("            Modules = new string[]");
        sb.AppendLine("            {");
        foreach (var entry in entries)
            sb.AppendLine($"                {SymbolDisplay.FormatLiteral(entry.ModuleName, true)},");
        sb.AppendLine("            },");
        sb.AppendLine($"            Operations = new {McpMetadataEmission.Ns}.DeclaredOperation[]");
        sb.AppendLine("            {");
        foreach (var entry in entries)
            if (transport.RpcByModule.TryGetValue(entry.ModuleName, out var methods))
                McpMetadataEmission.AppendDeclarations(sb, methods, "                ", entry.ModuleName);
        McpMetadataEmission.AppendDeclarations(sb, transport.UnmatchedRpc, "                ", null);
        sb.AppendLine("            },");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static void AppendMcpMetadataMethods(StringBuilder sb, List<ModuleEntry> entries, TransportMaps transport) {
        foreach (var entry in entries)
            if (ModuleHasMcp(transport, entry.ModuleName))
                AppendMcpMetadataMethod(sb, entry.ModuleName, transport.RpcByModule[entry.ModuleName]);

        if (McpMetadataEmission.AnyMcp(transport.UnmatchedRpc))
            AppendMcpMetadataMethod(sb, UnmatchedModuleName, transport.UnmatchedRpc);
    }

    private static void AppendMcpMetadataMethod(StringBuilder sb, string moduleName,
        IReadOnlyList<RpcMethodEmission.Model> methods) {
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>Returns the MCP tool metadata for the '{moduleName}' module.</summary>");
        sb.AppendLine(
            $"    public static {McpMetadataEmission.Ns}.RpcMcpMethodMetadata[] {McpMetadataMethodName(moduleName)}()");
        sb.AppendLine("    {");
        sb.AppendLine($"        return new {McpMetadataEmission.Ns}.RpcMcpMethodMetadata[]");
        sb.AppendLine("        {");
        McpMetadataEmission.AppendElements(sb, methods, "            ", moduleName == UnmatchedModuleName ? null : moduleName);
        sb.AppendLine("        };");
        sb.AppendLine("    }");
    }

    private static bool ModuleHasHandlers(TransportMaps transport, string moduleName) {
        return transport.RpcByModule.TryGetValue(moduleName, out var methods) && methods.Count > 0;
    }

    private static bool ModuleHasMcp(TransportMaps transport, string moduleName) {
        return transport.RpcByModule.TryGetValue(moduleName, out var methods) && McpMetadataEmission.AnyMcp(methods);
    }

    // The local holding MapElarionEndpoints' returned route group; every module mapping targets it.
    private const string ElarionEndpointGroup = "__elarionEndpoints";

    private static string HttpMethodName(string moduleName) {
        return $"Map{ModuleMethodNamePart(moduleName)}Http";
    }

    private static string HttpApiMethodName(string moduleName) {
        return $"Map{ModuleMethodNamePart(moduleName)}HttpApi";
    }

    private static string HandlersMethodName(string moduleName) {
        return $"Add{ModuleMethodNamePart(moduleName)}Handlers";
    }

    private static string McpMetadataMethodName(string moduleName) {
        return $"Get{ModuleMethodNamePart(moduleName)}McpMetadata";
    }

    private static string ResourceFiltersMethodName(string moduleName) {
        return $"Add{ModuleMethodNamePart(moduleName)}ResourceFilters";
    }

    private static string ModuleMethodNamePart(string moduleName) {
        var sb = new StringBuilder(moduleName.Length);
        var changed = moduleName.Length == 0;
        foreach (var ch in moduleName)
            if (SyntaxFacts.IsIdentifierPartCharacter(ch)) {
                sb.Append(ch);
            }
            else {
                sb.Append('_');
                changed = true;
            }

        if (!changed)
            return moduleName;

        return $"{sb}_{StableHash(moduleName)}";
    }

    private static string StableHash(string value) {
        var hash = 2166136261u;
        foreach (var ch in value) {
            hash ^= ch;
            hash *= 16777619u;
        }

        return hash.ToString("X8");
    }

    private static void EmitModuleCall(StringBuilder sb, ModuleEntry entry, string statement) {
        if (!entry.Switchable) {
            sb.AppendLine($"        {statement}");
            return;
        }

        sb.AppendLine(
            $"        if (IsModuleEnabled(configuration, {SourceString(entry.ModuleName)}))");
        sb.AppendLine($"            {statement}");
    }

    /// <summary>
    /// Emits a module's endpoint mapping (its optional <c>MapEndpoints</c> hook, its <c>[ModuleEndpoints]</c>
    /// contributors' hooks, and its generated <c>[HttpEndpoint]</c> routes) inside the module's feature gate.
    /// When the module or a contributor declares a <c>ConfigureEndpointGroup</c> hook, everything is mapped onto
    /// the builder the hook chain returns (module's hook first, then contributors in type-name order), so the
    /// module owns its own route group/policy/conventions; otherwise they map onto the root <c>endpoints</c>
    /// builder.
    /// </summary>
    private static void EmitModuleEndpointMapping(
        StringBuilder sb,
        ModuleEntry entry,
        bool hasHttp,
        IReadOnlyList<ModuleEndpointsEntry> contributors) {
        if (!entry.HasMapEndpoints && !hasHttp && contributors.Count == 0)
            return;

        // The group hooks are only meaningful when the module actually maps something.
        var groupHooks = new List<string>();
        if (entry.HasConfigureEndpointGroup)
            groupHooks.Add(entry.TypeFqn);
        foreach (var contributor in contributors)
            if (contributor.HasConfigureEndpointGroup)
                groupHooks.Add(contributor.TypeFqn);

        var useGroup = groupHooks.Count > 0;
        var target = ElarionEndpointGroup;
        var statements = new List<string>();
        if (useGroup) {
            target = $"{ModuleMethodNamePart(entry.ModuleName)}Endpoints";
            statements.Add($"var {target} = {groupHooks[0]}.ConfigureEndpointGroup({ElarionEndpointGroup});");
            for (var i = 1; i < groupHooks.Count; i++)
                statements.Add($"{target} = {groupHooks[i]}.ConfigureEndpointGroup({target});");
        }

        if (entry.HasMapEndpoints)
            statements.Add($"{entry.TypeFqn}.MapEndpoints({target});");
        foreach (var contributor in contributors)
            if (contributor.HasMapEndpoints)
                statements.Add($"{contributor.TypeFqn}.MapEndpoints({target});");

        if (hasHttp)
            statements.Add($"{HttpMethodName(entry.ModuleName)}({target});");

        if (!entry.Switchable) {
            // An always-on module with a group hook needs a block to scope the local; otherwise emit flat.
            if (useGroup) {
                sb.AppendLine("        {");
                foreach (var statement in statements)
                    sb.AppendLine($"            {statement}");
                sb.AppendLine("        }");
            }
            else {
                foreach (var statement in statements)
                    sb.AppendLine($"        {statement}");
            }

            return;
        }

        sb.AppendLine($"        if (IsModuleEnabled(configuration, {SourceString(entry.ModuleName)}))");
        sb.AppendLine("        {");
        foreach (var statement in statements)
            sb.AppendLine($"            {statement}");
        sb.AppendLine("        }");
    }

    // Compiler-grade string-literal escaping (quotes, backslashes, control characters) — the hand-rolled
    // two-character escape produced uncompilable output for e.g. a newline in a module name.
    private static string SourceString(string value) {
        return SymbolDisplay.FormatLiteral(value, true);
    }
}
