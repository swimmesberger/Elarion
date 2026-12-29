using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers the methods with <c>[NodeTimer]</c> (spec 0069, FR-025 to FR-029, FR-039, FR-040): one
/// <c>NodeTimerDescriptor</c> per method, with a direct call that takes the method's services from the scope of the run and
/// no reflection, as content of the method's module, so a timer exists only while its module is switched on. A method the timer service could not call and a value it could not read are <c>ELJOB011</c>; a placeholder
/// is left to the host's start.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class NodeTimerGenerator : IIncrementalGenerator {
    internal const string NodeTimerAttributeMetadataName = "Elarion.Abstractions.Scheduling.NodeTimerAttribute";

    private const string CancellationTokenMetadataName = "System.Threading.CancellationToken";
    private const string TaskMetadataName = "System.Threading.Tasks.Task";
    private const string ValueTaskMetadataName = "System.Threading.Tasks.ValueTask";
    private const string Descriptor = "global::Elarion.Abstractions.Scheduling.NodeTimerDescriptor";

    internal static readonly DiagnosticDescriptor InvalidNodeTimer = new(
        "ELJOB011",
        "[NodeTimer] cannot be used",
        "Node timer '{0}' cannot be used: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    // A method as the generator emits it; Location is where ELJOB011 points when the method is in no module.
    private sealed record TimerInfo(
        string Name,
        string Namespace,
        string TypeFqn,
        string MethodName,
        bool IsStatic,
        bool ReturnsTask,
        EquatableArray<TimerArgument> Arguments,
        string Interval,
        string? InitialDelay,
        string? Enabled,
        LocationInfo Location);

    // What the call passes for a parameter: a service of the run's scope, or the run's token.
    private sealed record TimerArgument(InjectedService? Service) {
        public string Render() {
            return Service is null ? "ct" : Service.Resolve("provider");
        }
    }

    // A discovered method: a registration model or the diagnostics that rejected it.
    private sealed record TimerResult(TimerInfo? Timer, EquatableArray<DiagnosticInfo> Diagnostics);

    private static class TrackingNames {
        public const string Timers = "NodeTimers";
        public const string Combined = "NodeTimersCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var results = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                NodeTimerAttributeMetadataName,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, _) => CreateResult(ctx))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Timers);

        var modules = ModuleProviders.CollectModules(context);
        var enabled = ModuleProviders.GenerationEnabled(context);
        var combined = results.Combine(modules).Combine(enabled).WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var ((results, modules), enabled) = source;
            if (!enabled) return;

            var timers = new List<TimerInfo>();
            foreach (var result in results) {
                foreach (var diagnostic in result.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                if (result.Timer is not null)
                    timers.Add(result.Timer);
            }

            Emit(spc, modules, timers);
        });
    }

    private static TimerResult? CreateResult(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not IMethodSymbol method || ctx.Attributes.Length == 0) return null;

        var compilation = ctx.SemanticModel.Compilation;
        var token = compilation.GetTypeByMetadataName(CancellationTokenMetadataName);
        var task = compilation.GetTypeByMetadataName(TaskMetadataName);
        var valueTask = compilation.GetTypeByMetadataName(ValueTaskMetadataName);
        if (token is null || task is null || valueTask is null) return null;

        var type = method.ContainingType;
        var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty)
                   + "." + method.Name;
        var location = (ctx.TargetNode as MethodDeclarationSyntax)?.Identifier.GetLocation();
        var attribute = ctx.Attributes[0];
        var interval = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        string? initialDelay = null, switchedOn = null;
        foreach (var named in attribute.NamedArguments)
            switch (named.Key) {
                case "InitialDelay":
                    initialDelay = named.Value.Value as string;
                    break;
                case "Enabled":
                    switchedOn = named.Value.Value as string;
                    break;
            }

        var problem = MethodProblem(method, token, task, valueTask) ?? ValueProblem(interval, initialDelay, switchedOn);
        if (problem is not null)
            return new TimerResult(null, ImmutableArray.Create(DiagnosticInfo.Create(InvalidNodeTimer, location, name, problem)));

        var timer = new TimerInfo(
            name,
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            method.Name,
            method.IsStatic,
            SymbolEqualityComparer.Default.Equals(method.ReturnType, task),
            method.Parameters.Select(parameter =>
                new TimerArgument(IsService(parameter, token) ? InjectedService.From(parameter) : null)).ToEquatableArray(),
            interval!,
            initialDelay,
            switchedOn,
            LocationInfo.From(location));
        return new TimerResult(timer, EquatableArray<DiagnosticInfo>.Empty);
    }

    // Why the timer service could not call the method, or null when it can.
    private static string? MethodProblem(
        IMethodSymbol method,
        INamedTypeSymbol token,
        INamedTypeSymbol task,
        INamedTypeSymbol valueTask) {
        if (method.TypeParameters.Length > 0)
            return "it is generic; a node timer calls one method that takes no type argument";

        for (var current = method.ContainingType; current is not null; current = current.ContainingType)
            if (current.TypeParameters.Length > 0)
                return "its type is generic; a node timer calls a method of a type it can create";

        if (!method.IsStatic && method.ContainingType.IsAbstract)
            return "its type is abstract; a node timer calls a method of a type it can create";

        if (!SymbolEqualityComparer.Default.Equals(method.ReturnType, task)
            && !SymbolEqualityComparer.Default.Equals(method.ReturnType, valueTask))
            return $"it returns '{method.ReturnType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}'; "
                   + "a node timer returns Task or ValueTask";

        if (ParameterProblem(method, token) is { } parameters)
            return parameters;

        if (!IsReachable(method))
            return "it or its type is private or protected; make both public or internal, so the generated registration "
                   + "can call it";

        return method.IsStatic ? null : InstanceProblem(method.ContainingType);
    }

    // A parameter nobody could fill: a timer has no caller, so it gets the run's token once and what it marks as a service.
    private static string? ParameterProblem(IMethodSymbol method, INamedTypeSymbol token) {
        var refused = new List<string>();
        var takesToken = false;
        foreach (var parameter in method.Parameters) {
            if (parameter.RefKind is RefKind.None or RefKind.In) {
                if (IsService(parameter, token)) continue;

                if (!takesToken && SymbolEqualityComparer.Default.Equals(parameter.Type, token)) {
                    takesToken = true;
                    continue;
                }
            }

            refused.Add($"'{parameter.Type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}'");
        }

        return refused.Count == 0
            ? null
            : $"it takes {string.Join(", ", refused)}; a node timer takes one CancellationToken and services, each marked with "
              + "[FromServices] or [FromKeyedServices]";
    }

    private static bool IsService(IParameterSymbol parameter, INamedTypeSymbol token) {
        return InjectedService.IsMarked(parameter) && !SymbolEqualityComparer.Default.Equals(parameter.Type, token);
    }

    // The timer asks for the class. A singleton that is registered under its interfaces only is not what it would get: the
    // timer would fill an instance of its own, and the readers of the interface would never see what it loaded (ADR-0324).
    private static string? InstanceProblem(INamedTypeSymbol type) {
        if (ServiceContractResolver.FindServiceAttribute(type) is not { } service
            || ServiceContractResolver.ReadScope(service) != ServiceLifetimeKnowledge.SingletonScope
            || ServiceContractResolver.RegistersSelf(type, service))
            return null;

        var contracts = ServiceContractResolver.ResolveContractFqns(type, service, SymbolDisplayFormat.CSharpErrorMessageFormat);
        return $"its type is a singleton that is registered only as {string.Join(", ", contracts.Select(static c => $"'{c}'"))}, "
               + "so the timer would run on another instance; add AsSelf = true to its [Service]";
    }

    private static bool IsReachable(IMethodSymbol method) {
        if (method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal
            or Accessibility.ProtectedOrInternal))
            return false;

        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
            if (type.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal
                or Accessibility.ProtectedOrInternal))
                return false;

        return true;
    }

    /// <summary>
    /// Why the declared values cannot be used, or <see langword="null"/> when they can or a placeholder leaves the answer to
    /// the host's start.
    /// </summary>
    internal static string? ValueProblem(string? interval, string? initialDelay, string? enabled) {
        if (interval is null || interval.Trim().Length == 0)
            return "it declares no interval; give it one, such as [NodeTimer(\"5m\")]";

        if (!HandlerRegistrationGenerator.IsPlaceholder(interval) && DurationProblem("the interval", interval, false) is { } problem)
            return problem;

        if (initialDelay is not null && !HandlerRegistrationGenerator.IsPlaceholder(initialDelay)
                                     && DurationProblem("InitialDelay", initialDelay, true) is { } delay)
            return delay;

        if (enabled is not null && !HandlerRegistrationGenerator.IsPlaceholder(enabled)
                                && !bool.TryParse(enabled.Trim(), out _))
            return $"Enabled '{enabled}' is neither true nor false; switch a timer with a configuration placeholder "
                   + "(Enabled = \"${Catalog:Refresh:Enabled:-true}\")";

        return null;
    }

    private static string? DurationProblem(string what, string value, bool zeroAllowed) {
        var text = value.Trim();
        if (HandlerRegistrationGenerator.ParseDuration(text) is not { } duration) {
            // A cron expression names times of day, which a timer on every node has no use for: that is a schedule's.
            if (text.IndexOf(' ') > 0 && HandlerRegistrationGenerator.CronProblem(text) is null)
                return $"{what} '{value}' is a cron expression; a node timer repeats after an interval on every node. "
                       + "Work at set times, once for the whole application, is a job: put [Job] and "
                       + $"[Schedule(Cron = \"{text}\")] on the handler of a command";

            return $"{what} '{value}' cannot be read; use a time span (\"00:05:00\") or a number with ms, s, m, h or d "
                   + "(\"5m\")";
        }

        if (duration < TimeSpan.Zero || (!zeroAllowed && duration == TimeSpan.Zero))
            return zeroAllowed
                ? $"{what} '{value}' is negative"
                : $"{what} '{value}' is not greater than zero";

        return null;
    }

    private static void Emit(SourceProductionContext spc, IReadOnlyList<ModuleScanner.Module> modules,
        IReadOnlyList<TimerInfo> timers) {
        var byModule = new Dictionary<ModuleScanner.Module, List<TimerInfo>>();
        foreach (var timer in timers) {
            // A timer is module content: outside every module no registration would ever call it.
            if (ModuleScanner.FindBest(timer.Namespace, modules) is not { } module) {
                spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidNodeTimer, timer.Location, timer.Name,
                    "its namespace is under no [AppModule]; a node timer is registered with its module, behind the "
                    + "module's switch, so move it into a module's namespace").ToDiagnostic());
                continue;
            }

            if (!byModule.TryGetValue(module, out var list)) {
                list = [];
                byModule[module] = list;
            }

            list.Add(timer);
        }

        foreach (var pair in byModule.OrderBy(static pair => pair.Key.Name, StringComparer.Ordinal)) {
            var module = pair.Key;
            var className = $"{module.Name}NodeTimerExtensions";
            var methodName = $"Add{module.Name}NodeTimers";
            var ordered = pair.Value
                .OrderBy(static timer => timer.Name, StringComparer.Ordinal)
                .ThenBy(static timer => timer.ReturnsTask)
                .ThenBy(static timer => timer.Arguments.Count)
                .ThenBy(static timer => Arguments(timer), StringComparer.Ordinal)
                .ToList();
            spc.AddSource($"{className}.g.cs",
                SourceText.From(Registration(module.Namespace, className, methodName, ordered), Encoding.UTF8));

            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.AddNodeTimersMethod, "NodeTimers", $"{prefix}{className}.{methodName}(services);");
        }
    }

    private static string Registration(string ns, string className, string methodName, IReadOnlyList<TimerInfo> timers) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.NodeTimerGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection.Extensions;");
        sb.AppendLine();
        if (ns.Length > 0) {
            sb.AppendLine($"namespace {ns};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine(
            $"    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection {methodName}(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        sb.AppendLine("    {");
        // The method's type is resolved from the run's scope; a [Service] registration of it, made before, is kept.
        foreach (var type in timers.Where(static timer => !timer.IsStatic).Select(static timer => timer.TypeFqn)
                     .Distinct().OrderBy(static type => type, StringComparer.Ordinal))
            sb.AppendLine($"        services.TryAddScoped<{type}>();");

        foreach (var timer in timers) {
            var receiver = timer.IsStatic ? timer.TypeFqn : $"provider.GetRequiredService<{timer.TypeFqn}>()";
            var call = $"{receiver}.{timer.MethodName}({Arguments(timer)})";
            sb.AppendLine();
            sb.AppendLine($"        services.AddSingleton(new {Descriptor}");
            sb.AppendLine("        {");
            sb.AppendLine($"            Name = {SourceLiterals.String(timer.Name)},");
            sb.AppendLine($"            Interval = {SourceLiterals.String(timer.Interval)},");
            sb.AppendLine($"            InitialDelay = {SourceLiterals.String(timer.InitialDelay)},");
            sb.AppendLine($"            Enabled = {SourceLiterals.String(timer.Enabled)},");
            sb.AppendLine(timer.ReturnsTask
                ? $"            InvokeAsync = static (provider, ct) => new global::System.Threading.Tasks.ValueTask({call}),"
                : $"            InvokeAsync = static (provider, ct) => {call},");
            sb.AppendLine("        });");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string Arguments(TimerInfo timer) {
        return string.Join(", ", timer.Arguments.Select(static argument => argument.Render()));
    }
}
