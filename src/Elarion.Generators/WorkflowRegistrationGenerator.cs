using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers the classes with <c>[Workflow]</c> (spec 0083, FR-001, FR-004): one <c>WorkflowDescriptor</c> per class, with
/// the input's JSON metadata, a direct <c>new</c> of the class and a direct call of its method, and the use of the
/// capability <c>Workflows</c>, as content of the class's module, so a workflow exists only while its module is switched
/// on. A class the store could not run is <c>ELWF001</c>, two workflows of one name or former name are <c>ELWF002</c>, and
/// a constructor that takes parameters is <c>ELWF003</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class WorkflowRegistrationGenerator : IIncrementalGenerator {
    internal const string WorkflowAttributeMetadataName = "Elarion.Abstractions.Workflows.WorkflowAttribute";
    internal const string WorkflowInterfaceMetadataName = "Elarion.Abstractions.Workflows.IWorkflow`1";

    private const string Descriptor = "global::Elarion.Abstractions.Workflows.WorkflowDescriptor";
    private const string Json = "global::System.Text.Json";

    internal static readonly DiagnosticDescriptor InvalidWorkflow = new(
        "ELWF001",
        "[Workflow] cannot be used",
        "Workflow '{0}' cannot be used: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor DuplicateWorkflowName = new(
        "ELWF002",
        "Two workflows share a name",
        "Workflows '{0}' and '{1}' share the name '{2}': a stored run of it would go on with either. Rename one, and list "
        + "a former name in the Aliases of one workflow only.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor WorkflowConstructorParameters = new(
        "ELWF003",
        "A workflow takes no constructor parameters",
        "Workflow '{0}' has a constructor that takes parameters: a workflow takes no dependencies, so it has nothing to do "
        + "I/O with but its steps, which is what lets a replay give the same answers. Send what it needs as steps "
        + "(run.StepAsync), and take its values from the input.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    // A class as the generator emits it; Location is where a diagnostic of the whole set points.
    private sealed record WorkflowInfo(
        string Name,
        EquatableArray<string> Aliases,
        string Namespace,
        string ClassName,
        string TypeFqn,
        string InputFqn,
        LocationInfo Location);

    // A discovered class: a registration model or the diagnostics that rejected it.
    private sealed record WorkflowResult(WorkflowInfo? Workflow, EquatableArray<DiagnosticInfo> Diagnostics);

    private static class TrackingNames {
        public const string Workflows = "Workflows";
        public const string Combined = "WorkflowsCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var results = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                WorkflowAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => CreateResult(ctx))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Workflows);

        var modules = ModuleProviders.CollectModules(context);
        var enabled = ModuleProviders.GenerationEnabled(context);
        var combined = results.Combine(modules).Combine(enabled).WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var ((results, modules), enabled) = source;
            if (!enabled) return;

            var workflows = new List<WorkflowInfo>();
            foreach (var result in results) {
                foreach (var diagnostic in result.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                if (result.Workflow is not null)
                    workflows.Add(result.Workflow);
            }

            Emit(spc, modules, Distinct(spc, workflows));
        });
    }

    private static WorkflowResult? CreateResult(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0) return null;

        var compilation = ctx.SemanticModel.Compilation;
        var workflowInterface = compilation.GetTypeByMetadataName(WorkflowInterfaceMetadataName);
        if (workflowInterface is null) return null;

        var display = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty);
        var location = (ctx.TargetNode as ClassDeclarationSyntax)?.Identifier.GetLocation();
        var attribute = ctx.Attributes[0];
        var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        var aliases = ImmutableArray<string>.Empty;
        foreach (var named in attribute.NamedArguments)
            if (named.Key == "Aliases" && named.Value.Kind == TypedConstantKind.Array)
                aliases = [.. named.Value.Values.Select(static value => value.Value as string ?? string.Empty)];

        var diagnostics = new List<DiagnosticInfo>();
        var inputs = type.AllInterfaces
            .Where(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, workflowInterface))
            .ToList();
        var problem = NameProblem("name", name)
                      ?? aliases.Select(alias => NameProblem("the former name", alias)).FirstOrDefault(p => p is not null)
                      ?? TypeProblem(type, inputs);
        if (problem is not null)
            diagnostics.Add(DiagnosticInfo.Create(InvalidWorkflow, location, display, problem));

        // A constructor that takes parameters, also a primary constructor's: the store makes the class with new().
        if (type.InstanceConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared && constructor.Parameters.Length > 0))
            diagnostics.Add(DiagnosticInfo.Create(WorkflowConstructorParameters, location, display));

        if (diagnostics.Count > 0)
            return new WorkflowResult(null, diagnostics.ToEquatableArray());

        var workflow = new WorkflowInfo(
            name!,
            new EquatableArray<string>(aliases),
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
            type.Name,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            inputs[0].TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            LocationInfo.From(location));
        return new WorkflowResult(workflow, EquatableArray<DiagnosticInfo>.Empty);
    }

    // Why the name cannot name a workflow, or null when it can: the rules of a job's name, whose store keeps the run.
    private static string? NameProblem(string what, string? name) {
        return HandlerRegistrationGenerator.JobNameProblem(name) is { } problem ? $"{what} '{name}' cannot be used: {problem}" : null;
    }

    // Why the store could not make the class and call its method, or null when it can.
    private static string? TypeProblem(INamedTypeSymbol type, List<INamedTypeSymbol> inputs) {
        if (inputs.Count == 0)
            return "it does not implement IWorkflow<TInput>; a workflow's one method is RunAsync(TInput input, IWorkflowRun run)";

        if (inputs.Count > 1)
            return "it implements IWorkflow<TInput> more than once; a workflow has one input type";

        if (inputs[0].TypeArguments[0] is ITypeParameterSymbol)
            return "its input is a type parameter; a run's input is stored as JSON of one type";

        for (var current = type; current is not null; current = current.ContainingType)
            if (current.TypeParameters.Length > 0)
                return "it or its containing type is generic; the store makes a workflow of one type";

        if (type.IsAbstract || type.IsStatic)
            return "it is abstract or static; the store makes an instance of the class for every advance";

        for (var current = type; current is not null; current = current.ContainingType)
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal
                or Accessibility.ProtectedOrInternal))
                return "it or its containing type is private or protected; make it public or internal, so the generated "
                       + "registration can make it";

        return null;
    }

    // Two workflows of one compilation with one name or former name (ELWF002): both are left out of the registration.
    private static List<WorkflowInfo> Distinct(SourceProductionContext spc, List<WorkflowInfo> workflows) {
        var owners = new Dictionary<string, WorkflowInfo>(StringComparer.Ordinal);
        var refused = new HashSet<WorkflowInfo>();
        foreach (var workflow in workflows.OrderBy(static w => w.TypeFqn, StringComparer.Ordinal))
            foreach (var name in workflow.Aliases.AsImmutableArray.Prepend(workflow.Name).Distinct(StringComparer.Ordinal)) {
                if (!owners.TryGetValue(name, out var other)) {
                    owners[name] = workflow;
                    continue;
                }

                if (ReferenceEquals(other, workflow)) continue;

                spc.ReportDiagnostic(DiagnosticInfo.Create(DuplicateWorkflowName, workflow.Location,
                    workflow.TypeFqn.Replace("global::", string.Empty), other.TypeFqn.Replace("global::", string.Empty),
                    name).ToDiagnostic());
                refused.Add(workflow);
                refused.Add(other);
            }

        return [.. workflows.Where(w => !refused.Contains(w))];
    }

    private static void Emit(SourceProductionContext spc, IReadOnlyList<ModuleScanner.Module> modules,
        IReadOnlyList<WorkflowInfo> workflows) {
        var byModule = new Dictionary<ModuleScanner.Module, List<WorkflowInfo>>();
        foreach (var workflow in workflows) {
            // A workflow is module content: outside every module no registration would ever add it.
            if (ModuleScanner.FindBest(workflow.Namespace, modules) is not { } module) {
                spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidWorkflow, workflow.Location,
                    workflow.TypeFqn.Replace("global::", string.Empty),
                    "its namespace is under no [AppModule]; a workflow is registered with its module, behind the "
                    + "module's switch, so move it into a module's namespace").ToDiagnostic());
                continue;
            }

            if (!byModule.TryGetValue(module, out var list)) {
                list = [];
                byModule[module] = list;
            }

            list.Add(workflow);
        }

        foreach (var pair in byModule.OrderBy(static pair => pair.Key.Name, StringComparer.Ordinal)) {
            var module = pair.Key;
            var className = $"{module.Name}WorkflowExtensions";
            var methodName = $"Add{module.Name}Workflows";
            var ordered = pair.Value.OrderBy(static workflow => workflow.Name, StringComparer.Ordinal).ToList();
            spc.AddSource($"{className}.g.cs",
                SourceText.From(Registration(module, className, methodName, ordered), Encoding.UTF8));

            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.AddWorkflowsMethod, "Workflows", $"{prefix}{className}.{methodName}(services);");
        }
    }

    private static string Registration(ModuleScanner.Module module, string className, string methodName,
        IReadOnlyList<WorkflowInfo> workflows) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.WorkflowRegistrationGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        if (module.Namespace.Length > 0) {
            sb.AppendLine($"namespace {module.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine(
            $"    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection {methodName}(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        sb.AppendLine("    {");
        foreach (var workflow in workflows) {
            var typeInfo = $"({Json}.Serialization.Metadata.JsonTypeInfo<{workflow.InputFqn}>)options.GetTypeInfo(typeof({workflow.InputFqn}))";
            sb.AppendLine($"        services.AddSingleton(new {Descriptor}");
            sb.AppendLine("        {");
            sb.AppendLine($"            Name = {SourceLiterals.String(workflow.Name)},");
            sb.AppendLine($"            Aliases = {FormatStringArray(workflow.Aliases.AsImmutableArray)},");
            sb.AppendLine($"            Module = {SourceLiterals.String(module.Name)},");
            sb.AppendLine($"            WorkflowType = typeof({workflow.TypeFqn}),");
            sb.AppendLine($"            InputType = typeof({workflow.InputFqn}),");
            sb.AppendLine($"            SerializeInput = static (input, options) => {Json}.JsonSerializer.Serialize(({workflow.InputFqn})input, {typeInfo}),");
            sb.AppendLine($"            DeserializeInput = static (stored, options) => {Json}.JsonSerializer.Deserialize(stored, {typeInfo})");
            sb.AppendLine(
                $"                ?? throw new {Json}.JsonException({SourceLiterals.String($"The stored input of the workflow '{workflow.Name}' is null.")}),");
            sb.AppendLine($"            RunAsync = static (input, run) => new {workflow.TypeFqn}().RunAsync(({workflow.InputFqn})input, run),");
            sb.AppendLine("        });");
            // The start check names the class when no IWorkflows is registered (spec 0083, FR-002).
            sb.AppendLine(
                "        services.AddSingleton(new global::Elarion.Abstractions.Hosting.ElarionCapabilityUse { "
                + "Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.Workflows, "
                + $"Module = {SourceLiterals.String(module.Name)}, "
                + $"Handler = {SourceLiterals.String(workflow.ClassName)} }});");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string FormatStringArray(ImmutableArray<string> values) {
        return values.IsDefaultOrEmpty
            ? "global::System.Array.Empty<string>()"
            : "new string[] { " + string.Join(", ", values.Select(static value => SourceLiterals.String(value))) + " }";
    }
}
