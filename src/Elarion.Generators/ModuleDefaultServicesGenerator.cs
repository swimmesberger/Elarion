using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Emits the per-module <c>ConfigureDefaultServices</c> aggregation skeleton for every <c>[AppModule]</c> type.
/// <para>
/// For each module it emits a sibling <c>{ModuleType}ElarionModuleServices</c> partial class with a single
/// <c>ConfigureDefaultServices(IServiceCollection)</c> method that invokes one <c>static partial void</c> hook per
/// category (handlers, services, validators, jobs, node timers, event consumers, …). The category generators
/// implement the hooks via filler partials; unimplemented hooks elide to no-ops, so a module that uses only some
/// categories costs nothing for the rest.
/// </para>
/// <para>
/// The skeleton is emitted unconditionally for every <c>[AppModule]</c> (matching the unconditional module manifest),
/// so the host bootstrapper can always call <c>ConfigureDefaultServices</c> gated per module. See
/// <see cref="ModuleDefaultsEmitter"/> for the shared naming and filler contract.
/// </para>
/// <para>
/// This generator also fills the <c>AddJsonTypeInfoResolver</c> hook itself: it contributes every
/// <c>JsonSerializerContext</c> the module owns (<see cref="JsonContextDiscovery"/>, ADR-0149) to the canonical JSON
/// options. That makes module composition self-contained: any container that calls a module's
/// <c>ConfigureDefaultServices</c> gets its JSON metadata, without the host-assembly <c>ElarionBootstrapper</c> — the
/// composition a test host cannot reference.
/// </para>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ModuleDefaultServicesGenerator : IIncrementalGenerator {
    private const string AppModuleAttributeMetadataName = "Elarion.Abstractions.Modules.AppModuleAttribute";

    private const string JsonExtensionsFqn =
        "global::Microsoft.Extensions.DependencyInjection.ElarionJsonServiceCollectionExtensions";

    private static class TrackingNames {
        public const string Modules = "ModuleDefaultsModules";
        public const string Part = "ModuleDefaultsPart";
        public const string JsonContexts = "ModuleDefaultsJsonContexts";
        public const string JsonFillers = "ModuleDefaultsJsonFillers";
        public const string JsonMetadata = "ModuleDefaultsJsonMetadata";
        public const string JobStates = "ModuleDefaultsJobStates";
    }

    /// <param name="Namespace">The module type's namespace, or empty for the global namespace.</param>
    /// <param name="TypeName">The module's simple type name (the sibling class name is derived from it).</param>
    private sealed record ModuleTarget(string Namespace, string TypeName);

    /// <summary>The JSON contexts one module (or the module part) contributes, sorted by name, and the metadata class
    /// Elarion generated for it, if any.</summary>
    private sealed record JsonFiller(
        string Namespace,
        string TypeName,
        EquatableArray<string> ContextFqns,
        string? MetadataFqn,
        EquatableArray<string> SharedContextFqns);

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var modules = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AppModuleAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CreateTarget(ctx))
            .Where(static module => module is not null)
            .Select(static (module, _) => module!)
            .WithTrackingName(TrackingNames.Modules);

        context.RegisterSourceOutput(modules, static (spc, module) => EmitSkeleton(spc, module));

        // A module part (ADR-0140) has no module type: its registrations hang off a generated type named after the
        // module, in the assembly's root namespace, which the part's manifest entry names for the host bootstrapper.
        var part = ModuleProviders.ModulePart(context)
            .Select(static (module, _) => module is null ? null : new ModuleTarget(module.Namespace, module.TypeName))
            .WithTrackingName(TrackingNames.Part);

        context.RegisterSourceOutput(part, static (spc, module) => {
            if (module is not null)
                EmitSkeleton(spc, module);
        });

        // The module's JSON contexts (ADR-0149): every context class System.Text.Json gives a Default instance, matched
        // to its module by the membership rule. A context under no module is the host's to contribute.
        var contexts = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                JsonContextDiscovery.JsonSerializableAttribute,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => JsonContextDiscovery.Create(ctx.TargetSymbol))
            .Where(static found => found is not null)
            .Select(static (found, _) => found!)
            .Collect()
            .WithTrackingName(TrackingNames.JsonContexts);

        var moduleList = ModuleProviders.CollectModules(context);

        // The metadata Elarion writes itself (ADR-0149, stage two): every contract type of a module whose shape
        // JsonMetadataPlanner describes. Planned from the whole compilation, because a root's closure reaches types
        // declared anywhere; the output is the generated text, so an edit that changes no contract type changes
        // nothing downstream.
        //
        // An assembly that asks for shared metadata ([assembly: SharedJsonMetadata], ADR-0180) also gets one class for
        // its shared-kernel types, which the modules of this and every referencing assembly leave out of their own.
        //
        // A job's saved state (spec 0082) is stored as JSON too, and its type is named only where a method body calls
        // IJobContext.SaveAsync<T> or LoadAsync<T>: those calls are found by their syntax, and the types they name are
        // roots of the module the call is written in. Sorted and without repeats, so moving a call changes nothing.
        var jobStates = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => JobStateDiscovery.IsCandidate(node),
                static (ctx, ct) => JobStateDiscovery.Read(ctx, ct))
            .Where(static use => use is not null)
            .Select(static (use, _) => use!)
            .Collect()
            .Select(static (uses, _) => uses.Distinct()
                .OrderBy(static use => use.Namespace, StringComparer.Ordinal)
                .ThenBy(static use => use.TypeId, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName(TrackingNames.JobStates);

        var metadata = moduleList
            .Combine(ModuleProviders.RootNamespace(context))
            .Combine(jobStates)
            .Combine(context.CompilationProvider)
            .Select(static (pair, _) => JsonMetadataEmitter.Build(
                pair.Right, pair.Left.Left.Left, pair.Left.Left.Right, pair.Left.Right))
            .WithTrackingName(TrackingNames.JsonMetadata);

        context.RegisterSourceOutput(metadata, static (spc, plan) => {
            foreach (var item in plan.Modules)
                if (item.Source is not null)
                    spc.AddSource(
                        ModuleDefaultsEmitter.HintName(item.Namespace, item.TypeName, "JsonMetadata"),
                        SourceText.From(item.Source, Encoding.UTF8));

            if (plan.Shared is { } shared)
                spc.AddSource(
                    HintNames.Sanitize(
                        (shared.Namespace.Length == 0 ? string.Empty : shared.Namespace + ".")
                        + JsonMetadataEmitter.SharedClassName) + ".g.cs",
                    SourceText.From(shared.Source, Encoding.UTF8));
        });

        var fillers = moduleList
            .Combine(contexts)
            .Combine(metadata)
            .Select(static (pair, _) => AssignContexts(pair.Left.Left, pair.Left.Right, pair.Right))
            .WithTrackingName(TrackingNames.JsonFillers);

        context.RegisterSourceOutput(fillers, static (spc, items) => {
            foreach (var filler in items)
                EmitJsonFiller(spc, filler);
        });
    }

    private static ModuleTarget? CreateTarget(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
            return null;

        return new ModuleTarget(JsonContextDiscovery.NamespaceOf(type), type.Name);
    }

    private static EquatableArray<JsonFiller> AssignContexts(
        EquatableArray<ModuleScanner.Module> modules,
        System.Collections.Immutable.ImmutableArray<JsonContextDiscovery.Context> contexts,
        JsonMetadataEmitter.Plan plan) {
        var metadata = plan.Modules;
        if (modules.Count == 0 || contexts.IsDefaultOrEmpty && metadata.Count == 0)
            return EquatableArray<JsonFiller>.Empty;

        var generated = new Dictionary<string, JsonMetadataEmitter.Output>(StringComparer.Ordinal);
        foreach (var item in metadata)
            generated[item.ModuleName] = item;

        var byModule = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var moduleList = modules.ToList();
        foreach (var found in contexts.IsDefault
                     ? System.Collections.Immutable.ImmutableArray<JsonContextDiscovery.Context>.Empty
                     : contexts) {
            // A partial context declared in several files is reported once per declaration; the set collapses them.
            if (ModuleScanner.FindBest(found.Namespace, moduleList) is not { } owner)
                continue;

            if (!byModule.TryGetValue(owner.Name, out var set)) {
                set = new SortedSet<string>(StringComparer.Ordinal);
                byModule[owner.Name] = set;
            }

            set.Add(found.TypeFqn);
        }

        var result = new List<JsonFiller>();
        foreach (var module in moduleList) {
            var hasContexts = byModule.TryGetValue(module.Name, out var set);
            var hasMetadata = generated.TryGetValue(module.Name, out var output);
            if (hasContexts || hasMetadata)
                result.Add(new JsonFiller(
                    module.Namespace,
                    module.TypeName,
                    hasContexts ? set!.ToEquatableArray() : EquatableArray<string>.Empty,
                    output?.ClassFqn,
                    output?.SharedContexts ?? EquatableArray<string>.Empty));
        }

        return result.ToEquatableArray();
    }

    private static void EmitJsonFiller(SourceProductionContext spc, JsonFiller filler) {
        // The same resolver instance composes into the chain once, so a module contributed twice (its own
        // registration and a test host's) leaves the chain unchanged. The hand-written contexts come first: a type
        // one of them lists keeps the metadata its author wrote for it.
        var body = new StringBuilder();
        body.Append(JsonExtensionsFqn).AppendLine(".ConfigureElarionJson(services, static o =>");
        body.AppendLine("        {");
        foreach (var fqn in filler.ContextFqns)
            body.Append("            o.TypeInfoResolvers.Add(").Append(fqn).AppendLine(".Default);");
        if (filler.MetadataFqn is not null)
            body.Append("            o.TypeInfoResolvers.Add(").Append(filler.MetadataFqn).AppendLine(".Default);");

        // A shared context (ADR-0180) describes types the module's metadata leaves out. Every module that reaches one
        // contributes it, so a host that composes one module alone still resolves them; it is listed once.
        foreach (var fqn in filler.SharedContextFqns) {
            body.Append("            if (!o.TypeInfoResolvers.Contains(").Append(fqn).AppendLine(".Default))");
            body.Append("                o.TypeInfoResolvers.Add(").Append(fqn).AppendLine(".Default);");
        }

        body.Append("        });");

        ModuleDefaultsEmitter.EmitFiller(
            spc,
            filler.Namespace,
            filler.TypeName,
            ModuleDefaultsEmitter.AddJsonTypeInfoResolverMethod,
            "JsonTypeInfoResolver",
            body.ToString());
    }

    private static void EmitSkeleton(SourceProductionContext spc, ModuleTarget module) {
        var className = ModuleDefaultsEmitter.SiblingClassName(module.TypeName);
        var services = ModuleDefaultsEmitter.ServiceCollectionFqn;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ModuleDefaultServicesGenerator");
        sb.AppendLine("// Do not edit this file manually.");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        if (module.Namespace.Length > 0) {
            sb.AppendLine($"namespace {module.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine("/// <summary>Generated aggregation of the module's default service registrations.</summary>");
        sb.AppendLine($"public static partial class {className}");
        sb.AppendLine("{");
        sb.AppendLine(
            "    /// <summary>Registers all generated default services for this module (handlers, stream handlers, services, validators, jobs, node timers, event consumers) and contributes the module's JSON contexts.</summary>");
        sb.AppendLine($"    public static {services} ConfigureDefaultServices({services} services)");
        sb.AppendLine("    {");
        foreach (var method in ModuleDefaultsEmitter.PartialMethods)
            sb.AppendLine($"        {method}(services);");
        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine();
        foreach (var method in ModuleDefaultsEmitter.PartialMethods)
            sb.AppendLine($"    static partial void {method}({services} services);");
        sb.AppendLine();
        sb.AppendLine(
            "    /// <summary>Records what the module uses (ADR-0306), so that the composition entry registers what it needs. The host calls it for every composed module, switched off or not.</summary>");
        sb.AppendLine(
            $"    public static void {ModuleDefaultsEmitter.RecordUsesMethod}({services} services, bool {CapabilityUseEmission.SwitchedOffParameter})");
        sb.AppendLine("    {");
        foreach (var method in ModuleDefaultsEmitter.UseMethods)
            sb.AppendLine($"        {method}(services, {CapabilityUseEmission.SwitchedOffParameter});");
        sb.AppendLine("    }");
        sb.AppendLine();
        foreach (var method in ModuleDefaultsEmitter.UseMethods)
            sb.AppendLine(
                $"    static partial void {method}({services} services, bool {CapabilityUseEmission.SwitchedOffParameter});");
        sb.AppendLine("}");

        spc.AddSource(
            ModuleDefaultsEmitter.HintName(module.Namespace, module.TypeName, "Skeleton"),
            SourceText.From(sb.ToString(), Encoding.UTF8));
    }
}
