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
/// a constructor that takes parameters is <c>ELWF003</c>. The workflow's signals, its <c>static readonly</c>
/// <c>Signal&lt;T&gt;</c> fields, are listed in its descriptor (FR-017): a signal that is not such a field is
/// <c>ELWF004</c>, one whose name the build cannot read <c>ELWF005</c>, and two signals of one name <c>ELWF006</c>.
/// <c>[Schedule]</c> on the class (FR-047) gives the descriptor the schedule, with the code that creates the input: values
/// the build cannot read are <c>ELWF001</c>, an input that cannot be created without a value <c>ELWF014</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class WorkflowRegistrationGenerator : IIncrementalGenerator {
    internal const string WorkflowAttributeMetadataName = "Elarion.Abstractions.Workflows.WorkflowAttribute";
    internal const string WorkflowInterfaceMetadataName = "Elarion.Abstractions.Workflows.IWorkflow`1";
    internal const string SignalMetadataName = "Elarion.Abstractions.Workflows.Signal`1";

    // The longest name of a signal, as Signal.MaxNameLength.
    private const int MaxSignalNameLength = 100;

    // What a workflow's name is followed by in the name of its schedule's job, as WorkflowCatalog.ScheduleSuffix.
    internal const string ScheduleSuffix = ".schedule";

    // The longest name of a job, as the store keeps it.
    private const int MaxJobNameLength = 128;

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

    internal static readonly DiagnosticDescriptor SignalNotStaticReadonly = new(
        "ELWF004",
        "A signal is a static readonly field of its workflow",
        "Signal '{0}' of workflow '{1}' cannot be used: {2}. Declare it as 'public static readonly Signal<T> {0} = "
        + "new(\"name\");', so the run and the senders share the one instance that the workflow registers.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor InvalidSignalName = new(
        "ELWF005",
        "A signal's name cannot be used",
        "Signal '{0}' of workflow '{1}' cannot be used: {2}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor DuplicateSignalName = new(
        "ELWF006",
        "Two signals of a workflow share a name",
        "Signals '{0}' and '{1}' of workflow '{2}' share the name '{3}': a signal sent under it would be answered by a wait "
        + "for either. Give each signal a name of its own.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor ScheduledInputNeedsValues = new(
        "ELWF014",
        "A scheduled workflow's input cannot be created",
        "Workflow '{0}' declares [Schedule], but its input '{1}' cannot be created without a value: {2}. A schedule starts "
        + "every run with the same input, created with new(); give the input a constructor without parameters and no "
        + "required members, or start the workflow with its values from code (a scheduled job that calls "
        + "IWorkflows.StartAsync).",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    // A class as the generator emits it; Location is where a diagnostic of the whole set points. Signals are the
    // expressions of the workflow's signal fields, in the order of their names. Schedule is its [Schedule] as declared.
    private sealed record WorkflowInfo(
        string Name,
        EquatableArray<string> Aliases,
        string Namespace,
        string ClassName,
        string TypeFqn,
        string InputFqn,
        EquatableArray<string> Signals,
        HandlerRegistrationGenerator.JobScheduleInfo? Schedule,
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

        var signals = Signals(type, display, compilation, diagnostics);
        var schedule = problem is null ? Schedule(type, display, name!, aliases, inputs[0].TypeArguments[0], diagnostics) : null;

        if (diagnostics.Count > 0)
            return new WorkflowResult(null, diagnostics.ToEquatableArray());

        var workflow = new WorkflowInfo(
            name!,
            new EquatableArray<string>(aliases),
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
            type.Name,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            inputs[0].TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            signals.ToEquatableArray(),
            schedule,
            LocationInfo.From(location));
        return new WorkflowResult(workflow, EquatableArray<DiagnosticInfo>.Empty);
    }

    // The workflow's signals (FR-017): its Signal<T> members, each a static readonly field reachable from the registration,
    // initialized with new("name") of a name a signal may have, one per name. Answers the fields' expressions in the order
    // of their names; a member that breaks a rule adds its diagnostic.
    private static List<string> Signals(INamedTypeSymbol type, string display, Compilation compilation,
        List<DiagnosticInfo> diagnostics) {
        var signalType = compilation.GetTypeByMetadataName(SignalMetadataName);
        var found = new List<(string Name, string Member, string Expression, Location? Location)>();
        if (signalType is null) return [];

        var typeFqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        foreach (var member in type.GetMembers()) {
            var declared = member switch {
                IFieldSymbol { IsImplicitlyDeclared: false } field => field.Type,
                IPropertySymbol property => property.Type,
                _ => null
            };
            if (declared is not INamedTypeSymbol named || !SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, signalType))
                continue;

            var memberLocation = member.Locations.FirstOrDefault();
            var problem = member switch {
                IPropertySymbol => "it is a property; a property may answer a new instance at every read",
                IFieldSymbol { IsStatic: false } => "it is an instance field; a workflow is made anew at every advance",
                IFieldSymbol { IsReadOnly: false } => "it is not readonly; a field that is assigned again changes the instance",
                _ when member.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal
                    or Accessibility.ProtectedOrInternal) => "it is private or protected; the generated registration lists it",
                _ => null
            };
            if (problem is not null) {
                diagnostics.Add(DiagnosticInfo.Create(SignalNotStaticReadonly, memberLocation, member.Name, display, problem));
                continue;
            }

            var name = SignalName((IFieldSymbol)member, compilation);
            if (SignalNameProblem(name) is { } nameProblem) {
                diagnostics.Add(DiagnosticInfo.Create(InvalidSignalName, memberLocation, member.Name, display, nameProblem));
                continue;
            }

            found.Add((name!, member.Name, $"{typeFqn}.{member.Name}", memberLocation));
        }

        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var signal in found.OrderBy(static s => s.Member, StringComparer.Ordinal)) {
            if (owners.TryGetValue(signal.Name, out var other))
                diagnostics.Add(DiagnosticInfo.Create(DuplicateSignalName, signal.Location, other, signal.Member, display,
                    signal.Name));
            else
                owners[signal.Name] = signal.Member;
        }

        return [.. found.OrderBy(static s => s.Name, StringComparer.Ordinal).ThenBy(static s => s.Member, StringComparer.Ordinal)
            .Select(static s => s.Expression)];
    }

    // The workflow's [Schedule] (FR-047), read as a job's schedule is: values the build cannot read are ELWF001, an input
    // that cannot be created without a value ELWF014, and a name too long to be followed by ".schedule" in the name of the
    // schedule's job ELWF001. Null without [Schedule].
    private static HandlerRegistrationGenerator.JobScheduleInfo? Schedule(INamedTypeSymbol type, string display, string name,
        ImmutableArray<string> aliases, ITypeSymbol input, List<DiagnosticInfo> diagnostics) {
        AttributeData? attribute = null;
        foreach (var candidate in type.GetAttributes())
            if (candidate.AttributeClass?.ToDisplayString() == HandlerRegistrationGenerator.ScheduleAttributeMetadataName)
                attribute = candidate;
        if (attribute is null) return null;

        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? type.Locations.FirstOrDefault();
        string? cron = null, timeZone = null, every = null, enabled = null;
        foreach (var named in attribute.NamedArguments)
            switch (named.Key) {
                case "Cron":
                    cron = named.Value.Value as string;
                    break;
                case "TimeZone":
                    timeZone = named.Value.Value as string;
                    break;
                case "Every":
                    every = named.Value.Value as string;
                    break;
                case "Enabled":
                    enabled = named.Value.Value as string;
                    break;
            }

        if (HandlerRegistrationGenerator.ScheduleProblem(cron, timeZone, every, enabled) is { } problem)
            diagnostics.Add(DiagnosticInfo.Create(InvalidWorkflow, location, display,
                $"its [Schedule] cannot be used: {problem}"));

        foreach (var stored in aliases.Prepend(name))
            if (stored.Length + ScheduleSuffix.Length > MaxJobNameLength)
                diagnostics.Add(DiagnosticInfo.Create(InvalidWorkflow, location, display,
                    $"it declares [Schedule], and the name '{stored}' is longer than "
                    + $"{MaxJobNameLength - ScheduleSuffix.Length} characters; the schedule's job is named '{stored}"
                    + $"{ScheduleSuffix}', at most {MaxJobNameLength} characters"));

        if (HandlerRegistrationGenerator.CommandCreationProblem(input) is { } creation)
            diagnostics.Add(DiagnosticInfo.Create(ScheduledInputNeedsValues, location, display,
                input.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), creation));

        return new HandlerRegistrationGenerator.JobScheduleInfo(cron, timeZone, every, enabled);
    }

    // The constant name a signal field is initialized with, new("approval") or new Signal<T>("approval"); null when the
    // initializer is anything else, whose name the build cannot know.
    private static string? SignalName(IFieldSymbol field, Compilation compilation) {
        foreach (var reference in field.DeclaringSyntaxReferences) {
            if (reference.GetSyntax() is not VariableDeclaratorSyntax { Initializer.Value: var value }) continue;

            var arguments = value switch {
                ImplicitObjectCreationExpressionSyntax implicitNew => implicitNew.ArgumentList,
                ObjectCreationExpressionSyntax explicitNew => explicitNew.ArgumentList,
                _ => null
            };
            if (arguments is not { Arguments.Count: 1 }) return null;

            var model = compilation.GetSemanticModel(value.SyntaxTree);
            return model.GetConstantValue(arguments.Arguments[0].Expression) is { HasValue: true, Value: string name }
                ? name
                : null;
        }

        return null;
    }

    // Why the name cannot name a signal, or null when it can: the words of Signal's own check, which the run repeats.
    private static string? SignalNameProblem(string? name) {
        if (name is null)
            return "its name is not a constant; initialize it with new(\"name\"), so the build knows the name it is stored under";

        if (name.Length > MaxSignalNameLength)
            return $"the name '{name}' is longer than {MaxSignalNameLength} characters";

        return HandlerRegistrationGenerator.JobNameProblem(name) is { } problem
            ? $"the name '{name}' cannot be used: {problem}"
            : null;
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
            if (!workflow.Signals.IsEmpty)
                sb.AppendLine(
                    $"            Signals = new global::Elarion.Abstractions.Workflows.Signal[] {{ {string.Join(", ", workflow.Signals.AsImmutableArray)} }},");
            if (workflow.Schedule is { } schedule) {
                sb.AppendLine("            Schedule = new global::Elarion.Abstractions.Jobs.JobSchedule");
                sb.AppendLine("            {");
                if (schedule.Cron is not null) sb.AppendLine($"                Cron = {SourceLiterals.String(schedule.Cron)},");
                if (schedule.TimeZone is not null)
                    sb.AppendLine($"                TimeZone = {SourceLiterals.String(schedule.TimeZone)},");
                if (schedule.Every is not null) sb.AppendLine($"                Every = {SourceLiterals.String(schedule.Every)},");
                if (schedule.Enabled is not null)
                    sb.AppendLine($"                Enabled = {SourceLiterals.String(schedule.Enabled)},");
                sb.AppendLine($"                CreateCommand = static () => new {workflow.InputFqn}(),");
                sb.AppendLine("            },");
                sb.AppendLine(
                    $"            ScheduleCommandType = typeof(global::Elarion.Abstractions.Workflows.WorkflowScheduleCommand<{workflow.TypeFqn}>),");
            }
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
